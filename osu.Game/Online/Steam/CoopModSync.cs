// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.IO;

#nullable disable

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Difficulty Adjust parameter state synced between co-op players (GOALS.md Part 4). The driver
    /// broadcasts CS / OD / HP / ExtendedLimits tweaks so both players play the same difficulty; the
    /// mirroring client reverts local edits to those settings back to the last synced values.
    /// <para>
    /// ApproachRate is intentionally absent: AR stays client-local by design (each player keeps their
    /// own approach rate), so it is never carried on the wire nor reverted on the mirroring side.
    /// </para>
    /// </summary>
    public class CoopModSyncState
    {
        /// <summary>
        /// Whether the driver currently has a Difficulty Adjust mod selected at all. When false the
        /// mirroring client leaves its own mod list untouched (DA activation itself is mirrored through
        /// the selection-sync path, not this message).
        /// </summary>
        public bool Active { get; set; }

        public float? CircleSize { get; set; }
        public float? OverallDifficulty { get; set; }
        public float? DrainRate { get; set; }
        public bool ExtendedLimits { get; set; }
    }

    /// <summary>
    /// Peersu! Difficulty Adjust sync messages (GOALS.md Part 4).
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Difficulty Adjust parameter sync: driver -> mirroring client. Sent reliably (debounced) while
        /// the driver tweaks CS / OD / HP / ExtendedLimits.
        /// Wire format: <c>[id][byte active][byte hasCS][float cs if hasCS][byte hasOD][float od if hasOD]
        /// [byte hasHP][float hp if hasHP][byte extendedLimits]</c>.
        /// </summary>
        public const byte MSG_MOD_SYNC = 0x21;

        public static byte[] ModSyncPayload(CoopModSyncState state)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            w.Write(MSG_MOD_SYNC);
            w.Write(state.Active);
            WriteNullableFloat(w, state.CircleSize);
            WriteNullableFloat(w, state.OverallDifficulty);
            WriteNullableFloat(w, state.DrainRate);
            w.Write(state.ExtendedLimits);

            w.Flush();
            return ms.ToArray();
        }

        public static bool TryParseModSync(byte[] data, out CoopModSyncState state)
        {
            state = null;

            if (data == null || data.Length == 0 || data[0] != MSG_MOD_SYNC)
                return false;

            try
            {
                using var ms = new MemoryStream(data, 1, data.Length - 1);
                using var r = new BinaryReader(ms);

                state = new CoopModSyncState
                {
                    Active = r.ReadBoolean(),
                    CircleSize = ReadNullableFloat(r),
                    OverallDifficulty = ReadNullableFloat(r),
                    DrainRate = ReadNullableFloat(r),
                    ExtendedLimits = r.ReadBoolean(),
                };

                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        /// <summary>
        /// Writes a nullable float as <c>[byte hasValue][float value if hasValue]</c>. Shared by the
        /// map-request and mod-sync payloads.
        /// </summary>
        internal static void WriteNullableFloat(BinaryWriter w, float? value)
        {
            w.Write(value.HasValue);

            if (value.HasValue)
                w.Write(value.Value);
        }

        /// <summary>
        /// Reads a <c>[byte hasValue][float value if hasValue]</c> pair written by <see cref="WriteNullableFloat"/>.
        /// </summary>
        internal static float? ReadNullableFloat(BinaryReader r)
            => r.ReadBoolean() ? r.ReadSingle() : null;
    }
}