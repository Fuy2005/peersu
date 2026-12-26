// Copyright (c) pypy Pty Ltd <contact@pypy.sh>. See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Steamworks;
using Steamworks.Data;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Two-lane paced retry queue for fragmented relay frames (ghost-cursor lag / preview-transfer fix).
    /// <para>
    /// Steamworks' native connection lanes (<c>Connection.QuickStatus()</c> /
    /// <c>Connection.ConfigureConnectionLanes</c>) are NOT exposed by the shipped
    /// Facepunch.Steamworks 2.3.3 NuGet package (verified via reflection — see GOTCHAS.md), so the
    /// priority split is enforced application-side: <see cref="UrgentLane"/> (lane 0) carries control
    /// frames (round / playback / sync / cursor traffic) and <see cref="BulkLane"/> (lane 1) carries
    /// asset-streaming frames (thumbnail 0x14 / preview audio 0x16). <see cref="DrainDue"/> always
    /// hands out lane 0 frames before lane 1 frames, so urgent traffic never queues behind a bulk
    /// transfer even when both lanes are backed up.
    /// </para>
    /// <para>
    /// The queued lane-1 byte total doubles as an application-level PendingReliable proxy: once it
    /// exceeds <see cref="HoldThresholdBytes"/> (300 KB), a newly starting bulk transfer (a frame
    /// whose transfer id is not already queued for that original message type) replaces all queued
    /// frames of that type instead of stacking on them — under congestion only the most recent
    /// thumbnail / preview-clip transfer survives per type.
    /// </para>
    /// <para>
    /// Thread safety: frames are enqueued from send threads (asset-relay background tasks) and drained
    /// from the update thread; every public member is lock-protected by the internal queue lock.
    /// </para>
    /// </summary>
    internal class PeersuSendLaneQueue
    {
        /// <summary>Lane 0 — urgent control frames; always drained before lane 1.</summary>
        public const int UrgentLane = 0;

        /// <summary>Lane 1 — bulk asset-streaming frames (thumbnails / preview audio).</summary>
        public const int BulkLane = 1;

        /// <summary>
        /// Queued bulk-lane backlog (bytes) above which a newly starting bulk transfer replaces the
        /// queued frames of its original message type instead of stacking on them.
        /// </summary>
        public const long HoldThresholdBytes = 300_000;

        /// <summary>Maximum send attempts for one frame before it is dropped (parity with the old single-queue limit).</summary>
        public const int MaxAttempts = 40;

        /// <summary>Per-lane frame cap so a sustained LimitExceeded condition cannot grow the queue without bound.</summary>
        public const int MaxFramesPerLane = 1024;

        /// <summary>Grace period before a freshly queued frame becomes due (parity with the old single-queue pacing).</summary>
        public const long FirstRetryDelayMs = 25;

        /// <summary>
        /// One fragment frame awaiting send-queue scheduling. <see cref="Packet"/> is the full
        /// 18-byte-header + payload fragment produced by <see cref="CoopProtocol.TransportFragmentPayload"/>.
        /// </summary>
        internal class Entry
        {
            public byte[] Packet;
            public SendType SendType;
            public int Attempts;
            public long NextAttemptMs;
            public int Lane;

            /// <summary>Original message type recorded in the fragment header (byte 13), or 0 when unknown.</summary>
            public byte OriginalType => Packet != null && Packet.Length > 13 ? Packet[13] : (byte)0;

            /// <summary>Transfer id from the fragment header (bytes 1-8), or 0 when the packet is too short.</summary>
            public long TransferId => Packet != null && Packet.Length >= 9
                ? BitConverter.ToInt64(Packet, 1)
                : 0;

            /// <summary>
            /// True for asset-streaming frames (thumbnail / preview audio), which form the bulk lane;
            /// every other original type is urgent control traffic.
            /// </summary>
            public bool IsBulk => IsBulkFrame(Packet);
        }

        private readonly List<Entry> urgentFrames = new List<Entry>();
        private readonly List<Entry> bulkFrames = new List<Entry>();
        private readonly object queueLock = new object();

        /// <summary>
        /// Bytes of bulk-lane frames currently queued — the application-level PendingReliable proxy
        /// (Facepunch 2.3.3 exposes no native <c>QuickStatus().PendingReliableBytes</c>).
        /// </summary>
        public long PendingReliableBytes
        {
            get
            {
                lock (queueLock)
                    return PendingReliableBytesUnlocked();
            }
        }

        /// <summary>Total queued frames across both lanes.</summary>
        public int QueuedFrameCount
        {
            get
            {
                lock (queueLock)
                    return urgentFrames.Count + bulkFrames.Count;
            }
        }

        /// <summary>
        /// Queue one fragment frame. Bulk frames are subject to the hold/replace gate: when a bulk
        /// frame starts a transfer that is not already queued (a transfer id unseen for its original
        /// message type) and the queued bulk backlog exceeds <see cref="HoldThresholdBytes"/>, all
        /// queued frames of that original type are discarded first so only the newest transfer survives.
        /// </summary>
        /// <returns>Number of stale same-type frames discarded by the hold/replace gate (0 normally).</returns>
        public int Enqueue(byte[] frame, SendType sendType)
        {
            if (frame == null)
                return 0;

            lock (queueLock)
            {
                var entry = new Entry
                {
                    Packet = frame,
                    SendType = sendType,
                    Attempts = 1,
                    NextAttemptMs = Environment.TickCount64 + FirstRetryDelayMs,
                    Lane = IsBulkFrame(frame) ? BulkLane : UrgentLane,
                };

                int replaced = 0;

                if (entry.IsBulk && PendingReliableBytesUnlocked() > HoldThresholdBytes)
                {
                    // Hold/replace gate: this frame starts a transfer that is not already queued, so the
                    // queued frames of its type all belong to older transfers — drop them.
                    bool transferAlreadyQueued = bulkFrames.Any(e => e.OriginalType == entry.OriginalType && e.TransferId == entry.TransferId);

                    if (!transferAlreadyQueued)
                        replaced = bulkFrames.RemoveAll(e => e.OriginalType == entry.OriginalType);
                }

                if (entry.IsBulk)
                    bulkFrames.Add(entry);
                else
                {
                    urgentFrames.Add(entry);
                    TrimLane(urgentFrames);
                }

                return replaced;
            }
        }

        /// <summary>
        /// Remove and return every frame whose retry deadline has arrived. Lane 0 frames are always
        /// handed out before lane 1 frames; order within a lane is FIFO.
        /// </summary>
        public List<Entry> DrainDue(long nowMs)
        {
            var due = new List<Entry>();

            lock (queueLock)
            {
                DrainLane(urgentFrames, nowMs, due);
                DrainLane(bulkFrames, nowMs, due);
            }

            return due;
        }

        /// <summary>
        /// Record one failed send attempt and reschedule the frame with exponential backoff
        /// (25 ms doubling up to 250 ms, matching the old single-queue pacing).
        /// </summary>
        /// <returns><see langword="false"/> when the frame exhausted <see cref="MaxAttempts"/> and should be dropped.</returns>
        public bool Reschedule(Entry entry)
        {
            if (entry == null)
                return false;

            lock (queueLock)
            {
                entry.Attempts++;

                if (entry.Attempts >= MaxAttempts)
                    return false;

                long backoffMs = Math.Min(25L << Math.Min(entry.Attempts - 1, 4), 250);
                entry.NextAttemptMs = Environment.TickCount64 + backoffMs;

                if (entry.IsBulk)
                    bulkFrames.Add(entry);
                else
                    urgentFrames.Add(entry);

                return true;
            }
        }

        /// <summary>Discard every queued frame whose original message type matches (e.g. when a newer thumbnail/audio request supersedes an in-flight one).</summary>
        /// <returns>Number of frames discarded.</returns>
        public int DiscardByOriginalType(byte originalType)
        {
            lock (queueLock)
                return urgentFrames.RemoveAll(e => e.OriginalType == originalType)
                    + bulkFrames.RemoveAll(e => e.OriginalType == originalType);
        }

        /// <summary>Drop all queued frames in both lanes (e.g. on connection loss).</summary>
        public void Clear()
        {
            lock (queueLock)
            {
                urgentFrames.Clear();
                bulkFrames.Clear();
            }
        }

        private long PendingReliableBytesUnlocked()
        {
            long total = 0;

            foreach (Entry e in bulkFrames)
                total += e.Packet?.Length ?? 0;

            return total;
        }

        private static void DrainLane(List<Entry> lane, long nowMs, List<Entry> due)
        {
            for (int i = 0; i < lane.Count; )
            {
                if (lane[i].NextAttemptMs <= nowMs)
                {
                    due.Add(lane[i]);
                    lane.RemoveAt(i);
                }
                else
                    i++;
            }
        }

        /// <summary>True when the fragment's original message type (header byte 13) is an asset-streaming type (0x14 / 0x16).</summary>
        private static bool IsBulkFrame(byte[] frame)
            => frame != null && frame.Length > 13
            && (frame[13] == CoopProtocol.MSG_BEATMAP_THUMB_DATA || frame[13] == CoopProtocol.MSG_BEATMAP_AUDIO_DATA);

        private static void TrimLane(List<Entry> lane)
        {
            while (lane.Count > MaxFramesPerLane)
                lane.RemoveAt(0);
        }
    }
}