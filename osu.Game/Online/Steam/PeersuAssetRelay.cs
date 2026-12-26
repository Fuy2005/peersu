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
    /// <summary>
    /// Peersu! beatmap asset relay (GOALS.md Part 6). Serves and receives the two asset kinds a
    /// song-select mirror needs for maps the client does not own locally:
    /// <list type="bullet">
    /// <item><description><b>Thumbnails</b> (<see cref="CoopProtocol.BeatmapThumbRequestPayload"/>) — the host
    /// downscales the set's background to a ≤640px JPEG and sends it as a single payload.</description></item>
    /// <item><description><b>Preview clips</b> (<see cref="CoopProtocol.BeatmapAudioRequestPayload"/>) — the host
    /// cuts an ~18s window starting at the map's preview time (frame-boundary MP3 slice) or, when that is not
    /// possible, sends the whole audio file; both are chunked at 64KB and paced across update ticks.</description></item>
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

        private const string ThumbnailKeyPrefix = "peersu-thumb:";
        private const string ClipKeyPrefix = "peersu-clip:";

        private const int ThumbnailMaxDimension = 640;
        private const int ThumbnailJpegQuality = 75;
        private const int ThumbnailPassthroughMaxBytes = 3 * 1024 * 1024;
        private const int ThumbnailCacheSize = 32;

        private const int ClipCacheSize = 8;
        private const int AudioChunkSize = 64 * 1024;
        private const int AudioMaxChunks = 1024;
        private const int AudioChunksPerBatch = 4;
        private const double AudioBatchIntervalMs = 30;
        private const int PreviewClipLengthMs = 18000;
        private const int WholeFileFallbackMaxBytes = 3 * 512 * 1024; // 1.5 MB (GOALS Part 6)

        /// <summary>Requests are retried at most every few seconds (a lost request must not block forever).</summary>
        private const long RequestRetryIntervalMs = 5000;

        private readonly SteamP2PSession session;
        private readonly BeatmapManager beatmaps;
        private readonly TextureStore textures;

        private readonly LruDictionary<string, byte[]> thumbnailCache = new LruDictionary<string, byte[]>(ThumbnailCacheSize);
        private readonly LruDictionary<string, CachedClip> clipCache = new LruDictionary<string, CachedClip>(ClipCacheSize);
        private readonly ITrackStore clipTrackStore;

        private readonly Dictionary<string, long> inFlightThumbnails = new Dictionary<string, long>();
        private readonly Dictionary<string, long> inFlightClips = new Dictionary<string, long>();
        private readonly Dictionary<string, PendingClip> pendingClips = new Dictionary<string, PendingClip>();

        /// <summary>
        /// Incremented on every incoming audio request; in-flight chunk batches check it and abort when
        /// superseded (the client scrolled to a different map while chunks were still streaming).
        /// </summary>
        private int audioGeneration;

        public PeersuAssetRelay(SteamP2PSession session, BeatmapManager beatmaps, AudioManager audio, TextureStore textures)
        {
            this.session = session;
            this.beatmaps = beatmaps;
            this.textures = textures;

            // relayed thumbnails join the game's large texture store (ref-counted + purged like any other source).
            textures.AddTextureSource(new ThumbnailTextureSource(thumbnailCache));

            clipTrackStore = audio.GetTrackStore(new ClipByteStore(clipCache));

            session.MessageReceived += onMessageReceived;
        }

        /// <summary>True while a coop session is connected (the relay only acts for the non-host side of requests).</summary>
        public bool IsCoopActive => session.IsCoopSessionActive;

        #region message dispatch

        private void onMessageReceived(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            if (session.IsHost)
            {
                if (CoopProtocol.TryParseBeatmapThumbRequest(data, out string thumbRequestHash))
                    onThumbRequest(thumbRequestHash);
                else if (CoopProtocol.TryParseBeatmapAudioRequest(data, out string audioRequestHash, out int audioRequestPreviewTime))
                    onAudioRequest(audioRequestHash, audioRequestPreviewTime);
            }
            else
            {
                if (CoopProtocol.TryParseBeatmapThumbData(data, out string thumbHash, out bool thumbSuccess, out byte[] thumbData))
                    onThumbData(thumbHash, thumbSuccess, thumbData);
                else if (CoopProtocol.TryParseBeatmapAudioChunk(data, out string chunkHash, out int chunkPreviewTime, out ushort chunkIndex, out ushort totalChunks, out bool chunkSuccess, out byte[] chunkData))
                    onAudioChunk(chunkHash, chunkPreviewTime, chunkIndex, totalChunks, chunkSuccess, chunkData);
            }
        }

        #endregion

        #region host: thumbnails

        private void onThumbRequest(string md5Hash)
        {
            var set = resolveSet(md5Hash);

            if (set == null)
            {
                sendThumbData(md5Hash, false, Array.Empty<byte>());
                return;
            }

            string path = set.GetPathForFile(set.Metadata.BackgroundFile);

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                sendThumbData(md5Hash, false, Array.Empty<byte>());
                return;
            }

            Task.Run(() =>
            {
                byte[] payload = Array.Empty<byte>();
                bool success = false;

                try
                {
                    // small backgrounds pass through untouched; larger ones are downscaled and re-encoded as JPEG.
                    using (var identifyStream = File.OpenRead(path))
                    {
                        var info = Image.Identify(identifyStream);

                        if (info != null && info.Width <= ThumbnailMaxDimension && info.Height <= ThumbnailMaxDimension)
                        {
                            payload = File.ReadAllBytes(path);
                            success = payload.Length > 0 && payload.Length <= ThumbnailPassthroughMaxBytes;
                        }
                    }

                    if (!success)
                    {
                        using var image = Image.Load<Rgba32>(path);
                        image.Mutate(x => x.Resize(new ResizeOptions
                        {
                            Mode = ResizeMode.Max,
                            Size = new Size(ThumbnailMaxDimension, ThumbnailMaxDimension),
                        }));

                        using var stream = new MemoryStream();
                        image.SaveAsJpeg(stream, new JpegEncoder { Quality = ThumbnailJpegQuality });
                        payload = stream.ToArray();
                        success = payload.Length > 0;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to build thumbnail for {md5Hash}: {ex}", LoggingTarget.Network);
                }

                sendThumbData(md5Hash, success, payload);
            });
        }

        private void sendThumbData(string md5Hash, bool success, byte[] jpegData)
            => session.ScheduleDelayed(() => session.SendMessage(CoopProtocol.BeatmapThumbDataPayload(md5Hash, success, jpegData), SendType.Reliable), 0);

        #endregion

        #region host: preview clips

        private void onAudioRequest(string md5Hash, int previewTimeMs)
        {
            // supersede any transfer still streaming for an older request.
            int generation = ++audioGeneration;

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
        /// Cuts the preview clip: a frame-boundary MP3 slice of [previewTime, previewTime + 18s] whose sample 0
        /// maps to the original preview time (client resumes from its own 0), or — when slicing is not possible
        /// (non-MP3 / unparseable / preview time beyond the file) — the whole audio file (client resumes at
        /// <paramref name="resumeOffsetMs"/> within it).
        /// </summary>
        private static byte[] extractPreviewClip(byte[] data, string audioFilename, int previewTimeMs, out int resumeOffsetMs)
        {
            resumeOffsetMs = 0;

            int startMs = Math.Max(0, previewTimeMs);

            if (Path.GetExtension(audioFilename).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                var sliced = trySliceMp3Preview(data, startMs, PreviewClipLengthMs);

                if (sliced != null)
                    return sliced;

                if (data.Length > WholeFileFallbackMaxBytes)
                {
                    Logger.Log($"Peersu!: preview clip extraction failed for {audioFilename} and the audio file exceeds {WholeFileFallbackMaxBytes / 1024 / 1024} MB; skipping preview audio.", LoggingTarget.Network);
                    return null;
                }
            }
            else if (data.Length > WholeFileFallbackMaxBytes)
            {
                Logger.Log($"Peersu!: non-MP3 audio {audioFilename} exceeds {WholeFileFallbackMaxBytes / 1024 / 1024} MB and cannot be sliced; skipping preview audio.", LoggingTarget.Network);
                return null;
            }

            // whole-file fallback: the client starts playback at the requested preview offset within the full track.
            resumeOffsetMs = startMs;
            return data;
        }

        private void sendAudioFailure(string md5Hash, int previewTimeMs, int generation)
            => sendAudioChunk(md5Hash, previewTimeMs, 0, 1, false, Array.Empty<byte>(), generation);

        private void sendAudioChunked(string md5Hash, int resumeOffsetMs, byte[] clip, int generation)
        {
            int totalChunks = Math.Max(1, (clip.Length + AudioChunkSize - 1) / AudioChunkSize);

            if (totalChunks > AudioMaxChunks)
            {
                Logger.Log($"Peersu!: preview clip for {md5Hash} exceeds {AudioMaxChunks} chunks; transfer aborted.", LoggingTarget.Network);
                sendAudioFailure(md5Hash, resumeOffsetMs, generation);
                return;
            }

            sendAudioChunkBatch(md5Hash, resumeOffsetMs, clip, totalChunks, 0, generation);
        }

        private void sendAudioChunkBatch(string md5Hash, int resumeOffsetMs, byte[] clip, int totalChunks, int firstChunkIndex, int generation)
        {
            // aborted: superseded by a newer request, or the session is no longer hosting.
            if (generation != audioGeneration || !session.IsHost)
                return;

            int lastChunkIndex = Math.Min(firstChunkIndex + AudioChunksPerBatch, totalChunks) - 1;

            for (int i = firstChunkIndex; i <= lastChunkIndex; i++)
            {
                int offset = i * AudioChunkSize;
                int length = Math.Min(AudioChunkSize, clip.Length - offset);

                var chunk = new byte[length];
                Buffer.BlockCopy(clip, offset, chunk, 0, length);

                if (!sendAudioChunk(md5Hash, resumeOffsetMs, (ushort)i, (ushort)totalChunks, true, chunk, generation))
                {
                    Logger.Log($"Peersu!: preview clip streaming for {md5Hash} aborted — the relay message could not be sent.", LoggingTarget.Network);
                    return;
                }
            }

            if (lastChunkIndex + 1 < totalChunks)
            {
                session.ScheduleDelayed(() => sendAudioChunkBatch(md5Hash, resumeOffsetMs, clip, totalChunks, lastChunkIndex + 1, generation), AudioBatchIntervalMs);
            }
            else
            {
                Logger.Log($"Peersu!: finished streaming preview clip for {md5Hash} ({clip.Length / 1024} KB, resume offset {resumeOffsetMs} ms).", LoggingTarget.Network);
            }
        }

        private bool sendAudioChunk(string md5Hash, int previewTimeMs, ushort chunkIndex, ushort totalChunks, bool success, byte[] data, int generation)
        {
            if (generation != audioGeneration)
                return false;

            return session.SendMessage(CoopProtocol.BeatmapAudioChunkPayload(md5Hash, previewTimeMs, chunkIndex, totalChunks, success, data), SendType.Reliable);
        }

        #endregion

        #region client: receive + cache

        private void onThumbData(string md5Hash, bool success, byte[] jpegData)
        {
            inFlightThumbnails.Remove(md5Hash);

            if (!success || jpegData == null || jpegData.Length == 0)
                return;

            thumbnailCache.Set(ThumbnailKey(md5Hash), jpegData);
            ThumbnailReceived?.Invoke(md5Hash);
        }

        private void onAudioChunk(string md5Hash, int resumeOffsetMs, ushort chunkIndex, ushort totalChunks, bool success, byte[] chunkData)
        {
            string key = ClipKey(md5Hash);
            inFlightClips.Remove(md5Hash);

            if (!success || chunkData == null || chunkData.Length == 0 || totalChunks == 0)
                return;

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

            var cached = new CachedClip(assembleClip(pending), pending.ResumeOffsetMs);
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

        #endregion

        #region client: requests

        /// <summary>
        /// Asks the host for the set background thumbnail of <paramref name="md5Hash"/>. No-op when the
        /// thumbnail is already cached, a request is in flight (or was sent within the retry interval),
        /// or this peer is the host.
        /// </summary>
        public void RequestThumbnail(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash) || session.IsHost || !session.IsCoopSessionActive)
                return;

            if (thumbnailCache.ContainsKey(ThumbnailKey(md5Hash)))
                return;

            if (!tryBeginTrackedRequest(inFlightThumbnails, md5Hash))
                return;

            session.ScheduleDelayed(() =>
            {
                if (!session.SendMessage(CoopProtocol.BeatmapThumbRequestPayload(md5Hash), SendType.NoNagle))
                    inFlightThumbnails.Remove(md5Hash);
            }, 0);
        }

        /// <summary>
        /// Asks the host for a preview clip of <paramref name="md5Hash"/> starting at <paramref name="previewTimeMs"/>.
        /// No-op when the clip is already cached / mid-reassembly, a request is in flight, or this peer is the host.
        /// </summary>
        public void RequestPreviewClip(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash) || session.IsHost || !session.IsCoopSessionActive)
                return;

            string key = ClipKey(md5Hash);

            if (clipCache.ContainsKey(key) || pendingClips.ContainsKey(key))
                return;

            if (!tryBeginTrackedRequest(inFlightClips, md5Hash))
                return;

            session.ScheduleDelayed(() =>
            {
                if (!session.SendMessage(CoopProtocol.BeatmapAudioRequestPayload(md5Hash, previewTimeMs), SendType.NoNagle))
                {
                    Logger.Log($"Peersu!: preview clip request for {md5Hash} could not be sent (relay not ready); will retry.", LoggingTarget.Network);
                    inFlightClips.Remove(md5Hash);
                }
                else
                {
                    Logger.Log($"Peersu!: requested preview clip for {md5Hash} from the host (preview time {previewTimeMs} ms).", LoggingTarget.Network);
                }
            }, 0);
        }

        private bool tryBeginTrackedRequest(Dictionary<string, long> inFlight, string md5Hash)
        {
            long now = Environment.TickCount64;

            if (inFlight.TryGetValue(md5Hash, out long lastRequestTime) && now - lastRequestTime < RequestRetryIntervalMs)
                return false;

            inFlight[md5Hash] = now;
            return true;
        }

        #endregion

        #region cached asset access

        /// <summary>Returns the cached relayed thumbnail for <paramref name="md5Hash"/>, or null when not cached / not loadable.</summary>
        public Texture GetCachedThumbnail(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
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

        /// <summary>Returns a fresh loopable track for the cached relayed clip of <paramref name="md5Hash"/>, or null when not cached.</summary>
        public Track GetCachedClipTrack(string md5Hash)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return null;

            try
            {
                return clipTrackStore.Get(ClipKey(md5Hash));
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
            session.MessageReceived -= onMessageReceived;
        }

        #endregion

        #region helpers

        private BeatmapSetInfo resolveSet(string md5Hash)
        {
            var beatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash);
            var set = beatmap?.BeatmapSet;

            if (set == null || set.DeletePending)
                return null;

            return set;
        }

        private static string ThumbnailKey(string md5Hash) => ThumbnailKeyPrefix + md5Hash;

        private static string ClipKey(string md5Hash) => ClipKeyPrefix + md5Hash;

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
        /// Cuts <paramref name="data"/> at MP3 frame boundaries into [startMs, startMs + lengthMs]. Returns null
        /// when the stream cannot be reliably frame-parsed (not Layer III, free/bad bitrate index, truncated
        /// frame, or <paramref name="startMs"/> beyond the audio) — the caller then falls back to the whole file.
        /// </summary>
        private static byte[] trySliceMp3Preview(byte[] data, int startMs, int lengthMs)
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

                int frameLength = (samplesPerFrame * bitrate * 1000) / sampleRate + padding;

                if (frameLength < 4 || offset + frameLength > data.Length)
                    return null;

                if (sliceStart < 0 && currentMs >= startMs)
                    sliceStart = offset;

                if (sliceStart >= 0)
                {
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

        #endregion

        /// <summary>A fully assembled preview clip plus the offset (ms) at which playback should resume within it.</summary>
        private class CachedClip
        {
            public readonly byte[] Data;
            public readonly int ResumeOffsetMs;

            public CachedClip(byte[] data, int resumeOffsetMs)
            {
                Data = data;
                ResumeOffsetMs = resumeOffsetMs;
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

            public ClipByteStore(LruDictionary<string, CachedClip> cache)
            {
                this.cache = cache;
            }

            public byte[] Get(string name)
                => cache.TryGetValue(name, out CachedClip clip) && clip.Data.Length > 0 ? clip.Data : null;

            public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                => await Task.Run(() => Get(name), cancellationToken).ConfigureAwait(false);

            public Stream GetStream(string name)
                => cache.TryGetValue(name, out CachedClip clip) && clip.Data.Length > 0 ? new MemoryStream(clip.Data) : null;

            public IEnumerable<string> GetAvailableResources() => cache.Keys.ToArray();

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