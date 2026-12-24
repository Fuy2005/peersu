// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// One beatmap-set card inside a song-select viewport snapshot (mirrors a <c>PanelBeatmapSet</c> in the
    /// host's carousel). All fields are wire-safe (no Realm/API object references).
    /// </summary>
    public class CoopViewportCard
    {
        /// <summary>Index of the set within the host's filtered carousel list (ordering/identity aid).</summary>
        public int CardIndex { get; set; } = -1;

        /// <summary>Vertical offset (px) of the card within the host's carousel scroll content.</summary>
        public double ContentTop { get; set; }

        /// <summary>Online beatmap set ID, -1 for local-only sets.</summary>
        public int BeatmapSetOnlineId { get; set; } = -1;

        /// <summary>Online difficulty ID, -1 when unknown.</summary>
        public int BeatmapOnlineId { get; set; } = -1;

        /// <summary>MD5 of the displayed difficulty's .osu file (cover/grade/install matching key).</summary>
        public string Md5Hash { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string Mapper { get; set; } = string.Empty;
        public string DifficultyName { get; set; } = string.Empty;

        /// <summary>Star rating of the displayed difficulty (host's active mods are not applied; -1 when unknown).</summary>
        public double StarRating { get; set; } = -1;

        public float CircleSize { get; set; }
        public float ApproachRate { get; set; }
        public float OverallDifficulty { get; set; }
        public float DrainRate { get; set; }

        public double Bpm { get; set; }

        /// <summary>Playable length in seconds (-1 when unknown).</summary>
        public double LengthSeconds { get; set; } = -1;

        /// <summary>Hit-object counts; -1 when unknown (the local database does not store them).</summary>
        public int CountCircles { get; set; } = -1;

        public int CountSliders { get; set; } = -1;

        public int CountSpinners { get; set; } = -1;

        /// <summary>Ranked status; -1 when unknown (the local database does not store it).</summary>
        public int RankedStatus { get; set; } = -1;

        /// <summary>Host's best local rank on this difficulty ("X", "S", "A", ...); empty when no score exists.</summary>
        public string LocalGrade { get; set; } = string.Empty;
    }

    /// <summary>
    /// Compact snapshot of the host's song-select viewport: scroll geometry, filter/sort/group state, active
    /// mods and a slice of the visible beatmap-set cards. Kept small (typically a few KB) so it fits
    /// comfortably under Steam's 512 KB relay message limit even with the maximum card buffer.
    /// </summary>
    public class CoopSongSelectViewport
    {
        /// <summary>Monotonically increasing packet counter; the client discards anything older.</summary>
        public long SequenceId { get; set; }

        /// <summary>Index of the host's current selection within the filtered carousel list, -1 when none.</summary>
        public int SelectedIndex { get; set; } = -1;

        /// <summary>Current vertical scroll offset (px) of the host's carousel.</summary>
        public double ScrollOffset { get; set; }

        /// <summary>Visible viewport height (px) of the host's carousel.</summary>
        public double ViewportHeight { get; set; }

        /// <summary>Total scrollable content height (px).</summary>
        public double ContentHeight { get; set; }

        /// <summary>Total number of sets matching the host's current filter.</summary>
        public int TotalFilteredCount { get; set; }

        public string SearchText { get; set; } = string.Empty;
        public string SortMode { get; set; } = string.Empty;
        public string GroupMode { get; set; } = string.Empty;

        /// <summary>Acronyms of the host's active mods (e.g. "HD", "DT").</summary>
        public string[] Mods { get; set; } = Array.Empty<string>();

        /// <summary>Cards in the visible slice (plus buffer), in ascending content order.</summary>
        public List<CoopViewportCard> Cards { get; set; } = new List<CoopViewportCard>();
    }

    /// <summary>
    /// Wire format for song-select viewport snapshots (<see cref="MSG_SONG_SELECT_VIEWPORT"/>). Encoding uses
    /// <see cref="BinaryWriter"/> length-prefixed strings, matching the other song-select messages.
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>Song-select viewport snapshot (host → client).</summary>
        public const byte MSG_SONG_SELECT_VIEWPORT = 0x0D;

        /// <summary>
        /// Safety cap on cards per snapshot. The host only sends a visible slice plus buffer, so this cap is
        /// never legitimately reached; it only bounds malformed or hostile payloads. Each card is a few
        /// hundred bytes, so the cap keeps the worst-case payload well under 512 KB.
        /// </summary>
        private const int MAX_VIEWPORT_CARDS = 64;

        private const int MAX_VIEWPORT_MOD_COUNT = 16;

        public static byte[] ViewportPayload(CoopSongSelectViewport viewport)
        {
            ArgumentNullException.ThrowIfNull(viewport);

            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_SONG_SELECT_VIEWPORT);
                writer.Write(viewport.SequenceId);
                writer.Write(viewport.SelectedIndex);
                writer.Write(viewport.ScrollOffset);
                writer.Write(viewport.ViewportHeight);
                writer.Write(viewport.ContentHeight);
                writer.Write(viewport.TotalFilteredCount);
                writer.Write(viewport.SearchText ?? string.Empty);
                writer.Write(viewport.SortMode ?? string.Empty);
                writer.Write(viewport.GroupMode ?? string.Empty);

                var mods = viewport.Mods ?? Array.Empty<string>();
                writer.Write(mods.Length);

                foreach (var mod in mods)
                    writer.Write(mod ?? string.Empty);

                var cards = viewport.Cards ?? new List<CoopViewportCard>();
                writer.Write(cards.Count);

                foreach (var card in cards)
                {
                    writer.Write(card.CardIndex);
                    writer.Write(card.ContentTop);
                    writer.Write(card.BeatmapSetOnlineId);
                    writer.Write(card.BeatmapOnlineId);
                    writer.Write(card.Md5Hash ?? string.Empty);
                    writer.Write(card.Title ?? string.Empty);
                    writer.Write(card.Artist ?? string.Empty);
                    writer.Write(card.Mapper ?? string.Empty);
                    writer.Write(card.DifficultyName ?? string.Empty);
                    writer.Write(card.StarRating);
                    writer.Write(card.CircleSize);
                    writer.Write(card.ApproachRate);
                    writer.Write(card.OverallDifficulty);
                    writer.Write(card.DrainRate);
                    writer.Write(card.Bpm);
                    writer.Write(card.LengthSeconds);
                    writer.Write(card.CountCircles);
                    writer.Write(card.CountSliders);
                    writer.Write(card.CountSpinners);
                    writer.Write(card.RankedStatus);
                    writer.Write(card.LocalGrade ?? string.Empty);
                }
            }

            return stream.ToArray();
        }

        /// <summary>Parses a song-select viewport snapshot packet; returns false for anything else or on malformed payloads.</summary>
        public static bool TryParseViewport(byte[] data, out CoopSongSelectViewport viewport)
        {
            viewport = new CoopSongSelectViewport();

            if (data == null || data.Length == 0 || data[0] != MSG_SONG_SELECT_VIEWPORT)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                viewport.SequenceId = reader.ReadInt64();
                viewport.SelectedIndex = reader.ReadInt32();
                viewport.ScrollOffset = reader.ReadDouble();
                viewport.ViewportHeight = reader.ReadDouble();
                viewport.ContentHeight = reader.ReadDouble();
                viewport.TotalFilteredCount = reader.ReadInt32();
                viewport.SearchText = reader.ReadString();
                viewport.SortMode = reader.ReadString();
                viewport.GroupMode = reader.ReadString();

                int modCount = reader.ReadInt32();
                if (modCount < 0 || modCount > MAX_VIEWPORT_MOD_COUNT)
                    return false;

                var mods = new string[modCount];

                for (int i = 0; i < modCount; i++)
                    mods[i] = reader.ReadString();

                viewport.Mods = mods;

                int cardCount = reader.ReadInt32();
                if (cardCount < 0 || cardCount > MAX_VIEWPORT_CARDS)
                    return false;

                var cards = new List<CoopViewportCard>(cardCount);

                for (int i = 0; i < cardCount; i++)
                {
                    cards.Add(new CoopViewportCard
                    {
                        CardIndex = reader.ReadInt32(),
                        ContentTop = reader.ReadDouble(),
                        BeatmapSetOnlineId = reader.ReadInt32(),
                        BeatmapOnlineId = reader.ReadInt32(),
                        Md5Hash = reader.ReadString(),
                        Title = reader.ReadString(),
                        Artist = reader.ReadString(),
                        Mapper = reader.ReadString(),
                        DifficultyName = reader.ReadString(),
                        StarRating = reader.ReadDouble(),
                        CircleSize = reader.ReadSingle(),
                        ApproachRate = reader.ReadSingle(),
                        OverallDifficulty = reader.ReadSingle(),
                        DrainRate = reader.ReadSingle(),
                        Bpm = reader.ReadDouble(),
                        LengthSeconds = reader.ReadDouble(),
                        CountCircles = reader.ReadInt32(),
                        CountSliders = reader.ReadInt32(),
                        CountSpinners = reader.ReadInt32(),
                        RankedStatus = reader.ReadInt32(),
                        LocalGrade = reader.ReadString(),
                    });
                }

                viewport.Cards = cards;
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }
}