// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Universal transport-level packet fragmentation (GOALS.md Run 7 Part 1). Any outbound session
    /// message larger than <see cref="TRANSPORT_CHUNK_MAX_BYTES"/> (12 KB / 12,288 bytes — preview audio
    /// chunks 0x16, viewport snapshots 0x0D/0x1A, manifests, etc.) is split by <see cref="SteamP2PSession"/>
    /// into ≤12 KB <see cref="MSG_TRANSPORT_FRAGMENT"/> frames and paced through a retry queue on
    /// <c>Result.LimitExceeded</c> backpressure instead of being dropped. The receiver reassembles the
    /// original message (keyed by <c>transferId</c>) before it is dispatched to the regular protocol
    /// pipeline, so every consumer sees whole messages exactly as before.
    /// <para>
    /// Wire format: <c>[id][long transferId][ushort chunkIndex][ushort totalChunks][byte originalType]
    /// [int length][byte[] chunkData]</c> — 18-byte header followed by the payload slice.
    /// </para>
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Transport fragment frame. Never dispatched to consumers directly — <see cref="SteamP2PSession"/>
        /// consumes it during reassembly and only forwards completed original messages.
        /// </summary>
        public const byte MSG_TRANSPORT_FRAGMENT = 0x1B;

        /// <summary>
        /// Maximum bytes of original-message payload carried per fragment frame (12 KB / 12,288 bytes).
        /// Messages at or below this size travel as a single packet, unfragmented.
        /// </summary>
        public const int TRANSPORT_CHUNK_MAX_BYTES = 12 * 1024;

        /// <summary>
        /// Fragment frame header size: message id (1) + transfer id (8) + chunk index (2) + total chunks (2)
        /// + original message type (1) + payload length (4) = 18 bytes.
        /// </summary>
        private const int TRANSPORT_FRAGMENT_HEADER_BYTES = 18;

        /// <summary>
        /// Upper bound on fragments per transfer (12 KB × 1024 = 12 MB ceiling — real messages are ≤ ~1 MB).
        /// Malformed envelopes exceeding this are rejected during parsing.
        /// </summary>
        public const int MAX_TRANSPORT_FRAGMENT_COUNT = 1024;

        /// <summary>Number of fragment frames needed to carry an original payload of the given length.</summary>
        public static int TransportFragmentCount(int originalPayloadLength)
        {
            if (originalPayloadLength <= 0)
                return 1;

            return Math.Min(MAX_TRANSPORT_FRAGMENT_COUNT, (originalPayloadLength + TRANSPORT_CHUNK_MAX_BYTES - 1) / TRANSPORT_CHUNK_MAX_BYTES);
        }

        /// <summary>
        /// Builds one fragment frame carrying <paramref name="chunkIndex"/>'s slice of the original
        /// payload. The frame's type byte records the original message's leading type byte so the
        /// receiver can validate the reassembled message and log mis-fragments.
        /// </summary>
        public static byte[] TransportFragmentPayload(long transferId, ushort chunkIndex, ushort totalChunks, byte[] originalPayload)
        {
            ArgumentNullException.ThrowIfNull(originalPayload);

            int chunkStart = checked(chunkIndex * TRANSPORT_CHUNK_MAX_BYTES);
            int chunkLength = Math.Min(TRANSPORT_CHUNK_MAX_BYTES, originalPayload.Length - chunkStart);

            var frame = new byte[TRANSPORT_FRAGMENT_HEADER_BYTES + chunkLength];

            frame[0] = MSG_TRANSPORT_FRAGMENT;

            // transfer id (little endian, 8 bytes)
            for (int i = 0; i < 8; i++)
                frame[1 + i] = (byte)((ulong)transferId >> (8 * i));

            // chunk index / total chunks (little endian, 2 bytes each)
            frame[9] = (byte)(chunkIndex & 0xFF);
            frame[10] = (byte)(chunkIndex >> 8);
            frame[11] = (byte)(totalChunks & 0xFF);
            frame[12] = (byte)(totalChunks >> 8);

            // original message type (1 byte) + payload length (little endian, 4 bytes)
            frame[13] = originalPayload.Length > 0 ? originalPayload[0] : (byte)0;
            frame[14] = (byte)(chunkLength & 0xFF);
            frame[15] = (byte)((chunkLength >> 8) & 0xFF);
            frame[16] = (byte)((chunkLength >> 16) & 0xFF);
            frame[17] = (byte)((chunkLength >> 24) & 0xFF);

            Array.Copy(originalPayload, chunkStart, frame, TRANSPORT_FRAGMENT_HEADER_BYTES, chunkLength);
            return frame;
        }

        /// <summary>
        /// Parses a fragment frame. Returns false for anything that is not a well-formed
        /// <see cref="MSG_TRANSPORT_FRAGMENT"/> frame (wrong id, out-of-range indices, wrong declared
        /// length, or oversized payload).
        /// </summary>
        public static bool TryParseTransportFragment(byte[] data, out long transferId, out ushort chunkIndex, out ushort totalChunks, out byte originalType, out byte[] chunkData)
        {
            transferId = 0;
            chunkIndex = 0;
            totalChunks = 0;
            originalType = 0;
            chunkData = null;

            if (data == null || data.Length <= TRANSPORT_FRAGMENT_HEADER_BYTES || data[0] != MSG_TRANSPORT_FRAGMENT)
                return false;

            ulong id = 0;
            for (int i = 0; i < 8; i++)
                id |= (ulong)data[1 + i] << (8 * i);
            transferId = (long)id;

            chunkIndex = (ushort)(data[9] | (data[10] << 8));
            totalChunks = (ushort)(data[11] | (data[12] << 8));
            originalType = data[13];

            int length = data[14] | (data[15] << 8) | (data[16] << 16) | (data[17] << 24);

            if (totalChunks == 0 || totalChunks > MAX_TRANSPORT_FRAGMENT_COUNT || chunkIndex >= totalChunks)
                return false;

            if (length < 0 || length > TRANSPORT_CHUNK_MAX_BYTES || length != data.Length - TRANSPORT_FRAGMENT_HEADER_BYTES)
                return false;

            chunkData = new byte[length];
            Array.Copy(data, TRANSPORT_FRAGMENT_HEADER_BYTES, chunkData, 0, length);
            return true;
        }
    }
}