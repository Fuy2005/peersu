// Copyright (c) ppy Pty Ltd <contact@pypy.sh>

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SendType = Steamworks.Data.SendType;

namespace osu.Game.Online.Steam
{
    internal sealed class PreviewClipRequestDebouncer
    {
        private int generation;
        private string pendingMd5;

        public int Schedule(string md5Hash)
        {
            if (pendingMd5 != md5Hash)
            {
                pendingMd5 = md5Hash;
                generation++;
            }

            return generation;
        }

        public bool TryConsume(int requestGeneration, string md5Hash)
        {
            if (requestGeneration != generation || pendingMd5 != md5Hash)
                return false;

            pendingMd5 = null;
            return true;
        }

        public void Cancel()
        {
            pendingMd5 = null;
            generation++;
        }
    }

    /// <summary>
    /// Peersu! beatmap asset relay (GOALS.md Part 6). Serves and receives the two asset kinds a
    /// song-select mirror needs for maps the client does not own locally:
    /// <list type="bullet">
    /// <item><description><b>Thumbnails</b> (<see cref="CoopProtocol.BeatmapThumbRequestPayload"/>) — the host
    /// downscales the set's background to a ≤640px JPEG and sends it as a single payload.</description></item>
    /// <item><description><b>Preview clips</b> (<see cref="CoopProtocol.BeatmapAudioRequestPayload"/>) — the host
    /// cuts an ~18s window starting at the map's preview time (frame-boundary MP3 slice, byte-slice or
    /// whole-file fallback), capped at 160 KB and sent as a single bounded message.</description></item>
    /// </list>
    /// The host side answers requests for maps it owns; the client side reassembles chunks strictly in order,
    /// caches the results in small LRU stores, and raises <see cref="ThumbnailReceived"/> / <see cref="ClipReceived"/>
    /// on the update thread. All file IO happens off the update thread; sends are marshalled back via
    /// <see cref="SteamP2PSession.ScheduleDelayed"/>.
    /// </summary>
    public class PeersuAssetRelay : IDisposable
    {
        /// <summary>Raised (update thread) when a relayed thumbnail for <c>md5Hash</c> was cached.</summary>
        public event Action<string> ThumbnailReceived;

        /// <summary>
        /// Raised (update thread) when a relayed preview clip for <c>md5Hash</c> was cached.
        /// <c>resumeOffsetMs</c> is the offset playback should start from: 0 for pre-cut clips
        /// (clip sample 0 == original <c>PreviewTime</c>), or the map's preview time for whole-file fallbacks.
        /// </summary>
        public event Action<string, int> ClipReceived;

        /// <summary>
        /// Raised (update thread) when a cached preview clip for <c>md5Hash</c> was extended by a subsequent
        /// slice of an in-progress stream (the whole window is not buffered yet). The track is rebuilt over
        /// the enlarged clip and playback continues without a restart.
        /// </summary>
        public event Action<string> ClipExtended;

        private const string ThumbnailKeyPrefix = "peersu-thumb:";
        private const string ClipKeyPrefix = "peersu-clip:";

        private const int ThumbnailMaxDimension = 640;
        private const int ThumbnailJpegQuality = 75;
        private const int ThumbnailPassthroughMaxBytes = 3 * 1024 * 1024;

        /// <summary>
        /// Relay thumbnail cache capacity. Keyed by the *difficulty* md5 the panel asked for, so a set with
        /// many difficulties (all sharing one set background image) can push the count past a small cap —
        /// 32 thrashed during fast carousel browsing (each eviction forced a fresh host request, producing
        /// the observed multi-per-second thumbnail re-request storm). 128 covers a full browsing session at
        /// ~40 KB per downscaled JPEG (~5 MB worst case). Internal so the loopback tests can assert the
        /// regression bound.
        /// </summary>
        internal const int ThumbnailCacheSize = 128;

        /// <summary>
        /// After a thumbnail is successfully relayed, suppress re-requests for this long even if the cache
        /// entry is evicted. Belt-and-braces loop breaker: the texture-store / ForceReload / panel-repool
        /// interactions previously re-requested evicted thumbnails continuously; the cooldown caps that at
        /// one request per hash per window regardless of caller churn.
        /// </summary>
        private const long ThumbnailRecentCooldownMs = 120_000;

        private const int ClipCacheSize = 32;
        private const int VersionedClipCacheSize = 128;
        private const int PreviewClipLengthMs = 18000;

        /// <summary>
        /// Duration of one sliding-window preview slice (~10 s of audio). Slices are cut frame-aligned,
        /// each ≤ <see cref="PreviewMaxBytes"/> bytes, and streamed sequentially (slice N+1 requested when
        /// playback is ~5 s from the end of the buffered audio) so the full track plays seamlessly while
        /// later slices prefetch in the background. Internal so the loopback tests can assert slice timing.
        /// </summary>
        internal const int PreviewSliceLengthMs = 10000;

        /// <summary>
        /// Hard cap for a relayed preview-audio transfer (160 KB). The extractor bounds every clip to
        /// this size so it goes out as a single <see cref="CoopProtocol.MSG_BEATMAP_AUDIO_DATA"/> message
        /// (one transport-fragment burst) instead of flooding the fragment send queue with paced chunks.
        /// Internal so the loopback tests can assert the single-message budget.
        /// </summary>
        internal const int PreviewMaxBytes = 160 * 1024;

        /// <summary>Requests are retried at most every few seconds (a lost request must not block forever).</summary>
        private const long RequestRetryIntervalMs = 5000;

        /// <summary>Retry a preview request if its reliable response never completes.</summary>
        internal const int PreviewClipResponseTimeoutMs = 10000;

        /// <summary>Wait for mirrored selection to settle before transferring its preview audio.</summary>
        internal const int PreviewClipRequestDebounceMs = 500;

        /// <summary>
        /// Delay between asset (preview-clip / background-thumbnail) request retries. Must be ≥
        /// <see cref="RequestRetryIntervalMs"/> so a retry passes the in-flight throttle of
        /// <see cref="RequestPreviewClip"/> / <see cref="RequestThumbnail"/>.
        /// </summary>
        private const int AssetRequestRetryDelayMs = 5000;

        /// <summary>
        /// Maximum retries for a failed asset request (send failure or host-reported failure).
        /// Transient relay hiccups recover; a permanently missing file gives up after this many
        /// attempts instead of spinning forever.
        /// </summary>
        private const int AssetRequestMaxRetries = 3;

        private readonly SteamP2PSession session;
        private readonly BeatmapManager beatmaps;
        private readonly TextureStore textures;
        private bool disposed;

        private readonly LruDictionary<string, byte[]> thumbnailCache = new LruDictionary<string, byte[]>(ThumbnailCacheSize);
        private readonly LruDictionary<string, CachedClip> clipCache = new LruDictionary<string, CachedClip>(ClipCacheSize);
        private readonly LruDictionary<string, CachedClip> versionedClipCache = new LruDictionary<string, CachedClip>(VersionedClipCacheSize);
        private readonly ITrackStore clipTrackStore;

        private readonly Dictionary<string, long> inFlightThumbnails = new Dictionary<string, long>();
        private readonly Dictionary<string, long> inFlightClips = new Dictionary<string, long>();
        private readonly Dictionary<string, PendingClip> pendingClips = new Dictionary<string, PendingClip>();
        private readonly PreviewClipRequestDebouncer previewClipRequestDebouncer = new PreviewClipRequestDebouncer();

        /// <summary>Per-md5 retry budget for failed preview-clip requests.</summary>
        private readonly Dictionary<string, int> clipRequestRetryCounts = new Dictionary<string, int>();

        /// <summary>Per-md5 retry budget for failed background-thumbnail requests.</summary>
        private readonly Dictionary<string, int> thumbRequestRetryCounts = new Dictionary<string, int>();

        /// <summary>
        /// Per-md5 timestamp of the last successful relayed thumbnail. While within
        /// <see cref="ThumbnailRecentCooldownMs"/> of the entry, <see cref="RequestThumbnail"/> is suppressed
        /// even if the cache byte entry was evicted, so panel / texture-store churn can never re-trigger a
        /// request storm for a hash whose image we already have.
        /// </summary>
        private readonly Dictionary<string, long> thumbnailReceivedAt = new Dictionary<string, long>();

        /// <summary>
        /// Incremented on every incoming audio request; in-flight transfers check it and abort when
        /// superseded (the client scrolled to a different map while a clip was still streaming).
        /// </summary>
        private int audioGeneration;

        /// <summary>
        /// The md5 of the beatmap whose preview-audio transfer is currently targeted — the last map the
        /// client requested (client side) or the last request served (host side). When it changes, any
        /// queued or partially-reassembled frames of the previous transfer are stale and get purged.
        /// </summary>
        private string currentPreviewMd5;

        /// <summary>
        /// The md5 of the beatmap whose preview slice request is currently the target (host side). Results for
        /// superseded maps are discarded instead of sent.
        /// </summary>
        private string currentSliceMd5;

        /// <summary>
        /// Monotonic revision counter: every cached clip state gets a unique revision, and the track store keys
        /// tracks by revision, so an enlarged clip (or a restarted stream) never resolves to a stale track object.
        /// </summary>
        private int nextClipRevision;

        /// <summary>Full audio files + parsed MP3 frame tables of the maps being served (host side), LRU 2.</summary>
        private readonly LruDictionary<string, HostAudioSource> hostAudioCache = new LruDictionary<string, HostAudioSource>(2);

        private readonly object hostAudioCacheLock = new object();

        /// <summary>Streams the full preview window (slice 0 + background prefetch) of the client's selected map.</summary>
        private readonly PeersuPreviewStreamer previewStreamer;

        public PeersuAssetRelay(SteamP2PSession session, BeatmapManager beatmaps, AudioManager audio, TextureStore textures)
        {
            this.session = session;
            this.beatmaps = beatmaps;
            this.textures = textures;

            // relayed thumbnails join the game's large texture store (ref-counted + purged like any other source).
            textures.AddTextureSource(new ThumbnailTextureSource(thumbnailCache));

            clipTrackStore = audio.GetTrackStore(new ClipByteStore(clipCache, versionedClipCache));

            previewStreamer = new PeersuPreviewStreamer(session, onPreviewSliceReceived);

            session.MessageReceived += onMessageReceived;
            session.MapRequestCancelled += onMapRequestEnded;
            session.MapRequestDenied += onMapRequestEnded;
            session.MapRequestTimedOut += onMapRequestEnded;
            session.OutgoingMapRequestCancelled += onMapRequestEnded;
            session.PeerConnectionLost += onPeerConnectionLost;
        }

        private void onPeerConnectionLost(bool isLocal) => onMapRequestEnded();

        private void onMapRequestEnded()
        {
            currentSliceMd5 = null;
            session.DiscardPendingFragmentSends(CoopProtocol.MSG_PREVIEW_SLICE_DATA);

            if (!string.IsNullOrEmpty(currentPreviewMd5))
                CancelPreviewStream(currentPreviewMd5);
            else
            {
                previewStreamer.Cancel();
                session.DiscardPartialFragmentReassemblies(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
            }
        }

        /// <summary>True while a coop session is connected (the relay only acts for the non-host side of requests).</summary>
        public bool IsCoopActive => session.IsCoopSessionActive;

        #region message dispatch

        private void onMessageReceived(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            if (session.IsCoopSessionActive && CoopProtocol.TryParseBeatmapThumbRequest(data, out string thumbRequestHash))
                onThumbRequest(thumbRequestHash);
            else if (session.IsCoopSessionActive && CoopProtocol.TryParseBeatmapAudioRequest(data, out string audioRequestHash, out int audioRequestPreviewTime))
                onAudioRequest(audioRequestHash, audioRequestPreviewTime);
            else if (session.IsCoopSessionActive && CoopProtocol.TryParsePreviewSliceRequest(data, out string sliceRequestHash, out int sliceRequestPreviewTime, out int sliceRequestIndex))
                onPreviewSliceRequest(sliceRequestHash, sliceRequestPreviewTime, sliceRequestIndex);
            else if (CoopProtocol.TryParseBeatmapThumbData(data, out string thumbHash, out bool thumbSuccess, out byte[] thumbData))
                onThumbData(thumbHash, thumbSuccess, thumbData);
            else if (CoopProtocol.TryParseBeatmapAudioChunk(data, out string chunkHash, out int chunkPreviewTime, out ushort chunkIndex, out ushort totalChunks, out bool chunkSuccess, out byte[] chunkData))
                onAudioChunk(chunkHash, chunkPreviewTime, chunkIndex, totalChunks, chunkSuccess, chunkData);
        }

        #endregion

        #region host: thumbnails

        private void onThumbRequest(string md5Hash)
        {
            var beatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash);
            var set = beatmap?.BeatmapSet;

            if (set == null || set.DeletePending)
            {
                Logger.Log($"Peersu!: cannot serve background thumbnail for {md5Hash} — the beatmap set is not in the local library.", LoggingTarget.Network);
                sendThumbData(md5Hash, false, Array.Empty<byte>());
                return;
            }

            // Same as the preview-audio path: GetPathForFile returns a storage-relative path, so the
            // background must be read through the beatmap manager's storage. A plain File.Exists /
            // File.OpenRead against it always failed, so every thumbnail request failed and the client
            // fell back to the (square) CDN cover — the "over-zoomed mirrored background" report.
            string backgroundFile = beatmap.Metadata?.BackgroundFile;
            string storagePath = !string.IsNullOrEmpty(backgroundFile) ? set.GetPathForFile(backgroundFile) : null;

            if (string.IsNullOrEmpty(storagePath))
            {
                backgroundFile = set.Metadata?.BackgroundFile;
                storagePath = set.GetPathForFile(backgroundFile);
            }

            if (string.IsNullOrEmpty(storagePath))
            {
                Logger.Log($"Peersu!: cannot serve background thumbnail for {md5Hash} — no file record for {backgroundFile} in the library.", LoggingTarget.Network);
                sendThumbData(md5Hash, false, Array.Empty<byte>());
                return;
            }

            Task.Run(() =>
            {
                byte[] payload = Array.Empty<byte>();
                bool success = false;

                try
                {
                    using var stream = beatmaps.GetWorkingBeatmap(beatmap)?.GetStream(storagePath);

                    if (stream == null)
                    {
                        Logger.Log($"Peersu!: cannot serve background thumbnail for {md5Hash} — the background file is missing from storage ({storagePath}).", LoggingTarget.Network);
                    }
                    else
                    {
                        byte[] data = readFully(stream);

                        // small backgrounds pass through untouched; larger ones are downscaled and re-encoded as JPEG.
                        var info = Image.Identify(new MemoryStream(data));

                        if (info != null && info.Width <= ThumbnailMaxDimension && info.Height <= ThumbnailMaxDimension && data.Length <= ThumbnailPassthroughMaxBytes)
                        {
                            payload = data;
                            success = payload.Length > 0;
                        }

                        if (!success)
                        {
                            using var image = Image.Load<Rgba32>(new MemoryStream(data));
                            image.Mutate(x => x.Resize(new ResizeOptions
                            {
                                Mode = ResizeMode.Max,
                                Size = new Size(ThumbnailMaxDimension, ThumbnailMaxDimension),
                            }));

                            using var outStream = new MemoryStream();
                            image.SaveAsJpeg(outStream, new JpegEncoder { Quality = ThumbnailJpegQuality });
                            payload = outStream.ToArray();
                            success = payload.Length > 0;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to build thumbnail for {md5Hash}: {ex}", LoggingTarget.Network);
                }

                if (!success)
                    Logger.Log($"Peersu!: could not build a background thumbnail for {md5Hash}; the client keeps its cover fallback.", LoggingTarget.Network);

                sendThumbData(md5Hash, success, payload);
            });
        }

        private void sendThumbData(string md5Hash, bool success, byte[] jpegData)
            => session.ScheduleDelayed(() => session.SendMessage(CoopProtocol.BeatmapThumbDataPayload(md5Hash, success, jpegData), SendType.Reliable), 0);

        #endregion

        #region host: preview clips

        private void onAudioRequest(string md5Hash, int previewTimeMs)
        {
            // supersede any transfer still streaming for an older request: bump the generation (aborts
            // in-flight batches) and purge the old transfer's queued fragment frames so they stop
            // occupying the paced send queue. The new clip's frames are only produced after extraction
            // completes, so every queued 0x16 frame at this point belongs to the superseded transfer.
            int generation = ++audioGeneration;

            if (!string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
                Logger.Log($"Peersu!: host preview target changed to {md5Hash}; discarding stale preview-audio frames.", LoggingTarget.Network);

            currentPreviewMd5 = md5Hash;
            session.DiscardPendingFragmentSends(CoopProtocol.MSG_BEATMAP_AUDIO_DATA);

            var beatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash);
            var set = beatmap?.BeatmapSet;

            if (set == null || set.DeletePending)
            {
                Logger.Log($"Peersu!: cannot serve preview audio for {md5Hash} — the beatmap set is not in the local library.", LoggingTarget.Network);
                sendAudioFailure(md5Hash, previewTimeMs, generation);
                return;
            }

            // GetPathForFile returns a path relative to the game's hashed file store (not a plain disk
            // path), so it must be resolved through the beatmap manager's storage rather than File.Exists.
            string storagePath = set.GetPathForFile(set.Metadata.AudioFile);

            if (string.IsNullOrEmpty(storagePath))
            {
                Logger.Log($"Peersu!: cannot serve preview audio for {md5Hash} — no file record for {set.Metadata.AudioFile} in the library.", LoggingTarget.Network);
                sendAudioFailure(md5Hash, previewTimeMs, generation);
                return;
            }

            Task.Run(() =>
            {
                byte[] clip;
                int resumeOffsetMs;

                try
                {
                    using (var stream = beatmaps.GetWorkingBeatmap(beatmap)?.GetStream(storagePath))
                    {
                        if (stream == null)
                        {
                            Logger.Log($"Peersu!: cannot serve preview audio for {md5Hash} — the audio file is missing from storage ({storagePath}).", LoggingTarget.Network);
                            clip = null;
                            resumeOffsetMs = 0;
                        }
                        else
                        {
                            clip = extractPreviewClip(readFully(stream), set.Metadata.AudioFile, previewTimeMs, out resumeOffsetMs);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to extract preview clip for {md5Hash}: {ex}", LoggingTarget.Network);
                    clip = null;
                    resumeOffsetMs = 0;
                }

                if (clip == null || clip.Length == 0)
                {
                    session.ScheduleDelayed(() => sendAudioFailure(md5Hash, previewTimeMs, generation), 0);
                    return;
                }

                session.ScheduleDelayed(() => sendAudioChunked(md5Hash, resumeOffsetMs, clip, generation), 0);
            });
        }

        /// <summary>
        /// Cuts the preview clip, always bounded to <see cref="PreviewMaxBytes"/> so it travels as a single
        /// relay message: a frame-boundary MP3 slice of [previewTime, previewTime + 18s] whose sample 0 maps
        /// to the original preview time (the client resumes from its own 0). When frame slicing is not
        /// possible (unparseable header / preview time beyond the audio), falls back to a byte slice
        /// anchored at the first frame sync (CBR bitrate estimate); non-MP3 or sync-less files are capped
        /// by a whole-file slice from the start. The client resumes at <paramref name="resumeOffsetMs"/>
        /// within whole-file results.
        /// </summary>
        private static byte[] extractPreviewClip(byte[] data, string audioFilename, int previewTimeMs, out int resumeOffsetMs)
        {
            resumeOffsetMs = 0;

            int startMs = Math.Max(0, previewTimeMs);
            bool isMp3 = Path.GetExtension(audioFilename).Equals(".mp3", StringComparison.OrdinalIgnoreCase);

            if (isMp3)
            {
                var sliced = trySliceMp3Preview(data, startMs, PreviewClipLengthMs, PreviewMaxBytes);

                if (sliced != null)
                    return sliced;

                // frame walking failed — estimate the preview-time byte offset from the first valid
                // frame sync and byte-slice from there (still bounded to a single message).
                int byteOffset = estimateMp3PreviewByteOffset(data, startMs);

                if (byteOffset >= 0 && byteOffset < data.Length)
                {
                    var byteSlice = new byte[Math.Min(PreviewMaxBytes, data.Length - byteOffset)];
                    Buffer.BlockCopy(data, byteOffset, byteSlice, 0, byteSlice.Length);

                    Logger.Log($"Peersu!: could not frame-slice {audioFilename} at {startMs} ms; byte-sliced {byteSlice.Length / 1024} KB from offset {byteOffset} instead.", LoggingTarget.Network);
                    return byteSlice;
                }
            }

            // whole-file fallback: only viable when the file fits a single bounded message; otherwise
            // cap by slicing the start of the file (better than aborting the transfer entirely).
            if (data.Length <= PreviewMaxBytes)
            {
                // the client starts playback at the requested preview offset within the whole file.
                resumeOffsetMs = startMs;
                return data;
            }

            var capped = new byte[PreviewMaxBytes];
            Buffer.BlockCopy(data, 0, capped, 0, capped.Length);

            Logger.Log($"Peersu!: {(isMp3 ? $"could not frame-slice {audioFilename}" : $"non-MP3 audio {audioFilename}")} at {startMs} ms and too large for a whole-file transfer; capped preview audio to the first {PreviewMaxBytes / 1024} KB.", LoggingTarget.Network);
            return capped;
        }

        private void sendAudioFailure(string md5Hash, int previewTimeMs, int generation)
            => sendAudioChunk(md5Hash, previewTimeMs, 0, 1, false, Array.Empty<byte>(), generation);

        private void sendAudioChunked(string md5Hash, int resumeOffsetMs, byte[] clip, int generation)
        {
            // bounded preview transfer: the extractor caps the clip at PreviewMaxBytes, so it goes out as
            // ONE 0x16 message (a single transport-fragment burst) instead of dozens of paced 64 KB chunk
            // messages that used to flood the fragment send queue on big maps.
            if (clip.Length > PreviewMaxBytes)
            {
                Logger.Log($"Peersu!: preview clip for {md5Hash} exceeds {PreviewMaxBytes / 1024} KB; transfer aborted.", LoggingTarget.Network);
                sendAudioFailure(md5Hash, resumeOffsetMs, generation);
                return;
            }

            // aborted: superseded by a newer request, or the session is no longer hosting.
            if (generation != audioGeneration || !session.IsCoopSessionActive)
                return;

            if (!sendAudioChunk(md5Hash, resumeOffsetMs, 0, 1, true, clip, generation))
                Logger.Log($"Peersu!: preview clip transfer for {md5Hash} aborted — the relay message could not be sent.", LoggingTarget.Network);
            else
                Logger.Log($"Peersu!: sent preview clip for {md5Hash} ({clip.Length / 1024} KB, resume offset {resumeOffsetMs} ms) as a single message.", LoggingTarget.Network);
        }

        private bool sendAudioChunk(string md5Hash, int previewTimeMs, ushort chunkIndex, ushort totalChunks, bool success, byte[] data, int generation)
        {
            if (generation != audioGeneration)
                return false;

            return session.SendMessage(CoopProtocol.BeatmapAudioChunkPayload(md5Hash, previewTimeMs, chunkIndex, totalChunks, success, data), SendType.Reliable);
        }

        #endregion

        #region host: preview slices

        /// <summary>
        /// Serves slice <paramref name="sliceIndex"/> of the preview window of <paramref name="md5Hash"/> that
        /// starts at <paramref name="previewTimeMs"/>: the slice is cut frame-aligned from the map's full audio
        /// (≤ <see cref="PreviewMaxBytes"/> bytes, ≤ <see cref="PreviewSliceLengthMs"/> of audio) and sent as a
        /// single 0x23 message. Results for superseded maps are discarded instead of sent.
        /// </summary>
        private void onPreviewSliceRequest(string md5Hash, int previewTimeMs, int sliceIndex)
        {
            if (!string.Equals(md5Hash, currentSliceMd5, StringComparison.Ordinal))
            {
                currentSliceMd5 = md5Hash;

                // stop stale slice frames of a superseded map from occupying the paced send queue.
                session.DiscardPendingFragmentSends(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
            }

            var beatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash);
            var set = beatmap?.BeatmapSet;

            if (set == null || set.DeletePending)
            {
                Logger.Log($"Peersu!: cannot serve preview slice {sliceIndex} for {md5Hash} — the beatmap set is not in the local library.", LoggingTarget.Network);
                sendSliceFailure(md5Hash, sliceIndex);
                return;
            }

            // GetPathForFile returns a path relative to the game's hashed file store, so it must be resolved
            // through the beatmap manager's storage rather than File.Exists.
            string storagePath = set.GetPathForFile(set.Metadata.AudioFile);

            if (string.IsNullOrEmpty(storagePath))
            {
                Logger.Log($"Peersu!: cannot serve preview slice {sliceIndex} for {md5Hash} — no file record exists for {set.Metadata.AudioFile}.", LoggingTarget.Network);
                sendSliceFailure(md5Hash, sliceIndex);
                return;
            }

            Task.Run(() =>
            {
                PreviewSlice slice = null;

                try
                {
                    var source = getHostAudioSource(md5Hash, beatmap, storagePath);

                    if (source != null)
                    {
                        if (source.FrameCount > 0)
                            slice = extractSlice(source, previewTimeMs, sliceIndex);
                        else
                        {
                            // Not frame-splittable (e.g. OGG or unparseable audio): stream sequential PreviewMaxBytes
                            // chunks from byte 0 so container headers remain intact and playback continues past 160 KB.
                            long startOffset = (long)sliceIndex * PreviewMaxBytes;

                            if (startOffset < source.Data.Length)
                            {
                                int length = (int)Math.Min(PreviewMaxBytes, source.Data.Length - startOffset);
                                var chunk = new byte[length];
                                Buffer.BlockCopy(source.Data, (int)startOffset, chunk, 0, length);

                                bool isLast = startOffset + length >= source.Data.Length;
                                int resumeOffsetMs = sliceIndex == 0 && isLast ? Math.Max(0, previewTimeMs) : 0;

                                slice = new PreviewSlice(sliceIndex, chunk, sliceIndex * PreviewSliceLengthMs, PreviewSliceLengthMs, resumeOffsetMs, isLast);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to extract preview slice {sliceIndex} for {md5Hash}: {ex}", LoggingTarget.Network);
                }

                // superseded by a newer slice request, or the session stopped hosting — discard the result.
                if (!string.Equals(md5Hash, currentSliceMd5, StringComparison.Ordinal) || !session.IsCoopSessionActive)
                    return;

                if (slice == null)
                {
                    Logger.Log($"Peersu!: cannot serve preview slice {sliceIndex} for {md5Hash} — the window ends before this slice, or the audio is not splittable.", LoggingTarget.Network);
                    sendSliceFailure(md5Hash, sliceIndex);
                    return;
                }

                Logger.Log($"Peersu!: serving preview slice {sliceIndex} for {md5Hash} ({slice.Data.Length / 1024} KB, {slice.DurationMs / 1000}s{(slice.IsLast ? ", last" : "")}).", LoggingTarget.Network);
                session.ScheduleDelayed(() => sendSliceData(md5Hash, slice), 0);
            });
        }

        /// <summary>
        /// Resolves (and caches, LRU 2) the full audio file of <paramref name="md5Hash"/> together with its
        /// parsed MP3 frame table. The frame table makes slice boundaries deterministic: the same map + preview
        /// time always produces identical slices, so retries and concurrent requests stay consistent.
        /// </summary>
        private HostAudioSource getHostAudioSource(string md5Hash, BeatmapInfo beatmap, string storagePath)
        {
            lock (hostAudioCacheLock)
            {
                if (hostAudioCache.TryGetValue(md5Hash, out HostAudioSource cached))
                    return cached;
            }

            byte[] data;

            using (var stream = beatmaps.GetWorkingBeatmap(beatmap)?.GetStream(storagePath))
            {
                if (stream == null)
                {
                    Logger.Log($"Peersu!: cannot serve preview slices for {md5Hash} — the audio file is missing from storage ({storagePath}).", LoggingTarget.Network);
                    return null;
                }

                data = readFully(stream);
            }

            var source = new HostAudioSource(data);

            Logger.Log($"Peersu!: preview source for {md5Hash}: {source.FrameCount} frames ({source.TotalDurationMs / 1000:F1}s), "
                       + $"parsed to byte {source.ParsedEndOffset} of {data.Length}, {source.ResyncCount} resync(s).", LoggingTarget.Network);

            lock (hostAudioCacheLock)
            {
                hostAudioCache.Set(md5Hash, source);
            }

            return source;
        }

        private void sendSliceData(string md5Hash, PreviewSlice slice)
        {
            if (!string.Equals(md5Hash, currentSliceMd5, StringComparison.Ordinal) || !session.IsCoopSessionActive)
                return;

            if (!session.SendMessage(CoopProtocol.PreviewSliceDataPayload(md5Hash, slice.Index, slice.StartMs, slice.DurationMs, slice.ResumeOffsetMs, slice.IsLast, true, slice.Data), SendType.Reliable))
                Logger.Log($"Peersu!: preview slice {slice.Index} for {md5Hash} could not be sent.", LoggingTarget.Network);
        }

        private void sendSliceFailure(string md5Hash, int sliceIndex)
            => session.ScheduleDelayed(() =>
            {
                if (!string.Equals(md5Hash, currentSliceMd5, StringComparison.Ordinal) || !session.IsCoopSessionActive)
                    return;

                session.SendMessage(CoopProtocol.PreviewSliceDataPayload(md5Hash, sliceIndex, 0, 0, 0, false, false, Array.Empty<byte>()), SendType.Reliable);
            }, 0);

        #endregion

        #region client: receive + cache

        private void onThumbData(string md5Hash, bool success, byte[] jpegData)
        {
            inFlightThumbnails.Remove(md5Hash);

            if (!success || jpegData == null || jpegData.Length == 0)
            {
                // host could not build/serve the thumbnail (set not in library, file missing, or the
                // send failed) — retry a bounded number of times so a transient hiccup does not leave
                // the client on the (over-zoomed) CDN cover for the whole session.
                if (session.IsSongSelectMirrored)
                    scheduleThumbRequestRetry(md5Hash);

                return;
            }

            thumbRequestRetryCounts.Remove(md5Hash);
            thumbnailCache.Set(ThumbnailKey(md5Hash), jpegData);
            thumbnailReceivedAt[md5Hash] = Environment.TickCount64;
            ThumbnailReceived?.Invoke(md5Hash);
        }

        private void onAudioChunk(string md5Hash, int resumeOffsetMs, ushort chunkIndex, ushort totalChunks, bool success, byte[] chunkData)
        {
            string key = ClipKey(md5Hash);
            inFlightClips.Remove(md5Hash);

            if (!success || chunkData == null || chunkData.Length == 0 || totalChunks == 0)
            {
                // Host-reported failure (set not in library, file missing, extraction failed, or the
                // host's send could not go out). Retry while the map is still the client's current
                // preview — a transient relay hiccup must not silence the preview for the whole
                // session. Bounded by ClipRequestMaxRetries; the host echoes the original preview
                // time in the failure payload, so the retry re-requests the same cut point.
                if (session.IsSongSelectMirrored)
                    scheduleClipRequestRetry(md5Hash, resumeOffsetMs);

                return;
            }

            PendingClip pending;

            if (chunkIndex == 0)
            {
                // chunk 0 (re)starts a transfer — anything previously pending for this map is stale.
                pendingClips.Remove(key);
                pending = new PendingClip(totalChunks, resumeOffsetMs);
                pendingClips[key] = pending;
            }
            else
            {
                // chunks must arrive strictly in order; a gap or duplicate means a stale transfer, so drop it.
                if (!pendingClips.TryGetValue(key, out pending) || pending.NextIndex != chunkIndex || pending.Chunks.Length != totalChunks)
                {
                    pendingClips.Remove(key);
                    return;
                }
            }

            pending.Chunks[chunkIndex] = chunkData;
            pending.NextIndex = chunkIndex + 1;

            if (pending.NextIndex < pending.Chunks.Length)
                return;

            pendingClips.Remove(key);
            clipRequestRetryCounts.Remove(md5Hash);

            // This legacy transfer is a single bounded clip, not necessarily the complete preview
            // window. Mark it partial so RequestPreviewStream can continue it with frame-aligned slices.
            var cached = new CachedClip(assembleClip(pending), pending.ResumeOffsetMs, ++nextClipRevision, false);
            clipCache.Set(key, cached);

            Logger.Log($"Peersu!: preview clip for {md5Hash} received ({cached.Data.Length / 1024} KB, resume offset {pending.ResumeOffsetMs} ms).", LoggingTarget.Network);
            ClipReceived?.Invoke(md5Hash, pending.ResumeOffsetMs);
        }

        private static byte[] assembleClip(PendingClip pending)
        {
            int totalLength = 0;

            foreach (var chunk in pending.Chunks)
                totalLength += chunk?.Length ?? 0;

            var clip = new byte[totalLength];
            int offset = 0;

            foreach (var chunk in pending.Chunks)
            {
                if (chunk == null)
                    continue;

                Buffer.BlockCopy(chunk, 0, clip, offset, chunk.Length);
                offset += chunk.Length;
            }

            return clip;
        }

        /// <summary>
        /// Handles a slice delivered by <see cref="PeersuPreviewStreamer"/> for the currently streamed map.
        /// Slice 0 starts a fresh window (superseding any earlier clip) and starts playback; later slices
        /// extend the buffered clip. Every state gets a unique revision, and the current revision is mirrored
        /// into the clip cache under a versioned key, so the track store always resolves to a track built
        /// over the current clip data — an enlarged clip never reuses a stale track.
        /// </summary>
        private void onPreviewSliceReceived(string md5Hash, int sliceIndex, int sliceStartMs, int sliceDurationMs, int sliceResumeOffsetMs, bool isLast, byte[] sliceData)
        {
            string key = ClipKey(md5Hash);

            if (sliceIndex == 0)
            {
                var first = new CachedClip(sliceData, sliceResumeOffsetMs, ++nextClipRevision, isLast);
                clipCache.Set(key, first);
                versionedClipCache.Set(VersionedClipKey(md5Hash, first.Revision), first);

                Logger.Log($"Peersu!: preview slice 0 received for {md5Hash} ({sliceData.Length / 1024} KB{(isLast ? ", full window" : "")}).", LoggingTarget.Network);
                ClipReceived?.Invoke(md5Hash, sliceResumeOffsetMs);
                return;
            }

            if (!clipCache.TryGetValue(key, out CachedClip existing) || existing.IsComplete)
                return; // slice 0 never arrived (or the window is already complete) — this slice is stale.

            var data = new byte[existing.Data.Length + sliceData.Length];

            Buffer.BlockCopy(existing.Data, 0, data, 0, existing.Data.Length);
            Buffer.BlockCopy(sliceData, 0, data, existing.Data.Length, sliceData.Length);

            var extended = new CachedClip(data, existing.ResumeOffsetMs, ++nextClipRevision, isLast);
            clipCache.Set(key, extended);
            versionedClipCache.Set(VersionedClipKey(md5Hash, extended.Revision), extended);

            Logger.Log($"Peersu!: preview clip for {md5Hash} extended with slice {sliceIndex} (buffered {data.Length / 1024} KB{(isLast ? ", full window" : "")}).", LoggingTarget.Network);
            ClipExtended?.Invoke(md5Hash);
        }

        #endregion

        #region client: requests

        /// <summary>
        /// Asks the host for the set background thumbnail of <paramref name="md5Hash"/>. No-op when the
        /// thumbnail is already cached, a request is in flight (or was sent within the retry interval),
        /// or this peer is the host.
        /// </summary>
        public void RequestThumbnail(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return;

            // Panel backgrounds can load on worker threads; serialize request state on the update thread.
            session.ScheduleDelayed(() => requestThumbnailOnUpdateThread(md5Hash), 0);
        }

        private void requestThumbnailOnUpdateThread(string md5Hash)
        {
            if (!session.IsCoopSessionActive)
                return;

            if (thumbnailCache.ContainsKey(ThumbnailKey(md5Hash)))
                return;

            // Loop breaker: if we already received this thumbnail recently, don't re-request it even if the
            // byte entry was evicted from the LRU. Without this, panel repooling + texture-store churn can
            // re-request the same hash repeatedly (the observed mirrored-background re-request storm).
            if (IsThumbnailRecentlyReceived(thumbnailReceivedAt, md5Hash, Environment.TickCount64))
                return;

            if (!tryBeginTrackedRequest(inFlightThumbnails, md5Hash, out _))
                return;

            if (!session.SendMessage(CoopProtocol.BeatmapThumbRequestPayload(md5Hash), SendType.NoNagle))
            {
                Logger.Log($"Peersu!: background thumbnail request for {md5Hash} could not be sent (relay not ready); will retry.", LoggingTarget.Network);
                inFlightThumbnails.Remove(md5Hash);
                scheduleThumbRequestRetry(md5Hash);
            }
        }

        /// <summary>
        /// Asks the peer for a preview clip of <paramref name="md5Hash"/> starting at <paramref name="previewTimeMs"/>.
        /// No-op when the clip is already cached / mid-reassembly or a request is in flight.
        /// </summary>
        public void RequestPreviewClip(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash) || !session.IsCoopSessionActive)
                return;

            string key = ClipKey(md5Hash);

            // beatmap change: the previous map's transfer is now stale — purge its partial assembly
            // state and any queued/partial fragment frames of it, so they cannot collide with or
            // starve the new transfer (the old "0x16 flood" scenario).
            if (!string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
            {
                currentPreviewMd5 = md5Hash;
                previewClipRequestDebouncer.Cancel();

                foreach (string staleKey in pendingClips.Keys.ToList())
                {
                    if (staleKey != key)
                        pendingClips.Remove(staleKey);
                }

                foreach (string staleMd5 in inFlightClips.Keys.ToList())
                {
                    if (staleMd5 != md5Hash)
                        inFlightClips.Remove(staleMd5);
                }

                // the previous map's retry budget is stale too — revisiting it later gets a fresh budget
                foreach (string staleMd5 in clipRequestRetryCounts.Keys.ToList())
                {
                    if (staleMd5 != md5Hash)
                        clipRequestRetryCounts.Remove(staleMd5);
                }

                session.DiscardPendingFragmentSends(CoopProtocol.MSG_BEATMAP_AUDIO_DATA);
                session.DiscardPartialFragmentReassemblies(CoopProtocol.MSG_BEATMAP_AUDIO_DATA);
            }

            if (clipCache.ContainsKey(key) || pendingClips.ContainsKey(key) || inFlightClips.ContainsKey(md5Hash))
                return;

            if (session.IsSongSelectMirrored)
            {
                int requestGeneration = previewClipRequestDebouncer.Schedule(md5Hash);

                session.ScheduleDelayed(() =>
                {
                    if (disposed || !session.IsCoopSessionActive
                        || !string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal)
                        || !previewClipRequestDebouncer.TryConsume(requestGeneration, md5Hash))
                        return;

                    requestPreviewClipNow(md5Hash, previewTimeMs);
                }, PreviewClipRequestDebounceMs);

                return;
            }

            previewClipRequestDebouncer.Cancel();
            requestPreviewClipNow(md5Hash, previewTimeMs);
        }

        private void requestPreviewClipNow(string md5Hash, int previewTimeMs)
        {
            string key = ClipKey(md5Hash);

            if (disposed || !session.IsCoopSessionActive
                || !string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal)
                || clipCache.ContainsKey(key)
                || pendingClips.ContainsKey(key)
                || inFlightClips.ContainsKey(md5Hash))
                return;

            if (!tryBeginTrackedRequest(inFlightClips, md5Hash, out long requestStartedAt))
                return;

            session.ScheduleDelayed(() =>
            {
                if (disposed || !session.IsCoopSessionActive
                    || !string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
                {
                    inFlightClips.Remove(md5Hash);
                    return;
                }

                if (!session.SendMessage(CoopProtocol.BeatmapAudioRequestPayload(md5Hash, previewTimeMs), SendType.NoNagle))
                {
                    Logger.Log($"Peersu!: preview clip request for {md5Hash} could not be sent (relay not ready); will retry.", LoggingTarget.Network);
                    inFlightClips.Remove(md5Hash);
                    scheduleClipRequestRetry(md5Hash, previewTimeMs);
                }
                else
                {
                    Logger.Log($"Peersu!: requested preview clip for {md5Hash} from the host (preview time {previewTimeMs} ms).", LoggingTarget.Network);
                    scheduleClipResponseTimeout(md5Hash, previewTimeMs, requestStartedAt);
                }
            }, 0);
        }

        /// <summary>
        /// Starts (or keeps) sliding-window preview streaming of <paramref name="md5Hash"/>: slice 0 is
        /// requested immediately and the streamer keeps requesting subsequent slices while playback approaches
        /// the end of the buffered audio, until the full track window is buffered. Requesting a different map
        /// cancels the previous stream and discards its queued/partial fragment frames, so the host only
        /// serves (and this peer only accepts) slices of the current map. Re-requesting the same map and cut
        /// point while its stream is running is a no-op.
        /// </summary>
        public void RequestPreviewStream(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash) || !session.IsCoopSessionActive)
                return;

            // the full window is already buffered — no re-transfer needed (and re-requesting would
            // restart playback from slice 0 on every subsequent selection push).
            if (clipCache.TryGetValue(ClipKey(md5Hash), out CachedClip cached) && cached.IsComplete)
                return;

            // beatmap change: cancel the previous stream and purge its queued/partial fragment frames.
            if (!string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
            {
                currentPreviewMd5 = md5Hash;

                previewStreamer.Cancel();

                session.DiscardPendingFragmentSends(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
                session.DiscardPartialFragmentReassemblies(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
            }

            previewStreamer.RequestStream(md5Hash, previewTimeMs);
        }

        public void CancelPreviewStream(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash) || !string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
                return;

            currentPreviewMd5 = null;
            previewStreamer.Cancel();
            session.DiscardPendingFragmentSends(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
            session.DiscardPartialFragmentReassemblies(CoopProtocol.MSG_PREVIEW_SLICE_DATA);
        }

        /// <summary>
        /// Schedules a bounded retry for a failed preview-clip request (send failure or host-reported
        /// extraction failure). The retry only re-requests while <paramref name="md5Hash"/> is still the
        /// client's current preview and nothing is cached/pending for it; the per-md5 counter is bounded
        /// by <see cref="AssetRequestMaxRetries"/> so a permanently missing audio file gives up instead
        /// of spinning. The delay matches <see cref="RequestRetryIntervalMs"/> so the retry passes the
        /// in-flight throttle of <see cref="RequestPreviewClip"/>.
        /// </summary>
        private void scheduleClipRequestRetry(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return;

            int attempts = (clipRequestRetryCounts.TryGetValue(md5Hash, out int count) ? count : 0) + 1;
            clipRequestRetryCounts[md5Hash] = attempts;

            if (attempts > AssetRequestMaxRetries)
            {
                Logger.Log($"Peersu!: giving up on the preview clip for {md5Hash} after {AssetRequestMaxRetries} retries.", LoggingTarget.Network);
                return;
            }

            session.ScheduleDelayed(() =>
            {
                if (!session.IsSongSelectMirrored || !session.IsCoopSessionActive)
                    return;

                // the selection moved on — a fresh request will be scheduled for the new map
                if (!string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal))
                    return;

                string key = ClipKey(md5Hash);
                if (clipCache.ContainsKey(key) || pendingClips.ContainsKey(key))
                    return;

                RequestPreviewClip(md5Hash, previewTimeMs);
            }, AssetRequestRetryDelayMs);
        }

        private void scheduleClipResponseTimeout(string md5Hash, int previewTimeMs, long requestStartedAt)
        {
            session.ScheduleDelayed(() =>
            {
                if (!session.IsSongSelectMirrored || !session.IsCoopSessionActive
                    || !string.Equals(md5Hash, currentPreviewMd5, StringComparison.Ordinal)
                    || !IsPreviewClipRequestTimedOut(inFlightClips, md5Hash, requestStartedAt, Environment.TickCount64, PreviewClipResponseTimeoutMs))
                    return;

                inFlightClips.Remove(md5Hash);

                string key = ClipKey(md5Hash);
                if (clipCache.ContainsKey(key) || pendingClips.ContainsKey(key))
                    return;

                Logger.Log($"Peersu!: preview clip request for {md5Hash} timed out without a complete response; retrying.", LoggingTarget.Network);
                scheduleClipRequestRetry(md5Hash, previewTimeMs);
            }, PreviewClipResponseTimeoutMs);
        }

        /// <summary>
        /// Schedules a bounded retry for a failed background-thumbnail request (send failure or
        /// host-reported build failure). Unlike clips, thumbnails are requested per visible card, so
        /// the retry is not gated on the current preview map — it only re-checks that nothing is
        /// cached or already in flight for <paramref name="md5Hash"/>. Bounded by
        /// <see cref="AssetRequestMaxRetries"/>.
        /// </summary>
        private void scheduleThumbRequestRetry(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return;

            int attempts = (thumbRequestRetryCounts.TryGetValue(md5Hash, out int count) ? count : 0) + 1;
            thumbRequestRetryCounts[md5Hash] = attempts;

            if (attempts > AssetRequestMaxRetries)
            {
                Logger.Log($"Peersu!: giving up on the background thumbnail for {md5Hash} after {AssetRequestMaxRetries} retries; keeping the cover fallback.", LoggingTarget.Network);
                return;
            }

            session.ScheduleDelayed(() =>
            {
                if (!session.IsSongSelectMirrored || !session.IsCoopSessionActive)
                    return;

                if (thumbnailCache.ContainsKey(ThumbnailKey(md5Hash)))
                    return;

                RequestThumbnail(md5Hash);
            }, AssetRequestRetryDelayMs);
        }

        private bool tryBeginTrackedRequest(Dictionary<string, long> inFlight, string md5Hash, out long requestStartedAt)
        {
            requestStartedAt = Environment.TickCount64;

            if (inFlight.TryGetValue(md5Hash, out long lastRequestTime) && requestStartedAt - lastRequestTime < RequestRetryIntervalMs)
                return false;

            inFlight[md5Hash] = requestStartedAt;
            return true;
        }

        internal static bool IsPreviewClipRequestTimedOut(Dictionary<string, long> inFlight, string md5Hash, long requestStartedAt, long nowMs, long timeoutMs)
            => inFlight.TryGetValue(md5Hash, out long activeRequestStartedAt)
               && activeRequestStartedAt == requestStartedAt
               && nowMs - activeRequestStartedAt >= timeoutMs;

        #endregion

        #region cached asset access

        /// <summary>Returns the cached relayed thumbnail for <paramref name="md5Hash"/>, or null when not cached / not loadable.</summary>
        public Texture GetCachedThumbnail(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return null;

            // The framework TextureStore permanently caches null misses (a queried key resolves to null on
            // every later lookup, even once the underlying store can serve data). Querying before the relay
            // bytes arrive therefore poisons the key for the whole session — the exact "background never
            // appears after the thumbnail is relayed" bug. The relay LRU is the source of truth for whether
            // ThumbnailTextureSource can serve: only touch the texture store when the bytes are present.
            if (!thumbnailCache.ContainsKey(ThumbnailKey(md5Hash)))
                return null;

            try
            {
                return textures.Get(ThumbnailKey(md5Hash));
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: cached thumbnail load failed for {md5Hash}: {ex}", LoggingTarget.Network);
                return null;
            }
        }

        /// <summary>
        /// True when <paramref name="md5Hash"/>'s thumbnail was relayed within the
        /// <see cref="ThumbnailRecentCooldownMs"/> window (per the supplied receive-time table). Used by
        /// <see cref="RequestThumbnail"/> as a loop breaker so evicted-but-known thumbnails are not
        /// re-requested under panel/texture-store churn. Internal so the loopback tests can assert the
        /// suppression semantics without a full relay instance.
        /// </summary>
        internal static bool IsThumbnailRecentlyReceived(Dictionary<string, long> receivedAt, string md5Hash, long nowMs)
            => receivedAt.TryGetValue(md5Hash, out long received) && nowMs - received < ThumbnailRecentCooldownMs;

        /// <summary>Returns the cached relayed clip track for <paramref name="md5Hash"/>, or null when not cached.</summary>
        public Track GetCachedClipTrack(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return null;

            try
            {
                if (!clipCache.TryGetValue(ClipKey(md5Hash), out CachedClip clip))
                    return null;

                // The track store caches Track objects permanently by name; to make sure an enlarged clip
                // (or a restarted stream) never resolves to a stale track, the store is keyed by the clip's
                // revision: every clip state gets a unique revision, mirrored into the cache under a
                // versioned key so the byte store can resolve it.
                string trackKey = VersionedClipKey(md5Hash, clip.Revision);

                if (!versionedClipCache.ContainsKey(trackKey))
                    versionedClipCache.Set(trackKey, clip);

                return clipTrackStore.Get(trackKey);
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: cached clip track load failed for {md5Hash}: {ex}", LoggingTarget.Network);
                return null;
            }
        }

        /// <summary>
        /// Part 4: whether a preview clip for <paramref name="md5Hash"/> is already fully assembled in the
        /// local cache — lets the client switch preview audio immediately on a difficulty change instead
        /// of waiting for a (no-op) clip request.
        /// </summary>
        public bool HasCachedClip(string md5Hash) => !string.IsNullOrEmpty(md5Hash) && clipCache.ContainsKey(ClipKey(md5Hash));

        /// <summary>
        /// Whether more slices of <paramref name="md5Hash"/>'s preview are still on their way: the buffered clip
        /// is not complete and its stream is still running. While true, reaching the end of the buffered clip
        /// means the buffer ran dry, not that the song ended, so the preview must wait instead of looping.
        /// </summary>
        public bool IsPreviewStreamPending(string md5Hash)
            => !string.IsNullOrEmpty(md5Hash)
               && clipCache.TryGetValue(ClipKey(md5Hash), out CachedClip clip)
               && !clip.IsComplete
               && string.Equals(previewStreamer.CurrentMd5, md5Hash, StringComparison.Ordinal);

        /// <summary>
        /// The offset (in ms) at which playback should resume within the cached clip for <paramref name="md5Hash"/>:
        /// 0 for pre-cut clips (their sample 0 corresponds to the original preview time), the original preview
        /// time for whole-file fallback clips. 0 when not cached.
        /// </summary>
        public int GetCachedClipResumeOffset(string md5Hash)
            => !string.IsNullOrEmpty(md5Hash) && clipCache.TryGetValue(ClipKey(md5Hash), out CachedClip clip) ? clip.ResumeOffsetMs : 0;

        #endregion

        #region disposal

        /// <summary>Unsubscribes from the session message stream; cached assets are released with the game.</summary>
        public void Dispose()
        {
            disposed = true;
            previewClipRequestDebouncer.Cancel();
            session.MessageReceived -= onMessageReceived;
            session.MapRequestCancelled -= onMapRequestEnded;
            session.MapRequestDenied -= onMapRequestEnded;
            session.MapRequestTimedOut -= onMapRequestEnded;
            session.OutgoingMapRequestCancelled -= onMapRequestEnded;
            session.PeerConnectionLost -= onPeerConnectionLost;
        }

        #endregion

        #region helpers

        private static string ThumbnailKey(string md5Hash) => ThumbnailKeyPrefix + md5Hash;

        private static string ClipKey(string md5Hash) => ClipKeyPrefix + md5Hash;

        /// <summary>
        /// Cache key of a specific clip state (revision): the track store keys tracks by this so an enlarged
        /// clip always resolves to a fresh track. The key is mirrored into <see cref="clipCache"/> whenever a
        /// track is requested, so <see cref="ClipByteStore"/> can resolve the bytes.
        /// </summary>
        private static string VersionedClipKey(string md5Hash, int revision) => ClipKey(md5Hash) + $":rev{revision}";

        #endregion

        #region MP3 frame-boundary slicing

        private static readonly int[] mpeg1Layer3Bitrates = { 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
        private static readonly int[] mpeg2Layer3Bitrates = { 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 128, 144 };
        private static readonly int[] mpeg1SampleRates = { 44100, 48000, 32000 };
        private static readonly int[] mpeg2SampleRates = { 22050, 24000, 16000 };
        private static readonly int[] mpeg25SampleRates = { 11025, 12000, 8000 };

        /// <summary>Reads a stream to its end (the audio file store may not support length-seekable reads).</summary>
        private static byte[] readFully(Stream stream)
        {
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        /// <summary>
        /// Cuts <paramref name="data"/> at MP3 frame boundaries into [startMs, startMs + lengthMs], never
        /// exceeding <paramref name="maxBytes"/> (the slice window is shortened to fit the single-message
        /// transfer cap). Returns null when the stream cannot be reliably frame-parsed (not Layer III,
        /// free/bad bitrate index, truncated frame, or <paramref name="startMs"/> beyond the audio) — the
        /// caller then falls back to a byte slice or the whole file.
        /// </summary>
        private static byte[] trySliceMp3Preview(byte[] data, int startMs, int lengthMs, int maxBytes)
        {
            int offset = skipId3v2(data);

            double currentMs = 0;
            int sliceStart = -1;
            int sliceEnd = -1;

            while (offset + 4 <= data.Length)
            {
                if (data[offset] != 0xFF || (data[offset + 1] & 0xE0) != 0xE0)
                    break; // not a frame sync — stop at trailing garbage (ID3v1 etc.).

                int versionBits = (data[offset + 1] >> 3) & 0x03;
                int layerBits = (data[offset + 1] >> 1) & 0x03;
                int bitrateIndex = (data[offset + 2] >> 4) & 0x0F;
                int sampleRateIndex = (data[offset + 2] >> 2) & 0x03;

                // only MPEG-1/2/2.5 Layer III is supported; anything else is not reliably sliceable.
                if (versionBits == 1 || layerBits != 1 || bitrateIndex == 0 || bitrateIndex == 15 || sampleRateIndex == 3)
                    return null;

                int bitrate = versionBits == 3
                    ? mpeg1Layer3Bitrates[bitrateIndex - 1]
                    : mpeg2Layer3Bitrates[bitrateIndex - 1];

                int sampleRate = versionBits == 3 ? mpeg1SampleRates[sampleRateIndex]
                    : versionBits == 2 ? mpeg2SampleRates[sampleRateIndex]
                    : mpeg25SampleRates[sampleRateIndex];

                int samplesPerFrame = versionBits == 3 ? 1152 : 576;
                int padding = (data[offset + 2] >> 1) & 0x01;

                int frameLength = (samplesPerFrame * bitrate * 1000) / (sampleRate * 8) + padding;

                if (frameLength < 4 || offset + frameLength > data.Length)
                    return null;

                if (sliceStart < 0 && currentMs >= startMs)
                    sliceStart = offset;

                if (sliceStart >= 0)
                {
                    // stop before the frame-boundary slice would exceed the single-message transfer cap —
                    // the preview window is shortened to fit rather than overflowing it.
                    if (offset + frameLength - sliceStart > maxBytes)
                        break;

                    sliceEnd = offset + frameLength;

                    if (currentMs >= startMs + lengthMs)
                        break;
                }

                currentMs += samplesPerFrame * 1000.0 / sampleRate;
                offset += frameLength;
            }

            if (sliceStart < 0 || sliceEnd <= sliceStart)
                return null;

            var sliced = new byte[sliceEnd - sliceStart];
            Buffer.BlockCopy(data, sliceStart, sliced, 0, sliced.Length);
            return sliced;
        }

        private static int skipId3v2(byte[] data)
        {
            if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3')
                return 0;

            // sync-safe integer body size.
            int size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
            return 10 + size;
        }

        /// <summary>
        /// Estimates the byte offset of <paramref name="startMs"/> inside an MP3 that could not be
        /// frame-walked (e.g. a corrupted header): finds the first frame sync after ID3v2, reads its
        /// bitrate, and assumes constant bitrate from there. Returns -1 when no sync can be found.
        /// </summary>
        private static int estimateMp3PreviewByteOffset(byte[] data, int startMs)
        {
            int offset = skipId3v2(data);

            while (offset + 4 <= data.Length)
            {
                if (data[offset] == 0xFF && (data[offset + 1] & 0xE0) == 0xE0)
                {
                    int versionBits = (data[offset + 1] >> 3) & 0x03;
                    int layerBits = (data[offset + 1] >> 1) & 0x03;
                    int bitrateIndex = (data[offset + 2] >> 4) & 0x0F;
                    int sampleRateIndex = (data[offset + 2] >> 2) & 0x03;

                    if (versionBits != 1 && layerBits == 1 && bitrateIndex != 0 && bitrateIndex != 15 && sampleRateIndex != 3)
                    {
                        int bitrate = versionBits == 3
                            ? mpeg1Layer3Bitrates[bitrateIndex - 1]
                            : mpeg2Layer3Bitrates[bitrateIndex - 1];

                        // CBR estimate: seconds of audio × bytes per second, anchored at the first sync.
                        long byteOffset = offset + (long)(startMs / 1000.0 * bitrate * 1000 / 8);

                        return (int)Math.Min(byteOffset, data.Length - 1);
                    }
                }

                offset++;
            }

            return -1;
        }

        /// <summary>
        /// Cuts slice <paramref name="sliceIndex"/> of the preview window of <paramref name="source"/> using
        /// deterministic cumulative packing: slices 0..N greedily take whole MP3 frames while the packed
        /// duration stays within <see cref="PreviewSliceLengthMs"/> and the packed bytes stay within
        /// <see cref="PreviewMaxBytes"/> (a slice always keeps at least one frame, so even a single oversized
        /// frame ships on its own). Because every slice is capped independently instead of being cut from a
        /// fixed grid window, the concatenated slices tile the window [previewTimeMs, EOF) exactly — no gaps
        /// even when high-bitrate files hit the byte cap mid-window. The same (file, preview time, slice
        /// index) always yields the same slice, so retries and duplicate requests stay consistent. Returns
        /// null when the slice index is past the end of the audio, or the file cannot be frame-parsed — the
        /// caller then serves the whole-file fallback slice instead.
        /// </summary>
        internal static PreviewSlice extractSlice(HostAudioSource source, int previewTimeMs, int sliceIndex)
        {
            if (source.FrameCount == 0 || sliceIndex < 0)
                return null;

            double windowStartMs = Math.Max(0, previewTimeMs);

            // the window starts inside this frame — cut at its boundary so slices never overlap.
            int startFrame = -1;
            {
                double frameStartMs = 0;

                for (int i = 0; i < source.FrameCount; i++)
                {
                    if (frameStartMs + source.FrameDurationsMs[i] > windowStartMs)
                    {
                        startFrame = i;
                        break;
                    }

                    frameStartMs += source.FrameDurationsMs[i];
                }
            }

            if (startFrame < 0)
                return null; // the preview point is past the end of the audio.

            // replay every slice from the window start up to (and including) the requested one, packing
            // frames greedily under both caps — pure function of the frame table, so it stays deterministic.
            int currentSlice = 0;
            int requestedStartFrame = -1;
            int requestedEndFrameExclusive = -1;
            double msInSlice = 0;
            long bytesInSlice = 0;

            for (int i = startFrame; i < source.FrameCount; i++)
            {
                double frameDur = source.FrameDurationsMs[i];
                long frameBytes = source.FrameEnds[i] - source.FrameOffsets[i];

                bool wouldOverflow = msInSlice > 0
                                     && (msInSlice + frameDur > PreviewSliceLengthMs || bytesInSlice + frameBytes > PreviewMaxBytes);

                if (wouldOverflow)
                {
                    if (currentSlice == sliceIndex)
                    {
                        requestedEndFrameExclusive = i; // this frame belongs to the next slice.
                        break;
                    }

                    currentSlice++;
                    msInSlice = 0;
                    bytesInSlice = 0;
                }

                if (requestedStartFrame < 0 && currentSlice == sliceIndex)
                    requestedStartFrame = i;

                msInSlice += frameDur;
                bytesInSlice += frameBytes;
            }

            if (requestedStartFrame < 0)
                return null; // the slice index is past the end of the audio.

            if (requestedEndFrameExclusive < 0)
                requestedEndFrameExclusive = source.FrameCount; // ran to EOF without overflowing → last slice.

            double startMsInWindow = 0;

            for (int i = startFrame; i < requestedStartFrame; i++)
                startMsInWindow += source.FrameDurationsMs[i];

            double sliceDurationMs = 0;

            for (int i = requestedStartFrame; i < requestedEndFrameExclusive; i++)
                sliceDurationMs += source.FrameDurationsMs[i];

            var data = new byte[source.FrameEnds[requestedEndFrameExclusive - 1] - source.FrameOffsets[requestedStartFrame]];
            Buffer.BlockCopy(source.Data, source.FrameOffsets[requestedStartFrame], data, 0, data.Length);

            // window-cut slices concatenate from the window start (clip sample 0 == original preview time for
            // slice 0), so the resume offset stays 0 and StartMs is the slice's true cumulative position.
            return new PreviewSlice(sliceIndex, data, (int)Math.Round(startMsInWindow), (int)sliceDurationMs, 0, requestedEndFrameExclusive >= source.FrameCount);
        }

        #endregion

        /// <summary>
        /// A fully assembled preview clip state: the clip data, the offset (ms) playback should resume from
        /// inside it, a unique revision (the track store keys tracks by revision, so an enlarged clip never
        /// resolves to a stale track), and whether the whole preview window is buffered (no further slices
        /// will extend this clip).
        /// </summary>
        private class CachedClip
        {
            public readonly byte[] Data;
            public readonly int ResumeOffsetMs;
            public readonly int Revision;
            public readonly bool IsComplete;

            public CachedClip(byte[] data, int resumeOffsetMs, int revision, bool isComplete)
            {
                Data = data;
                ResumeOffsetMs = resumeOffsetMs;
                Revision = revision;
                IsComplete = isComplete;
            }
        }

        /// <summary>One deterministic, frame-aligned slice of a map's preview window (host side).</summary>
        internal class PreviewSlice
        {
            public readonly int Index;
            public readonly byte[] Data;

            /// <summary>Cumulative offset (ms) of the slice inside the preview window — the summed duration of all preceding slices (slice 0 starts at 0).</summary>
            public readonly int StartMs;

            /// <summary>Duration (ms) of the audio contained in the slice.</summary>
            public readonly int DurationMs;

            /// <summary>Offset (ms) playback should resume from inside the slice data.</summary>
            public readonly int ResumeOffsetMs;

            /// <summary>True when this slice reaches the end of the track (no further slices exist).</summary>
            public readonly bool IsLast;

            public PreviewSlice(int index, byte[] data, int startMs, int durationMs, int resumeOffsetMs, bool isLast)
            {
                Index = index;
                Data = data;
                StartMs = startMs;
                DurationMs = durationMs;
                ResumeOffsetMs = resumeOffsetMs;
                IsLast = isLast;
            }
        }

        /// <summary>
        /// Full audio file of a served map (host side) plus a precomputed MP3 frame table (byte offsets and
        /// durations), which makes slice boundaries deterministic and cheap to resolve. FrameCount == 0 marks
        /// a file that cannot be frame-parsed (e.g. OGG) — the caller then serves whole-file fallback slices.
        /// </summary>
        internal class HostAudioSource
        {
            public readonly byte[] Data;

            /// <summary>Byte offsets of every parseable MP3 frame, in playback order.</summary>
            public readonly int[] FrameOffsets;

            /// <summary>Byte offsets just past each frame (FrameOffsets[i] .. FrameEnds[i]).</summary>
            public readonly int[] FrameEnds;

            /// <summary>Duration (ms) of each frame.</summary>
            public readonly double[] FrameDurationsMs;

            public int FrameCount => FrameOffsets.Length;

            /// <summary>Byte offset just past the last parsed frame (diagnostics: how much of the file the table covers).</summary>
            public readonly int ParsedEndOffset;

            /// <summary>How many times parsing skipped non-frame bytes between frames (diagnostics).</summary>
            public readonly int ResyncCount;

            public double TotalDurationMs => FrameDurationsMs.Sum();

            /// <summary>
            /// Returns the offset of the first MPEG Layer III frame at or after <paramref name="start"/> that is confirmed by
            /// another valid frame directly after it (or by ending exactly at EOF), so stray 0xFF bytes in junk are never
            /// mistaken for a frame. -1 when there is none.
            /// </summary>
            private static int findFrame(byte[] data, int start)
            {
                for (int offset = Math.Max(0, start); offset + 4 <= data.Length; offset++)
                {
                    if (!tryReadFrame(data, offset, out int frameLength, out _))
                        continue;

                    int next = offset + frameLength;

                    if (next == data.Length || tryReadFrame(data, next, out _, out _))
                        return offset;
                }

                return -1;
            }

            private static bool tryReadFrame(byte[] data, int offset, out int frameLength, out double durationMs)
            {
                frameLength = 0;
                durationMs = 0;

                if (offset + 4 > data.Length || data[offset] != 0xFF || (data[offset + 1] & 0xE0) != 0xE0)
                    return false;

                int versionBits = (data[offset + 1] >> 3) & 0x03;
                int layerBits = (data[offset + 1] >> 1) & 0x03;
                int bitrateIndex = (data[offset + 2] >> 4) & 0x0F;
                int sampleRateIndex = (data[offset + 2] >> 2) & 0x03;

                // only MPEG-1/2/2.5 Layer III is supported; anything else is not reliably sliceable.
                if (versionBits == 1 || layerBits != 1 || bitrateIndex == 0 || bitrateIndex == 15 || sampleRateIndex == 3)
                    return false;

                int bitrate = versionBits == 3
                    ? mpeg1Layer3Bitrates[bitrateIndex - 1]
                    : mpeg2Layer3Bitrates[bitrateIndex - 1];

                int sampleRate = versionBits == 3 ? mpeg1SampleRates[sampleRateIndex]
                    : versionBits == 2 ? mpeg2SampleRates[sampleRateIndex]
                    : mpeg25SampleRates[sampleRateIndex];

                int samplesPerFrame = versionBits == 3 ? 1152 : 576;
                int padding = (data[offset + 2] >> 1) & 0x01;

                // bytes per frame = samples × bitrate / sample rate (+ padding bit); the /8 is the
                // kilobit → byte conversion.
                frameLength = (samplesPerFrame * bitrate * 1000) / (sampleRate * 8) + padding;

                if (frameLength < 4 || offset + frameLength > data.Length)
                    return false;

                durationMs = samplesPerFrame * 1000.0 / sampleRate;
                return true;
            }

            public HostAudioSource(byte[] data)
            {
                Data = data;

                var offsets = new List<int>();
                var ends = new List<int>();
                var durations = new List<double>();

                int offset = findFrame(data, skipId3v2(data));

                while (offset >= 0 && offset + 4 <= data.Length)
                {
                    if (tryReadFrame(data, offset, out int frameLength, out double durationMs))
                    {
                        offsets.Add(offset);
                        ends.Add(offset + frameLength);
                        durations.Add(durationMs);
                        ParsedEndOffset = offset + frameLength;

                        offset += frameLength;
                        continue;
                    }

                    // Junk between frames (embedded tags, a corrupt frame, joined edits): resync to the next
                    // confirmed frame instead of truncating the window there. Trailing ID3v1/APE tags have no
                    // frame after them, so the scan ends the table at the real end of the audio.
                    offset = findFrame(data, offset + 1);

                    if (offset >= 0)
                        ResyncCount++;
                }

                FrameOffsets = offsets.ToArray();
                FrameEnds = ends.ToArray();
                FrameDurationsMs = durations.ToArray();
            }
        }

        private class PendingClip
        {
            /// <summary>Received chunks by index; null until the chunk arrives (strict ordering guarantees no holes at completion).</summary>
            public readonly byte[][] Chunks;
            public readonly int ResumeOffsetMs;
            public int NextIndex;

            public PendingClip(int totalChunks, int resumeOffsetMs)
            {
                Chunks = new byte[totalChunks][];
                ResumeOffsetMs = resumeOffsetMs;
            }
        }

        private class ThumbnailTextureSource : IResourceStore<TextureUpload>
        {
            private readonly LruDictionary<string, byte[]> cache;

            public ThumbnailTextureSource(LruDictionary<string, byte[]> cache)
            {
                this.cache = cache;
            }

            public TextureUpload Get(string name)
            {
                if (!name.StartsWith(ThumbnailKeyPrefix, StringComparison.Ordinal) || !cache.TryGetValue(name, out byte[] data) || data.Length == 0)
                    return null;

                return new TextureUpload(new MemoryStream(data));
            }

            public async Task<TextureUpload> GetAsync(string name, CancellationToken cancellationToken = default)
                => await Task.Run(() => Get(name), cancellationToken).ConfigureAwait(false);

            public Stream GetStream(string name)
                => name.StartsWith(ThumbnailKeyPrefix, StringComparison.Ordinal) && cache.TryGetValue(name, out byte[] data) && data.Length > 0 ? new MemoryStream(data) : null;

            public IEnumerable<string> GetAvailableResources() => cache.Keys.ToArray();

            public void Dispose()
            {
            }
        }

        private class ClipByteStore : IResourceStore<byte[]>
        {
            private readonly LruDictionary<string, CachedClip> cache;
            private readonly LruDictionary<string, CachedClip> versionedCache;

            public ClipByteStore(LruDictionary<string, CachedClip> cache, LruDictionary<string, CachedClip> versionedCache)
            {
                this.cache = cache;
                this.versionedCache = versionedCache;
            }

            private bool tryGetClip(string name, out CachedClip clip)
                => versionedCache.TryGetValue(name, out clip) || cache.TryGetValue(name, out clip);

            public byte[] Get(string name)
                => tryGetClip(name, out CachedClip clip) && clip.Data.Length > 0 ? clip.Data : null;

            public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                => await Task.Run(() => Get(name), cancellationToken).ConfigureAwait(false);

            public Stream GetStream(string name)
                => tryGetClip(name, out CachedClip clip) && clip.Data.Length > 0 ? new MemoryStream(clip.Data) : null;

            public IEnumerable<string> GetAvailableResources() => cache.Keys.Concat(versionedCache.Keys).ToArray();

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// Dictionary-backed LRU: <see cref="Set"/> re-inserts (most-recent-last) and evicts the oldest entry
        /// past capacity. Dictionary enumeration order is insertion order, so the first key is the LRU victim.
        /// </summary>
        private class LruDictionary<TKey, TValue> where TKey : notnull
        {
            private readonly Dictionary<TKey, TValue> entries = new Dictionary<TKey, TValue>();
            private readonly int capacity;

            public LruDictionary(int capacity)
            {
                this.capacity = capacity;
            }

            public int Count => entries.Count;

            public IEnumerable<TKey> Keys => entries.Keys;

            public bool ContainsKey(TKey key) => entries.ContainsKey(key);

            public bool TryGetValue(TKey key, out TValue value) => entries.TryGetValue(key, out value);

            public void Set(TKey key, TValue value)
            {
                entries.Remove(key);
                entries[key] = value;

                while (entries.Count > capacity)
                    entries.Remove(entries.Keys.First());
            }
        }
    }
}