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