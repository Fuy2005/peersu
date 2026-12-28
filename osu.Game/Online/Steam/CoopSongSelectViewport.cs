// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace osu.Game.Online.Steam
{
    public enum CoopViewportItemType : byte
    {
        Difficulty,
        BeatmapSet,
    }

    /// <summary>
    /// One display item inside a song-select viewport snapshot. All fields are wire-safe
    /// (no Realm/API object references).
    /// </summary>
    public class CoopViewportCard
    {
        /// <summary>Index of the set within the host's filtered carousel list (ordering/identity aid).</summary>
        public int CardIndex { get; set; } = -1;

        public CoopViewportItemType ItemType { get; set; }

        /// <summary>Stable identity shared by every difficulty belonging to the same set.</summary>
        public string BeatmapSetIdentity { get; set; } = string.Empty;

        /// <summary>Vertical offset (px) of the card within the host's carousel scroll content.</summary>
        public double ContentTop { get; set; }

        public float DrawHeight { get; set; }

        public bool IsExpanded { get; set; }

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

        /// <summary>Unicode title (fallback to <see cref="Title"/> when empty).</summary>
        public string TitleUnicode { get; set; } = string.Empty;

        /// <summary>Unicode artist (fallback to <see cref="Artist"/> when empty).</summary>
        public string ArtistUnicode { get; set; } = string.Empty;

        /// <summary>Whether the host's local copy of this set has a background image file (relay thumbnail fallback).</summary>
        public bool HasLocalBackground { get; set; }

        /// <summary>Whether the host's local copy of this set has an audio file (relay preview clip fallback).</summary>
        public bool HasLocalAudio { get; set; }

        /// <summary>Max combo; always -1 (API-only, never stored locally).</summary>
        public int MaxCombo { get; set; } = -1;

        /// <summary>Preview start time (ms) from the host's local metadata, -1 when unknown.</summary>
        public int PreviewTime { get; set; } = -1;

        /// <summary>Online ruleset ID, -1 when unknown.</summary>
        public int RulesetId { get; set; } = -1;

        /// <summary>
        /// Host-computed star rating for the card under the host's current <c>SelectedMods</c>
        /// (GOALS.md Run 6 Part 3). -1 when no mods are active or the value is not computed yet —
        /// mirrors fall back to <see cref="StarRating"/> in that case.
        /// </summary>
        public double ModAdjustedStarRating { get; set; } = -1;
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

                    // Part 6 additions (appended after LocalGrade to keep the existing layout stable).
                    writer.Write(card.TitleUnicode ?? string.Empty);
                    writer.Write(card.ArtistUnicode ?? string.Empty);
                    writer.Write(card.HasLocalBackground);
                    writer.Write(card.HasLocalAudio);
                    writer.Write(card.MaxCombo);
                    writer.Write(card.PreviewTime);
                    writer.Write(card.RulesetId);

                    // Run 6 Part 3 addition (appended after RulesetId to keep the existing layout stable).
                    writer.Write(card.ModAdjustedStarRating);
                }

                // Run 8 additions are kept in a trailing extension block so older snapshots remain parseable.
                writer.Write((byte)0xA1);
                writer.Write(cards.Count);

                foreach (var card in cards)
                {
                    writer.Write((byte)card.ItemType);
                    writer.Write(card.BeatmapSetIdentity ?? string.Empty);
                    writer.Write(card.DrawHeight);
                    writer.Write(card.IsExpanded);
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
                    var card = new CoopViewportCard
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
                        // Part 6 additions (see ViewportPayload). Payloads from older builds lack
                        // these fields and fail to parse here — both peers always run the same build.
                        TitleUnicode = reader.ReadString(),
                        ArtistUnicode = reader.ReadString(),
                        HasLocalBackground = reader.ReadBoolean(),
                        HasLocalAudio = reader.ReadBoolean(),
                        MaxCombo = reader.ReadInt32(),
                        PreviewTime = reader.ReadInt32(),
                        RulesetId = reader.ReadInt32(),
                        // Run 6 Part 3 addition (see ViewportPayload).
                        ModAdjustedStarRating = reader.ReadDouble(),
                    };

                    cards.Add(card);
                }

                if (stream.Position < stream.Length)
                {
                    if (reader.ReadByte() != 0xA1)
                        return false;

                    int extensionCount = reader.ReadInt32();

                    if (extensionCount != cards.Count)
                        return false;

                    foreach (var card in cards)
                    {
                        byte itemType = reader.ReadByte();

                        if (!Enum.IsDefined(typeof(CoopViewportItemType), itemType))
                            return false;

                        card.ItemType = (CoopViewportItemType)itemType;
                        card.BeatmapSetIdentity = reader.ReadString();
                        card.DrawHeight = reader.ReadSingle();
                        card.IsExpanded = reader.ReadBoolean();

                        if (float.IsNaN(card.DrawHeight) || float.IsInfinity(card.DrawHeight) || card.DrawHeight < 0)
                            return false;
                    }
                }

                viewport.Cards = cards;
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        /// <summary>
        /// Chunked viewport snapshot envelope (GOALS.md Run 6 Part 2). A serialized viewport payload can
        /// overflow the relay connection's send-buffer budget and fail with Steamworks'
        /// <c>Result.LimitExceeded</c>; such payloads are split into ≤<see cref="VIEWPORT_CHUNK_MAX_BYTES"/>
        /// byte chunks and the receiver reassembles them by the snapshot's monotonic sequence id.
        /// </summary>
        public const byte MSG_VIEWPORT_CHUNK = 0x1A;

        /// <summary>Header size of a chunk envelope: message id (1) + sequence id (8) + chunk index (2) + chunk count (2).</summary>
        private const int VIEWPORT_CHUNK_HEADER_BYTES = 13;

        /// <summary>Maximum data bytes per envelope while keeping the complete packet within the transport limit.</summary>
        public const int VIEWPORT_CHUNK_MAX_BYTES = TRANSPORT_CHUNK_MAX_BYTES - VIEWPORT_CHUNK_HEADER_BYTES;

        /// <summary>Number of chunk envelopes needed to carry the given serialized viewport payload.</summary>
        public static int ViewportChunkCount(byte[] viewportPayload)
        {
            ArgumentNullException.ThrowIfNull(viewportPayload);
            return Math.Max(1, (viewportPayload.Length + VIEWPORT_CHUNK_MAX_BYTES - 1) / VIEWPORT_CHUNK_MAX_BYTES);
        }

        /// <summary>
        /// Builds one chunk envelope for a serialized viewport payload. The chunk slices the payload at
        /// <see cref="VIEWPORT_CHUNK_MAX_BYTES"/> boundaries; the snapshot's sequence id (payload bytes
        /// 1–8, as written by <see cref="ViewportPayload"/>) keys reassembly on the receiving side.
        /// </summary>
        public static byte[] ViewportChunkEnvelope(byte[] viewportPayload, ushort chunkIndex, ushort chunkCount)
        {
            ArgumentNullException.ThrowIfNull(viewportPayload);

            int chunkStart = chunkIndex * VIEWPORT_CHUNK_MAX_BYTES;
            int chunkLength = Math.Min(VIEWPORT_CHUNK_MAX_BYTES, viewportPayload.Length - chunkStart);

            var envelope = new byte[VIEWPORT_CHUNK_HEADER_BYTES + chunkLength];

            envelope[0] = MSG_VIEWPORT_CHUNK;
            Array.Copy(viewportPayload, 1, envelope, 1, 8); // sequence id, little endian

            envelope[9] = (byte)(chunkIndex & 0xFF);
            envelope[10] = (byte)(chunkIndex >> 8);
            envelope[11] = (byte)(chunkCount & 0xFF);
            envelope[12] = (byte)(chunkCount >> 8);

            Array.Copy(viewportPayload, chunkStart, envelope, VIEWPORT_CHUNK_HEADER_BYTES, chunkLength);
            return envelope;
        }

        /// <summary>
        /// Parses a chunk envelope header; returns the expected chunk count, or null when
        /// <paramref name="data"/> is not a well-formed chunk envelope.
        /// </summary>
        public static ushort? TryParseViewportChunkHeader(byte[] data, out long sequenceId, out ushort chunkIndex)
        {
            sequenceId = 0;
            chunkIndex = 0;

            if (data == null || data.Length < VIEWPORT_CHUNK_HEADER_BYTES || data[0] != MSG_VIEWPORT_CHUNK)
                return null;

            sequenceId = BitConverter.ToInt64(data, 1);
            chunkIndex = (ushort)(data[9] | (data[10] << 8));

            ushort chunkCount = (ushort)(data[11] | (data[12] << 8));
            if (chunkCount == 0 || chunkIndex >= chunkCount)
                return null;

            return chunkCount;
        }

        /// <summary>The payload slice carried by a chunk envelope (everything after the 13-byte header).</summary>
        public static byte[] ViewportChunkPayload(byte[] data)
        {
            if (data == null || data.Length <= VIEWPORT_CHUNK_HEADER_BYTES)
                return Array.Empty<byte>();

            var payload = new byte[data.Length - VIEWPORT_CHUNK_HEADER_BYTES];
            Array.Copy(data, VIEWPORT_CHUNK_HEADER_BYTES, payload, 0, payload.Length);
            return payload;
        }
    }
}