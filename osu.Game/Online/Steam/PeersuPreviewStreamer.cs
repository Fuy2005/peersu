// Copyright (c) ppy Pty Ltd <contact@pypy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using Steamworks.Data;
using osu.Framework.Logging;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Peersu! sliding-window preview streaming (client side). When an unowned map is selected, slice 0 is
    /// requested immediately; each slice response carries its audio duration, and the next slice is requested
    /// <see cref="SliceLookaheadMs"/> before the buffered audio runs out, so the preview plays seamlessly for
    /// the whole track instead of looping a single ~18 s window. Every request and response is tagged with the
    /// map md5 and a monotonically increasing generation counter: selecting a different map cancels all
    /// in-flight slices of the previous one (stale responses are discarded, pending prefetch timers never fire
    /// for a superseded stream), and a stream that reaches its final slice (<c>isLast</c>) stops requesting.
    /// </summary>
    public class PeersuPreviewStreamer
    {
        /// <summary>
        /// The next slice is requested this many milliseconds before the buffered audio ends, keeping a
        /// ~5 s prefetch margin so a slow relay response never interrupts playback.
        /// </summary>
        public const int SliceLookaheadMs = 5000;

        /// <summary>Bounded retries for a failed slice request (send failure or host-reported failure).</summary>
        private const int SliceRequestMaxRetries = 3;

        /// <summary>Delay between slice request retries (matches the relay's asset-request retry interval).</summary>
        private const int SliceRequestRetryDelayMs = 5000;

        private readonly SteamP2PSession session;

        /// <summary>
        /// Invoked (update thread) for every accepted slice, in order:
        /// <c>(md5, sliceIndex, sliceStartMs, sliceDurationMs, resumeOffsetMs, isLast, data)</c>. The relay caches slice 0 as
        /// the start of the clip and appends subsequent slices onto it. <c>resumeOffsetMs</c> is the offset
        /// playback should resume from inside the slice data (0 for window-cut slices).
        /// </summary>
        private readonly Action<string, int, int, int, int, bool, byte[]> onSliceReceived;

        /// <summary>The md5 this streamer is currently serving (null when idle).</summary>
        private string currentMd5;

        private int currentPreviewTimeMs;

        /// <summary>Index of the slice to request next (0 = first slice of the window).</summary>
        private int nextSliceIndex;

        /// <summary>
        /// Bumped on every <see cref="RequestStream"/> that supersedes the running stream; pending prefetch
        /// and retry timers check it and abort when superseded (song-change cancellation).
        /// </summary>
        private int generation;

        private int retryCount;

        /// <summary>True once the stream completed (isLast received) or gave up (retry budget exhausted).</summary>
        private bool stopped;

        public PeersuPreviewStreamer(SteamP2PSession session, Action<string, int, int, int, int, bool, byte[]> onSliceReceived)
        {
            this.session = session;
            this.onSliceReceived = onSliceReceived;

            session.MessageReceived += onMessageReceived;
        }

        /// <summary>The md5 of the map currently being streamed (null when idle or stopped).</summary>
        public string CurrentMd5 => stopped ? null : currentMd5;

        /// <summary>
        /// Starts (or keeps) streaming the full track window of <paramref name="md5Hash"/> from
        /// <paramref name="previewTimeMs"/>. Re-requesting the same map and cut point while its stream is
        /// running is a no-op — playback is never restarted by a redundant selection push. Requesting a
        /// different map (or a different cut point of the same map) supersedes the running stream: all its
        /// in-flight slices and pending timers are cancelled and slice 0 of the new window is requested
        /// immediately.
        /// </summary>
        public void RequestStream(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash) || !session.IsCoopSessionActive)
                return;

            if (!stopped && string.Equals(md5Hash, currentMd5, StringComparison.Ordinal) && previewTimeMs == currentPreviewTimeMs)
                return;

            generation++;
            currentMd5 = md5Hash;
            currentPreviewTimeMs = previewTimeMs;
            nextSliceIndex = 0;
            retryCount = 0;
            stopped = false;

            RequestSlice(0);
        }

        /// <summary>
        /// Cancels the current stream (map change / window already fully buffered): all pending prefetch and
        /// retry timers abort and in-flight slice responses are discarded. A later
        /// <see cref="RequestStream"/> starts fresh.
        /// </summary>
        public void Cancel()
        {
            generation++;
            stopped = true;
        }

        /// <summary>Requests <paramref name="sliceIndex"/> of the current stream's window (Lane 1 / Reliable).</summary>
        private void RequestSlice(int sliceIndex)
        {
            int gen = generation;
            string md5 = currentMd5;
            int previewTimeMs = currentPreviewTimeMs;

            session.ScheduleDelayed(() =>
            {
                // superseded by a newer selection, or the stream completed/gave up while queued.
                if (gen != generation || stopped || !string.Equals(md5, currentMd5, StringComparison.Ordinal))
                    return;

                if (!session.SendMessage(CoopProtocol.PreviewSliceRequestPayload(md5, previewTimeMs, sliceIndex), SendType.Reliable))
                {
                    Logger.Log($"Peersu!: preview slice {sliceIndex} request for {md5} could not be sent (relay not ready); will retry.", LoggingTarget.Network);
                    scheduleSliceRetry(sliceIndex);
                }
            }, 0);
        }

        private void onMessageReceived(byte[] data)
        {
            if (!CoopProtocol.TryParsePreviewSliceData(data, out string md5Hash, out int sliceIndex, out int sliceStartMs, out int sliceDurationMs, out int sliceResumeOffsetMs, out bool isLast, out bool success, out byte[] sliceData))
                return;

            // song changed while this slice was in flight — discard it (and its stream is already superseded).
            if (stopped || !string.Equals(md5Hash, currentMd5, StringComparison.Ordinal))
                return;

            if (!success || sliceData == null || sliceData.Length == 0)
            {
                // host cannot serve this slice (map not servable, slice index past the end, unparseable audio).
                scheduleSliceRetry(sliceIndex);
                return;
            }

            // slices are requested strictly sequentially; anything else is a stale/duplicate response.
            if (sliceIndex != nextSliceIndex)
                return;

            nextSliceIndex++;
            retryCount = 0;

            onSliceReceived(md5Hash, sliceIndex, sliceStartMs, sliceDurationMs, sliceResumeOffsetMs, isLast, sliceData);

            if (isLast)
            {
                // the whole track window is buffered — stop requesting.
                stopped = true;
                return;
            }

            // prefetch the next slice well before the buffered audio ends (even under DT/NC rate mods)
            // so the sliding window never runs dry on a slow relay or accelerated playback.
            int delayMs = Math.Max(0, Math.Min(sliceDurationMs - SliceLookaheadMs, sliceDurationMs / 3));
            int gen = generation;

            session.ScheduleDelayed(() =>
            {
                if (gen != generation || stopped)
                    return;

                RequestSlice(nextSliceIndex);
            }, delayMs);
        }

        /// <summary>
        /// Schedules a bounded retry for a failed slice request. The retry only re-requests while the stream
        /// is still current; once the budget is exhausted the stream stops (a re-selection starts it fresh).
        /// </summary>
        private void scheduleSliceRetry(int sliceIndex)
        {
            retryCount++;

            if (retryCount > SliceRequestMaxRetries)
            {
                Logger.Log($"Peersu!: giving up on preview streaming for {currentMd5} after {SliceRequestMaxRetries} slice retries.");
                stopped = true;
                return;
            }

            int gen = generation;

            session.ScheduleDelayed(() =>
            {
                if (gen != generation || stopped)
                    return;

                RequestSlice(sliceIndex);
            }, SliceRequestRetryDelayMs);
        }

        /// <summary>Unsubscribes from the session message stream.</summary>
        public void Dispose()
        {
            session.MessageReceived -= onMessageReceived;
        }
    }
}