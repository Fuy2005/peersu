// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;

#nullable disable

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Describes a beatmap a player wants their peer to join for a Free-mode round (GOALS.md Part 2).
    /// Carries just enough metadata for the recipient to decide (title / artist / stars / length / mods)
    /// plus the identifiers needed to download + launch the map on accept.
    /// </summary>
    public class CoopMapRequestInfo
    {
        public int BeatmapId { get; set; }
        public int SetOrderId { get; set; }
        public long DurationMs { get; set; }
        public float StarRating { get; set; }

        /// <summary>
        /// The requester's currently-selected mods, carried as their acronyms (e.g. "HD", "DT"). Acronyms
        /// are osu!'s stable online mod identifier (see <see cref="osu.Game.Online.API.APIMod"/>) and let the
        /// recipient both display and reconstruct the exact mods on accept.
        /// </summary>
        public List<string> ModTypes { get; set; } = new List<string>();

        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string DifficultyName { get; set; } = string.Empty;

        /// <summary>
        /// The mapper's display name for the requested beatmap (its <c>Metadata.AuthorString</c>), shown on
        /// the recipient's prompt under the title line. Optional on the wire (appended last): legacy
        /// payloads omit it and parse as empty.
        /// </summary>
        public string MapperName { get; set; } = string.Empty;

        /// <summary>
        /// MD5 hash of the exact requested difficulty. Bugfix (free-mode desync): the recipient resolves
        /// this against its local library on Accept — without it the recipient could only match by online
        /// difficulty id, and a locally-created map (no online ids at all) could never be matched or
        /// played at all. Optional on the wire: legacy payloads omit it and parse as empty.
        /// </summary>
        public string BeatmapMD5Hash { get; set; } = string.Empty;

        public int PreviewTimeMs { get; set; }

        /// <summary>
        /// The requester's Difficulty Adjust parameters (GOALS.md Part 4), so the recipient can adopt the
        /// exact same CS / OD / HP / ExtendedLimits on accept. ApproachRate is intentionally not carried —
        /// AR stays client-local (each player keeps their own approach rate).
        /// </summary>
        public bool DaActive { get; set; }
        public float? DaCircleSize { get; set; }
        public float? DaOverallDifficulty { get; set; }
        public float? DaDrainRate { get; set; }
        public bool DaExtendedLimits { get; set; }
    }

    /// <summary>
    /// Peersu! Free-mode map-request exchange messages (GOALS.md Part 2). A player browsing freely can
    /// request that the peer play the map they just selected; the peer sees an overlay with metadata and
    /// can Accept or Deny. Only one request is in flight at a time (enforced by the session).
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Map request: sender -> recipient. Sent reliably when a player selects a beatmap in Free mode.
        /// Wire format: <c>[id][int beatmapId][int setOrderId][long durationMs][float starRating]
        /// [byte modCount][string modAcronym]*[string title][string artist][string difficultyName]
        /// [byte daActive][byte hasCS][float cs if hasCS][byte hasOD][float od if hasOD]
        /// [byte hasHP][float hp if hasHP][byte daExtendedLimits][string beatmapMd5][int previewTimeMs]
        /// [string mapperName]</c>.
        /// The trailing preview/mapper fields are optional on parse (legacy payloads stop earlier).
        /// </summary>
        public const byte MSG_MAP_REQUEST = 0x1D;

        /// <summary>
        /// Map request cancelled by the sender before the peer responded. Wire format: <c>[id]</c>.
        /// </summary>
        public const byte MSG_MAP_REQUEST_CANCEL = 0x1E;

        /// <summary>
        /// Recipient accepted the request. Wire format: <c>[id]</c>.
        /// </summary>
        public const byte MSG_MAP_REQUEST_ACCEPT = 0x1F;

        /// <summary>
        /// Recipient denied the request. Wire format: <c>[id]</c>.
        /// </summary>
        public const byte MSG_MAP_REQUEST_DENY = 0x20;

        /// <summary>
        /// Map request timed out unanswered (sender's 15 s expiry fired). Sender -> recipient: both sides
        /// switch their panel to the compact "Request timed out" display for a short grace window while the
        /// request still counts as active, then close it. Wire format: <c>[id]</c>.
        /// </summary>
        public const byte MSG_MAP_REQUEST_TIMEOUT = 0x24;

        public static byte[] MapRequestPayload(CoopMapRequestInfo info)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            w.Write(MSG_MAP_REQUEST);
            w.Write(info.BeatmapId);
            w.Write(info.SetOrderId);
            w.Write(info.DurationMs);
            w.Write(info.StarRating);

            var mods = info.ModTypes ?? new List<string>();
            w.Write((byte)Math.Min(mods.Count, byte.MaxValue));
            foreach (var mod in mods)
                w.Write(mod);

            w.Write(info.Title ?? string.Empty);
            w.Write(info.Artist ?? string.Empty);
            w.Write(info.DifficultyName ?? string.Empty);

            // GOALS.md Part 4: Difficulty Adjust parameters (CS/OD/HP/ExtendedLimits) appended after the
            // difficulty name; AR is intentionally not carried (client-local).
            w.Write(info.DaActive);
            WriteNullableFloat(w, info.DaCircleSize);
            WriteNullableFloat(w, info.DaOverallDifficulty);
            WriteNullableFloat(w, info.DaDrainRate);
            w.Write(info.DaExtendedLimits);

            // Bugfix (free-mode desync): the exact difficulty md5 is appended last so the recipient can
            // resolve the requested map against its local library (and detect locally-created maps, which
            // carry no online ids). Appended after the DA block so every legacy payload layout keeps
            // parsing — see the matching optional read below.
            w.Write(info.BeatmapMD5Hash ?? string.Empty);
            w.Write(info.PreviewTimeMs);
            w.Write(info.MapperName ?? string.Empty);

            w.Flush();
            return ms.ToArray();
        }

        public static bool TryParseMapRequest(byte[] data, out CoopMapRequestInfo info)
        {
            info = null;

            if (data == null || data.Length == 0 || data[0] != MSG_MAP_REQUEST)
                return false;

            try
            {
                using var ms = new MemoryStream(data, 1, data.Length - 1);
                using var r = new BinaryReader(ms);

                var parsed = new CoopMapRequestInfo
                {
                    BeatmapId = r.ReadInt32(),
                    SetOrderId = r.ReadInt32(),
                    DurationMs = r.ReadInt64(),
                    StarRating = r.ReadSingle(),
                };

                int modCount = r.ReadByte();
                for (int i = 0; i < modCount; i++)
                    parsed.ModTypes.Add(r.ReadString());

                parsed.Title = r.ReadString();
                parsed.Artist = r.ReadString();
                parsed.DifficultyName = r.ReadString();

                // GOALS.md Part 4: Difficulty Adjust parameters appended after the difficulty name. The
                // fields are optional — older payloads (or a truncated tail) simply omit them, in which
                // case the defaults (no DA) apply and the request still parses successfully.
                try
                {
                    parsed.DaActive = r.ReadBoolean();
                    parsed.DaCircleSize = ReadNullableFloat(r);
                    parsed.DaOverallDifficulty = ReadNullableFloat(r);
                    parsed.DaDrainRate = ReadNullableFloat(r);
                    parsed.DaExtendedLimits = r.ReadBoolean();
                }
                catch (EndOfStreamException)
                {
                    // no DA fields present — leave defaults.
                }

                // Bugfix (free-mode desync): the difficulty md5 is optional — payloads from builds that
                // predate it simply stop here; the recipient falls back to online-id matching. Its own
                // try/catch keeps the DA tolerance above intact (a partial DA read leaves the stream at
                // the end, so this read throws and is swallowed the same way).
                try
                {
                    parsed.BeatmapMD5Hash = r.ReadString();
                }
                catch (EndOfStreamException)
                {
                    // legacy payload without the md5 field.
                }

                try
                {
                    parsed.PreviewTimeMs = r.ReadInt32();
                }
                catch (EndOfStreamException)
                {
                    // Legacy payload without the preview offset.
                }

                // Mapper display name is optional (appended last): legacy payloads stop before it and
                // simply parse with an empty mapper.
                try
                {
                    parsed.MapperName = r.ReadString();
                }
                catch (EndOfStreamException)
                {
                    // legacy payload without the mapper field.
                }

                info = parsed;
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] MapRequestCancelPayload()
        {
            return new[] { MSG_MAP_REQUEST_CANCEL };
        }

        public static byte[] MapRequestAcceptPayload()
        {
            return new[] { MSG_MAP_REQUEST_ACCEPT };
        }

        public static byte[] MapRequestDenyPayload()
        {
            return new[] { MSG_MAP_REQUEST_DENY };
        }

        public static bool TryParseMapRequestCancel(byte[] data)
            => data != null && data.Length == 1 && data[0] == MSG_MAP_REQUEST_CANCEL;

        public static bool TryParseMapRequestAccept(byte[] data)
            => data != null && data.Length == 1 && data[0] == MSG_MAP_REQUEST_ACCEPT;

        public static bool TryParseMapRequestDeny(byte[] data)
            => data != null && data.Length == 1 && data[0] == MSG_MAP_REQUEST_DENY;

        public static byte[] MapRequestTimeoutPayload()
        {
            return new[] { MSG_MAP_REQUEST_TIMEOUT };
        }

        public static bool TryParseMapRequestTimeout(byte[] data)
            => data != null && data.Length == 1 && data[0] == MSG_MAP_REQUEST_TIMEOUT;
    }
}