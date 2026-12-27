// Copyright (c) pypy Pty Ltd <contact@pypy.sh>. Licensed under the MIT License.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.IO;
using System.Text;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Peersu! beatmap asset transfer wire format (Part 6): thumbnail relay (0x13/0x14) and preview
    /// audio chunked streaming (0x15/0x16) for maps the client does not own locally. All payloads use
    /// <see cref="BinaryWriter"/> length-prefixed strings, matching the other song-select messages.
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Thumbnail request (client → host): <c>[id][string md5Hash]</c>. Sent with SendType.NoNagle.
        /// Only sent for maps the host owns locally (the host silently ignores requests it cannot serve).
        /// </summary>
        public const byte MSG_BEATMAP_THUMB_REQ = 0x13;

        /// <summary>
        /// Thumbnail response (host → client): <c>[id][string md5Hash][bool success][int length][byte[] jpeg]</c>.
        /// Sent with SendType.Reliable. On failure <c>success</c> is false and <c>jpeg</c> is empty.
        /// </summary>
        public const byte MSG_BEATMAP_THUMB_DATA = 0x14;

        /// <summary>
        /// Preview audio request (client → host): <c>[id][string md5Hash][int previewTimeMs]</c>.
        /// Sent with SendType.NoNagle. A newer request for a different map cancels any in-flight transfer.
        /// </summary>
        public const byte MSG_BEATMAP_AUDIO_REQ = 0x15;

        /// <summary>
        /// Preview audio chunk (host → client): <c>[id][md5Hash][previewTimeMs][chunkIndex]
        /// [totalChunks][success][data]</c>. Sent with SendType.Reliable. The extractor bounds every clip
        /// to 384 KB, so a transfer is normally a single message (chunkIndex 0, totalChunks 1); the
        /// chunked wire format is retained for compatibility. A <c>success</c> = false marker aborts
        /// the transfer without a payload.
        /// </summary>
        public const byte MSG_BEATMAP_AUDIO_DATA = 0x16;

        /// <summary>
        /// Safety cap for a single thumbnail / chunk payload. Thumbnails are downscaled JPEGs (~25-60 KB)
        /// and preview clips are capped at 384 KB, so this only rejects malformed or hostile payloads.
        /// </summary>
        private const int MAX_ASSET_PAYLOAD_LENGTH = 4 * 1024 * 1024;

        /// <summary>
        /// Safety cap for the chunk count of one audio transfer (legacy 64 KB chunks → 64 MB ceiling).
        /// Real transfers are single bounded messages; this only rejects malformed or hostile payloads.
        /// </summary>
        private const int MAX_AUDIO_CHUNK_COUNT = 1024;

        public static byte[] BeatmapThumbRequestPayload(string md5Hash)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_BEATMAP_THUMB_REQ);
                writer.Write(md5Hash ?? string.Empty);
            }

            return stream.ToArray();
        }

        public static bool TryParseBeatmapThumbRequest(byte[] data, out string md5Hash)
        {
            md5Hash = string.Empty;

            if (data == null || data.Length == 0 || data[0] != MSG_BEATMAP_THUMB_REQ)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                return !string.IsNullOrEmpty(md5Hash);
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] BeatmapThumbDataPayload(string md5Hash, bool success, byte[] jpegData)
        {
            jpegData ??= Array.Empty<byte>();

            if (jpegData.Length > MAX_ASSET_PAYLOAD_LENGTH)
                throw new ArgumentOutOfRangeException(nameof(jpegData));

            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_BEATMAP_THUMB_DATA);
                writer.Write(md5Hash ?? string.Empty);
                writer.Write(success);
                writer.Write(jpegData.Length);
                writer.Write(jpegData);
            }

            return stream.ToArray();
        }

        public static bool TryParseBeatmapThumbData(byte[] data, out string md5Hash, out bool success, out byte[] jpegData)
        {
            md5Hash = string.Empty;
            success = false;
            jpegData = Array.Empty<byte>();

            if (data == null || data.Length == 0 || data[0] != MSG_BEATMAP_THUMB_DATA)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                success = reader.ReadBoolean();

                int length = reader.ReadInt32();

                if (length < 0 || length > MAX_ASSET_PAYLOAD_LENGTH)
                    return false;

                if (!success)
                    return true;

                jpegData = reader.ReadBytes(length);
                return jpegData.Length == length;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] BeatmapAudioRequestPayload(string md5Hash, int previewTimeMs)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_BEATMAP_AUDIO_REQ);
                writer.Write(md5Hash ?? string.Empty);
                writer.Write(previewTimeMs);
            }

            return stream.ToArray();
        }

        public static bool TryParseBeatmapAudioRequest(byte[] data, out string md5Hash, out int previewTimeMs)
        {
            md5Hash = string.Empty;
            previewTimeMs = 0;

            if (data == null || data.Length == 0 || data[0] != MSG_BEATMAP_AUDIO_REQ)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                previewTimeMs = reader.ReadInt32();
                return !string.IsNullOrEmpty(md5Hash);
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        /// <summary>
        /// Sliding-window preview slice request (client → host): <c>[id][string md5Hash][int previewTimeMs][int sliceIndex]</c>.
        /// Sent with SendType.Reliable (Lane 1) — a lost request would stall the whole slice chain until the
        /// retry budget expires. Slice 0 is requested immediately when the map is selected; slice N+1 is
        /// requested when playback is ~5 s from the end of the buffered audio (see <c>PeersuPreviewStreamer</c>).
        /// Every request is tagged with the map md5 so the host (and the client's discard logic) can cancel
        /// slices belonging to a superseded selection.
        /// </summary>
        public const byte MSG_PREVIEW_SLICE_REQ = 0x22;

        /// <summary>
        /// Sliding-window preview slice response (host → client):
        /// <c>[id][string md5Hash][int sliceIndex][int sliceStartMs][int sliceDurationMs][int sliceResumeOffsetMs][bool isLast][bool success][int length][byte[] data]</c>.
        /// Sent with SendType.Reliable (Lane 1). <c>sliceStartMs</c> is the offset of the slice within the
        /// preview window (slice 0 starts at 0), <c>sliceDurationMs</c> the audio duration of the slice — the
        /// client schedules the next request <c>duration - 5000 ms</c> after arrival so the buffer never
        /// runs dry — <c>sliceResumeOffsetMs</c> the offset playback should resume from inside the slice
        /// data (0 for window-cut slices, the original preview time for whole-file fallback slices) — and
        /// <c>isLast</c> marks the slice that reaches the end of the track. A <c>success</c>
        /// of false (map not servable, slice index past the end, unparseable audio) stops the chain.
        /// </summary>
        public const byte MSG_PREVIEW_SLICE_DATA = 0x23;

        public static byte[] PreviewSliceRequestPayload(string md5Hash, int previewTimeMs, int sliceIndex)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_PREVIEW_SLICE_REQ);
                writer.Write(md5Hash ?? string.Empty);
                writer.Write(previewTimeMs);
                writer.Write(sliceIndex);
            }

            return stream.ToArray();
        }

        public static bool TryParsePreviewSliceRequest(byte[] data, out string md5Hash, out int previewTimeMs, out int sliceIndex)
        {
            md5Hash = string.Empty;
            previewTimeMs = 0;
            sliceIndex = 0;

            if (data == null || data.Length == 0 || data[0] != MSG_PREVIEW_SLICE_REQ)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                previewTimeMs = reader.ReadInt32();
                sliceIndex = reader.ReadInt32();
                return !string.IsNullOrEmpty(md5Hash) && sliceIndex >= 0;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] PreviewSliceDataPayload(string md5Hash, int sliceIndex, int sliceStartMs, int sliceDurationMs, int sliceResumeOffsetMs, bool isLast, bool success, byte[] data)
        {
            data ??= Array.Empty<byte>();

            if (data.Length > MAX_SLICE_PAYLOAD_LENGTH)
                throw new ArgumentOutOfRangeException(nameof(data));

            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_PREVIEW_SLICE_DATA);
                writer.Write(md5Hash ?? string.Empty);
                writer.Write(sliceIndex);
                writer.Write(sliceStartMs);
                writer.Write(sliceDurationMs);
                writer.Write(sliceResumeOffsetMs);
                writer.Write(isLast);
                writer.Write(success);
                writer.Write(data.Length);
                writer.Write(data);
            }

            return stream.ToArray();
        }

        public static bool TryParsePreviewSliceData(byte[] data, out string md5Hash, out int sliceIndex, out int sliceStartMs, out int sliceDurationMs, out int sliceResumeOffsetMs, out bool isLast, out bool success, out byte[] sliceData)
        {
            md5Hash = string.Empty;
            sliceIndex = 0;
            sliceStartMs = 0;
            sliceDurationMs = 0;
            sliceResumeOffsetMs = 0;
            isLast = false;
            success = false;
            sliceData = Array.Empty<byte>();

            if (data == null || data.Length == 0 || data[0] != MSG_PREVIEW_SLICE_DATA)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                sliceIndex = reader.ReadInt32();
                sliceStartMs = reader.ReadInt32();
                sliceDurationMs = reader.ReadInt32();
                sliceResumeOffsetMs = reader.ReadInt32();
                isLast = reader.ReadBoolean();
                success = reader.ReadBoolean();

                int length = reader.ReadInt32();

                if (length < 0 || length > MAX_SLICE_PAYLOAD_LENGTH)
                    return false;

                if (!success)
                    return true;

                sliceData = reader.ReadBytes(length);
                return sliceData.Length == length;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        /// <summary>
        /// Slice payload ceiling: every slice is bounded to <c>PeersuAssetRelay.PreviewMaxBytes</c> (160 KB)
        /// of MP3 data plus the small fixed header, so a slice always travels as a single message. The cap
        /// only rejects malformed or hostile payloads.
        /// </summary>
        private const int MAX_SLICE_PAYLOAD_LENGTH = 256 * 1024;

        public static byte[] BeatmapAudioChunkPayload(string md5Hash, int previewTimeMs, ushort chunkIndex, ushort totalChunks, bool success, byte[] data)
        {
            data ??= Array.Empty<byte>();

            if (data.Length > MAX_ASSET_PAYLOAD_LENGTH)
                throw new ArgumentOutOfRangeException(nameof(data));

            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_BEATMAP_AUDIO_DATA);
                writer.Write(md5Hash ?? string.Empty);
                writer.Write(previewTimeMs);
                writer.Write(chunkIndex);
                writer.Write(totalChunks);
                writer.Write(success);
                writer.Write(data.Length);
                writer.Write(data);
            }

            return stream.ToArray();
        }

        public static bool TryParseBeatmapAudioChunk(byte[] data, out string md5Hash, out int previewTimeMs, out ushort chunkIndex, out ushort totalChunks, out bool success, out byte[] chunkData)
        {
            md5Hash = string.Empty;
            previewTimeMs = 0;
            chunkIndex = 0;
            totalChunks = 0;
            success = false;
            chunkData = Array.Empty<byte>();

            if (data == null || data.Length == 0 || data[0] != MSG_BEATMAP_AUDIO_DATA)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                md5Hash = reader.ReadString();
                previewTimeMs = reader.ReadInt32();
                chunkIndex = reader.ReadUInt16();
                totalChunks = reader.ReadUInt16();
                success = reader.ReadBoolean();

                int length = reader.ReadInt32();

                if (length < 0 || length > MAX_ASSET_PAYLOAD_LENGTH)
                    return false;

                if (!success)
                    return true;

                chunkData = reader.ReadBytes(length);
                return chunkData.Length == length;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }
}