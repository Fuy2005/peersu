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

        /// <summary>Lane 1 — large, replaceable content frames (assets / map manifests / carousel snapshots).</summary>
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

        /// <summary>Minimum interval between bulk frames, keeping preview transfers from monopolising the relay.</summary>
        private const long BulkFrameIntervalMs = 10;

        private long nextBulkFrameMs;

        /// <summary>
        /// One reliable packet awaiting send-queue scheduling. Packets may be transport fragments or
        /// ordinary protocol messages refused by Steam's send buffer.
        /// </summary>
        internal class Entry
        {
            public byte[] Packet;
            public SendType SendType;
            public int Attempts;
            public long NextAttemptMs;
            public int Lane;
            public byte OriginalType;
            public long TransferId;
            public byte CoalesceGroup;
            public long CoalesceKey;

            /// <summary>
            /// True for large, replaceable content frames, which form the bulk lane;
            /// every other original type is urgent control traffic.
            /// </summary>
            public bool IsBulk => IsBulkType(OriginalType);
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
        /// Queue one reliable packet. Viewport packets can replace queued packets from older snapshots.
        /// Bulk packets are subject to the hold/replace gate: when a bulk
        /// frame starts a transfer that is not already queued (a transfer id unseen for its original
        /// message type) and the queued bulk backlog exceeds <see cref="HoldThresholdBytes"/>, all
        /// queued frames of that original type are discarded first so only the newest transfer survives.
        /// </summary>
        /// <returns>Number of stale same-type frames discarded by the hold/replace gate (0 normally).</returns>
        public int Enqueue(byte[] frame, SendType sendType)
        {
            if (frame == null)
                return 0;

            byte originalType = frame.Length > 13 ? frame[13] : (byte)0;
            long transferId = frame.Length >= 9 ? BitConverter.ToInt64(frame, 1) : 0;
            return Enqueue(frame, sendType, originalType, transferId);
        }

        public int Enqueue(byte[] packet, SendType sendType, byte originalType, long transferId, byte coalesceGroup = 0, long coalesceKey = 0)
        {
            if (packet == null)
                return 0;

            lock (queueLock)
            {
                var entry = new Entry
                {
                    Packet = packet,
                    SendType = sendType,
                    Attempts = 1,
                    NextAttemptMs = Environment.TickCount64 + FirstRetryDelayMs,
                    OriginalType = originalType,
                    TransferId = transferId,
                    CoalesceGroup = coalesceGroup,
                    CoalesceKey = coalesceKey,
                    Lane = IsBulkType(originalType) ? BulkLane : UrgentLane,
                };

                int replaced = 0;

                if (coalesceGroup != 0)
                    replaced += urgentFrames.RemoveAll(e => e.CoalesceGroup == coalesceGroup && e.CoalesceKey != coalesceKey)
                                + bulkFrames.RemoveAll(e => e.CoalesceGroup == coalesceGroup && e.CoalesceKey != coalesceKey);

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

        /// <summary>Discard queued snapshots in a coalescing group that are older than the successfully sent snapshot.</summary>
        public int DiscardOlderCoalesced(byte coalesceGroup, long coalesceKey)
        {
            lock (queueLock)
                return urgentFrames.RemoveAll(e => e.CoalesceGroup == coalesceGroup && e.CoalesceKey != coalesceKey)
                    + bulkFrames.RemoveAll(e => e.CoalesceGroup == coalesceGroup && e.CoalesceKey != coalesceKey);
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

                if (nowMs >= nextBulkFrameMs)
                {
                    int before = due.Count;
                    DrainLane(bulkFrames, nowMs, due, maxFrames: 1);

                    if (due.Count > before)
                        nextBulkFrameMs = nowMs + BulkFrameIntervalMs;
                }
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

        private static void DrainLane(List<Entry> lane, long nowMs, List<Entry> due, int maxFrames = int.MaxValue)
        {
            for (int i = 0; i < lane.Count && maxFrames > 0; )
            {
                if (lane[i].NextAttemptMs <= nowMs)
                {
                    due.Add(lane[i]);
                    lane.RemoveAt(i);
                    maxFrames--;
                }
                else
                    i++;
            }
        }

        /// <summary>True when the original message is large content rather than time-sensitive control data.</summary>
        public static bool IsBulkType(byte originalType)
            => originalType == CoopProtocol.MSG_BEATMAP_THUMB_DATA
               || originalType == CoopProtocol.MSG_BEATMAP_AUDIO_DATA
               || originalType == CoopProtocol.MSG_INSTALLED_MANIFEST
               || originalType == CoopProtocol.MSG_SONG_SELECT_VIEWPORT
               || originalType == CoopProtocol.MSG_VIEWPORT_CHUNK;

        private static void TrimLane(List<Entry> lane)
        {
            while (lane.Count > MaxFramesPerLane)
                lane.RemoveAt(0);
        }
    }
}
