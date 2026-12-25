// Copyright (c) ppy Pty Ltd <contact. See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Snapshot of the host's Song Select selection, streamed to the client so both players see the
    /// exact same map/difficulty/mods. All fields are wire-safe (no Realm/API object references).
    /// </summary>
    public class CoopSongSelectState
    {
        /// <summary>Online beatmap set ID (&gt; 0 for online maps, -1 for local-only maps).</summary>
        public int BeatmapSetOnlineID { get; set; } = -1;

        /// <summary>Online beatmap (difficulty) ID, -1 when unknown.</summary>
        public int BeatmapOnlineID { get; set; } = -1;

        /// <summary>Hash of the local beatmap set archive (used to match locally installed copies).</summary>
        public string BeatmapSetHash { get; set; } = string.Empty;

        /// <summary>MD5 of the selected difficulty's .osu file (matches the client's installed copy).</summary>
        public string BeatmapMD5Hash { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string Creator { get; set; } = string.Empty;
        public string DifficultyName { get; set; } = string.Empty;

        public double StarRating { get; set; }

        public float CircleSize { get; set; }
        public float ApproachRate { get; set; }
        public float OverallDifficulty { get; set; }
        public float DrainRate { get; set; }

        public double BPM { get; set; }
        public double Length { get; set; }

        /// <summary>Acronyms of the host's active mods (e.g. "HD", "DT").</summary>
        public string[] Mods { get; set; } = Array.Empty<string>();

        /// <summary>Unicode title of the selected difficulty's metadata (fallback to <see cref="Title"/> when empty).</summary>
        public string TitleUnicode { get; set; } = string.Empty;

        /// <summary>Unicode artist of the selected difficulty's metadata (fallback to <see cref="Artist"/> when empty).</summary>
        public string ArtistUnicode { get; set; } = string.Empty;

        /// <summary>
        /// Whether the host's local copy of the selected beatmap has a background image file.
        /// When true and the client cannot reach the online cover, the client can request the
        /// background over the asset relay (MSG_BEATMAP_THUMB_REQ).
        /// </summary>
        public bool HasLocalBackground { get; set; }

        /// <summary>
        /// Whether the host's local copy of the selected beatmap has an audio file.
        /// When true the client can request a preview clip over the asset relay (MSG_BEATMAP_AUDIO_REQ).
        /// </summary>
        public bool HasLocalAudio { get; set; }

        /// <summary>
        /// Max combo of the selected difficulty. API-only (never stored in the local database),
        /// so this is always -1; kept on the wire for forward compatibility.
        /// </summary>
        public int MaxCombo { get; set; } = -1;

        /// <summary>
        /// Preview start time (ms) of the selected difficulty from the host's local metadata,
        /// -1 when unknown. The client uses it to request the correctly-sliced preview clip.
        /// </summary>
        public int PreviewTime { get; set; } = -1;

        /// <summary>Online ruleset ID of the selected difficulty, -1 when unknown.</summary>
        public int RulesetId { get; set; } = -1;

        /// <summary>
        /// Online ranked status of the selected difficulty (as a <see cref="Beatmaps.BeatmapOnlineStatus"/>
        /// value), -1 when unknown. API-only metadata (never stored locally) — synced so the client's
        /// mirror can show the rank badge without an online lookup.
        /// </summary>
        public int RankedStatus { get; set; } = -1;

        /// <summary>
        /// Object counts of the selected difficulty (circles / sliders / spinners), -1 when unknown.
        /// API-only metadata (never stored locally) — synced so the client's mirror can display the
        /// counts without re-parsing the beatmap.
        /// </summary>
        public int CircleCount { get; set; } = -1;

        public int SliderCount { get; set; } = -1;

        public int SpinnerCount { get; set; } = -1;
    }

    /// <summary>One entry of the locally installed library manifest (sent on connect so the host can badge maps).</summary>
    public class CoopInstalledMap
    {
        /// <summary>Online beatmap set ID, or -1 for local-only maps.</summary>
        public int OnlineID { get; set; } = -1;

        /// <summary>Hash of the local beatmap set archive.</summary>
        public string Hash { get; set; } = string.Empty;
    }

    /// <summary>
    /// Binary encoding/decoding for the song-select state and installed-library manifest messages.
    /// Encoding uses <see cref="BinaryWriter"/> (length-prefixed UTF-8 strings) for forward compatibility.
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>Song select selection state (host → client).</summary>
        public const byte MSG_SONG_SELECT_STATE = 0x02;

        /// <summary>Installed library manifest (both directions, sent on connect).</summary>
        public const byte MSG_INSTALLED_MANIFEST = 0x03;

        /// <summary>
        /// Safety cap on manifest entry counts to reject malformed or hostile payloads. Sized to the largest
        /// manifest that still fits under Steam's 512 KB relay message limit: 1 (id) + 4 (count) + N x 4
        /// (OnlineID) must stay &lt;= 524,288, so N &lt;= 131,070. The previous 4,096 cap rejected legitimate
        /// large libraries (e.g. a 71,500-set collection) even once the manifest itself fit on the wire.
        /// </summary>
        private const int MAX_MANIFEST_ENTRIES = 131_070;
        private const int MAX_MOD_COUNT = 16;

        public static byte[] SongSelectStatePayload(CoopSongSelectState state)
        {
            ArgumentNullException.ThrowIfNull(state);

            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_SONG_SELECT_STATE);
                writer.Write(state.BeatmapSetOnlineID);
                writer.Write(state.BeatmapOnlineID);
                writer.Write(state.BeatmapSetHash ?? string.Empty);
                writer.Write(state.BeatmapMD5Hash ?? string.Empty);
                writer.Write(state.Title ?? string.Empty);
                writer.Write(state.Artist ?? string.Empty);
                writer.Write(state.Creator ?? string.Empty);
                writer.Write(state.DifficultyName ?? string.Empty);
                writer.Write(state.StarRating);
                writer.Write(state.CircleSize);
                writer.Write(state.ApproachRate);
                writer.Write(state.OverallDifficulty);
                writer.Write(state.DrainRate);
                writer.Write(state.BPM);
                writer.Write(state.Length);
                writer.Write(state.RankedStatus);
                writer.Write(state.CircleCount);
                writer.Write(state.SliderCount);
                writer.Write(state.SpinnerCount);

                var mods = state.Mods ?? Array.Empty<string>();
                writer.Write(mods.Length);

                foreach (var mod in mods)
                    writer.Write(mod ?? string.Empty);

                // Part 6 additions (appended after mods to keep the existing layout stable).
                writer.Write(state.TitleUnicode ?? string.Empty);
                writer.Write(state.ArtistUnicode ?? string.Empty);
                writer.Write(state.HasLocalBackground);
                writer.Write(state.HasLocalAudio);
                writer.Write(state.MaxCombo);
                writer.Write(state.PreviewTime);
                writer.Write(state.RulesetId);
            }

            return stream.ToArray();
        }

        /// <summary>Parses a song-select state packet; returns false for anything else or on malformed payloads.</summary>
        public static bool TryParseSongSelectState(byte[] data, out CoopSongSelectState state)
        {
            state = new CoopSongSelectState();

            if (data == null || data.Length == 0 || data[0] != MSG_SONG_SELECT_STATE)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                state.BeatmapSetOnlineID = reader.ReadInt32();
                state.BeatmapOnlineID = reader.ReadInt32();
                state.BeatmapSetHash = reader.ReadString();
                state.BeatmapMD5Hash = reader.ReadString();
                state.Title = reader.ReadString();
                state.Artist = reader.ReadString();
                state.Creator = reader.ReadString();
                state.DifficultyName = reader.ReadString();
                state.StarRating = reader.ReadDouble();
                state.CircleSize = reader.ReadSingle();
                state.ApproachRate = reader.ReadSingle();
                state.OverallDifficulty = reader.ReadSingle();
                state.DrainRate = reader.ReadSingle();
                state.BPM = reader.ReadDouble();
                state.Length = reader.ReadDouble();
                state.RankedStatus = reader.ReadInt32();
                state.CircleCount = reader.ReadInt32();
                state.SliderCount = reader.ReadInt32();
                state.SpinnerCount = reader.ReadInt32();

                int modCount = reader.ReadInt32();
                if (modCount < 0 || modCount > MAX_MOD_COUNT)
                    return false;

                var mods = new string[modCount];

                for (int i = 0; i < modCount; i++)
                    mods[i] = reader.ReadString();

                state.Mods = mods;

                // Part 6 additions (see SongSelectStatePayload). Payloads from older builds lack
                // these fields and fail here — both peers always run the same build.
                state.TitleUnicode = reader.ReadString();
                state.ArtistUnicode = reader.ReadString();
                state.HasLocalBackground = reader.ReadBoolean();
                state.HasLocalAudio = reader.ReadBoolean();
                state.MaxCombo = reader.ReadInt32();
                state.PreviewTime = reader.ReadInt32();
                state.RulesetId = reader.ReadInt32();

                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] InstalledManifestPayload(IEnumerable<CoopInstalledMap> maps)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_INSTALLED_MANIFEST);

                var list = maps as IList<CoopInstalledMap> ?? new List<CoopInstalledMap>(maps ?? Enumerable.Empty<CoopInstalledMap>());
                writer.Write(list.Count);

                // Only the online set ID goes on the wire. The receiver matches installed copies by
                // OnlineID alone (CoopSongSelectSync.ProcessIncomingMessage), and dropping the per-map
                // Hash string shrinks a large-library manifest (e.g. 71,500 sets) from ~2.6 MB (over
                // Steam's 512 KB relay limit, so the send was rejected) to ~280 KB.
                foreach (var map in list)
                    writer.Write(map.OnlineID);
            }

            return stream.ToArray();
        }

        /// <summary>Parses an installed-library manifest packet; returns false for anything else or on malformed payloads.</summary>
        public static bool TryParseInstalledManifest(byte[] data, out List<CoopInstalledMap> maps)
        {
            maps = new List<CoopInstalledMap>();

            if (data == null || data.Length == 0 || data[0] != MSG_INSTALLED_MANIFEST)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                int count = reader.ReadInt32();
                if (count < 0 || count > MAX_MANIFEST_ENTRIES)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    // Manifest entries carry OnlineID only (see InstalledManifestPayload); Hash stays empty.
                    maps.Add(new CoopInstalledMap
                    {
                        OnlineID = reader.ReadInt32(),
                    });
                }

                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }
}