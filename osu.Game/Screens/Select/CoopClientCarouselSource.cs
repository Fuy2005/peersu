// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Carousel;
using osu.Game.Models;
using osu.Game.Online.Steam;
using osu.Game.Rulesets;

namespace osu.Game.Screens.Select
{
    /// <summary>
    /// Builds a <see cref="CoopCarouselDrive"/> from the host's streamed song-select viewport
    /// snapshots (<see cref="CoopSongSelectViewport"/>), so a Peersu! co-op client carousel can render
    /// exactly what the host is browsing without downloading any beatmaps.
    /// </summary>
    /// <remarks>
    /// Each snapshot is rebuilt wholesale into a fresh drive containing one carousel item per streamed
    /// card, positioned at the host's absolute Y coordinate, plus the host's scroll pin and selection.
    /// Synthetic <see cref="BeatmapInfo"/>s are cached per MD5 so the host's selection model matches the
    /// client's carousel items by reference across snapshots.
    /// </remarks>
    public class CoopClientCarouselSource
    {
        /// <summary>
        /// Raised on the update thread after a snapshot has been applied and <see cref="Drive"/> rebuilt.
        /// </summary>
        public event Action SnapshotApplied;

        private const int MaxCachedBeatmaps = 500;

        private readonly Dictionary<string, BeatmapInfo> beatmapCache = new Dictionary<string, BeatmapInfo>();
        private readonly RulesetInfo ruleset;

        /// <summary>
        /// The most recently built drive, or <c>null</c> before the first snapshot arrives.
        /// </summary>
        public CoopCarouselDrive Drive { get; private set; }

        /// <summary>
        /// <param name="ruleset">The client's current ruleset, attached to every synthetic beatmap so
        /// panels can resolve a ruleset icon / variant.</param>
        /// </summary>
        public CoopClientCarouselSource(RulesetInfo ruleset)
        {
            this.ruleset = ruleset;
        }

        /// <summary>
        /// Apply a host viewport snapshot and rebuild <see cref="Drive"/>. Must be called on the update thread.
        /// </summary>
        public void ApplySnapshot(CoopSongSelectViewport viewport)
        {
            var drive = new CoopCarouselDrive
            {
                ScrollPin = viewport.ScrollOffset,
                ContentHeight = viewport.ContentHeight,
                TotalFilteredCount = viewport.TotalFilteredCount,
            };

            CoopViewportCard selectedCard = null;

            foreach (var card in viewport.Cards)
            {
                var beatmap = getOrCreateBeatmap(card);

                var item = new CarouselItem(new GroupedBeatmap(null, beatmap))
                {
                    CarouselYPosition = (float)card.ContentTop,
                    DrawHeight = PanelBeatmapStandalone.HEIGHT,
                    IsVisible = true,
                };

                drive.Items.Add(item);

                if (card.CardIndex == viewport.SelectedIndex)
                    selectedCard = card;
            }

            // Keep the slice sorted by position — the base carousel binary-searches the item list
            // to compute its on-screen display range.
            drive.Items.Sort((a, b) => a.CarouselYPosition.CompareTo(b.CarouselYPosition));

            if (selectedCard != null)
                drive.SelectionModel = new GroupedBeatmap(null, getOrCreateBeatmap(selectedCard));

            Drive = drive;

            SnapshotApplied?.Invoke();
        }

        /// <summary>
        /// Create (or reuse) a synthetic beatmap for a streamed card. Cached by MD5 so repeated snapshots
        /// return the same instance — required for the host's selection model to match client items by reference.
        /// </summary>
        private BeatmapInfo getOrCreateBeatmap(CoopViewportCard card)
        {
            var key = string.IsNullOrEmpty(card.Md5Hash)
                ? $"set-{card.BeatmapSetOnlineId}-beat-{card.BeatmapOnlineId}"
                : card.Md5Hash;

            if (beatmapCache.TryGetValue(key, out var cached))
            {
                // The host may compute star ratings for cards whose Realm value is not yet populated
                // (fresh imports carry -1) and re-push the viewport once done — refresh the cached
                // instance so panels pick up the new value on the next rebuild.
                if (cached.StarRating != card.StarRating)
                    cached.StarRating = card.StarRating;

                return cached;
            }

            var metadata = new BeatmapMetadata
            {
                Title = card.Title ?? string.Empty,
                TitleUnicode = string.IsNullOrEmpty(card.TitleUnicode) ? card.Title ?? string.Empty : card.TitleUnicode,
                Artist = card.Artist ?? string.Empty,
                ArtistUnicode = string.IsNullOrEmpty(card.ArtistUnicode) ? card.Artist ?? string.Empty : card.ArtistUnicode,
                PreviewTime = card.PreviewTime,
                Author = new RealmUser { Username = card.Mapper ?? string.Empty },
            };

            var beatmap = new BeatmapInfo
            {
                OnlineID = card.BeatmapOnlineId,
                DifficultyName = card.DifficultyName ?? string.Empty,
                StarRating = card.StarRating,
                BPM = card.Bpm,
                // BeatmapInfo.Length is stored in milliseconds; the wire format carries seconds.
                Length = card.LengthSeconds * 1000.0,
                MD5Hash = card.Md5Hash ?? string.Empty,
                Hash = card.Md5Hash ?? string.Empty,
                Ruleset = ruleset,
                Metadata = metadata,
                Difficulty = new BeatmapDifficulty
                {
                    CircleSize = card.CircleSize,
                    ApproachRate = card.ApproachRate,
                    OverallDifficulty = card.OverallDifficulty,
                    DrainRate = card.DrainRate,
                },
            };

            if (card.RankedStatus >= 0)
                beatmap.StatusInt = card.RankedStatus;

            // Attach the beatmap to a detached set so PanelBeatmapStandalone can read title / artist
            // via `beatmapSet.Metadata` (which resolves through the set's first beatmap).
            beatmap.BeatmapSet = new BeatmapSetInfo(new[] { beatmap })
            {
                OnlineID = card.BeatmapSetOnlineId,
            };

            beatmapCache[key] = beatmap;

            // Bound the synthetic-beatmap cache (~500 entries): dictionary enumeration follows insertion
            // order, so the first key is the oldest inserted entry. Long browsing sessions therefore never
            // grow the cache without limit.
            while (beatmapCache.Count > MaxCachedBeatmaps)
                beatmapCache.Remove(beatmapCache.Keys.First());

            return beatmap;
        }
    }
}