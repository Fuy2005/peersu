// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using osu.Framework.Logging;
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
    /// Each snapshot contains only the host's visible cards. Their carousel items and beatmap-set models
    /// are reused across overlapping snapshots, while positions and the host's scroll pin are updated
    /// in place. Synthetic <see cref="BeatmapInfo"/>s are cached per MD5 so the host's selection model
    /// matches the client's carousel items by reference across snapshots.
    /// </remarks>
    public class CoopClientCarouselSource
    {
        /// <summary>
        /// Raised on the update thread after a snapshot has been applied to <see cref="Drive"/>.
        /// </summary>
        public event Action SnapshotApplied;

        private const int MaxCachedBeatmaps = 500;

        private readonly Dictionary<string, BeatmapInfo> beatmapCache = new Dictionary<string, BeatmapInfo>();
        private Dictionary<string, CachedCarouselItem> activeItems = new Dictionary<string, CachedCarouselItem>();
        private Dictionary<string, BeatmapSetInfo> activeSets = new Dictionary<string, BeatmapSetInfo>();
        private readonly RulesetInfo ruleset;
        private readonly BeatmapDifficultyCache difficultyCache;

        private sealed class CachedCarouselItem
        {
            public readonly string ContentSignature;
            public readonly CarouselItem Item;

            public CachedCarouselItem(string contentSignature, CarouselItem item)
            {
                ContentSignature = contentSignature;
                Item = item;
            }
        }

        /// <summary>
        /// The most recently built drive, or <c>null</c> before the first snapshot arrives.
        /// </summary>
        public CoopCarouselDrive Drive { get; private set; }

        /// <summary>
        /// Content fingerprint of the last applied snapshot (see <see cref="BuildSignature"/>). A snapshot
        /// that only moved the host's scroll position carries the same fingerprint, so the existing drive
        /// is updated in place instead of rebuilt — the carousel re-pins the scroll from
        /// <see cref="CoopCarouselDrive.ScrollPin"/> every frame anyway.
        /// </summary>
        private string lastSignature;
        private int lastSelectedIndex = -1;

        /// <summary>
        /// <param name="ruleset">The client's current ruleset, attached to every synthetic beatmap so
        /// panels can resolve a ruleset icon / variant.</param>
        /// <param name="difficultyCache">The client's difficulty cache — invalidated whenever a cached
        /// synthetic beatmap's star rating is refreshed in place, so panels holding tracked bindables
        /// pick up the new value immediately instead of waiting for the next rebuild.</param>
        /// </summary>
        public CoopClientCarouselSource(RulesetInfo ruleset, BeatmapDifficultyCache difficultyCache)
        {
            this.ruleset = ruleset;
            this.difficultyCache = difficultyCache;
        }

        /// <summary>
        /// Apply a host viewport snapshot and update <see cref="Drive"/>. Must be called on the update thread.
        /// </summary>
        public void ApplySnapshot(CoopSongSelectViewport viewport)
        {
            var signature = BuildSignature(viewport);

            // Scroll or selection tick with unchanged card content: preserve the drive and update only
            // the changing state.
            if (Drive != null && signature == lastSignature)
            {
                Drive.ScrollPin = viewport.ScrollOffset;
                Drive.ContentHeight = viewport.ContentHeight;
                Drive.TotalFilteredCount = viewport.TotalFilteredCount;

                if (lastSelectedIndex != viewport.SelectedIndex)
                {
                    var newSelectionCard = viewport.Cards.FirstOrDefault(card => card.CardIndex == viewport.SelectedIndex);
                    Drive.SelectionModel = newSelectionCard == null
                        ? null
                        : new GroupedBeatmap(null, getOrCreateBeatmap(newSelectionCard));

                    lastSelectedIndex = viewport.SelectedIndex;
                    SnapshotApplied?.Invoke();
                }

                return;
            }

            lastSignature = signature;

            var drive = new CoopCarouselDrive
            {
                ScrollPin = viewport.ScrollOffset,
                ContentHeight = viewport.ContentHeight,
                TotalFilteredCount = viewport.TotalFilteredCount,
            };

            var nextSets = new Dictionary<string, BeatmapSetInfo>();

            foreach (var setCards in viewport.Cards
                         .Where(card => !string.IsNullOrEmpty(card.BeatmapSetIdentity))
                         .GroupBy(card => card.BeatmapSetIdentity))
            {
                var beatmaps = setCards
                               .Select(getOrCreateBeatmap)
                               .Distinct()
                               .ToArray();

                if (beatmaps.Length == 0)
                    continue;

                string identity = setCards.Key;

                if (!activeSets.TryGetValue(identity, out var set))
                {
                    set = new BeatmapSetInfo
                    {
                        ID = Guid.TryParse(identity, out Guid setId) ? setId : Guid.NewGuid(),
                    };
                }

                set.OnlineID = setCards.First().BeatmapSetOnlineId;
                set.Beatmaps.Clear();

                foreach (var beatmap in beatmaps)
                    set.Beatmaps.Add(beatmap);

                foreach (var beatmap in beatmaps)
                    beatmap.BeatmapSet = set;

                nextSets[identity] = set;
            }

            activeSets = nextSets;
            var nextItems = new Dictionary<string, CachedCarouselItem>();

            CoopViewportCard selectedCard = null;

            foreach (var card in viewport.Cards)
            {
                var beatmap = getOrCreateBeatmap(card);

                object model = card.ItemType == CoopViewportItemType.BeatmapSet
                    ? new GroupedBeatmapSet(null, beatmap.BeatmapSet)
                    : new GroupedBeatmap(null, beatmap);

                string identity = getItemIdentity(card);
                string contentSignature = buildCardContentSignature(card);

                if (!activeItems.TryGetValue(identity, out var cachedItem) || cachedItem.ContentSignature != contentSignature)
                {
                    cachedItem = new CachedCarouselItem(contentSignature, new CarouselItem(model));
                }

                var item = cachedItem.Item;
                item.CarouselYPosition = (float)card.ContentTop;
                item.DrawHeight = card.DrawHeight > 0
                    ? card.DrawHeight
                    : card.ItemType == CoopViewportItemType.BeatmapSet ? PanelBeatmapSet.HEIGHT : PanelBeatmapStandalone.HEIGHT;
                item.IsVisible = true;
                item.IsExpanded = card.IsExpanded;
                item.DepthLayer = card.ItemType == CoopViewportItemType.BeatmapSet ? -1 : 0;
                item.NestedItemCount = card.ItemType == CoopViewportItemType.BeatmapSet
                    ? viewport.Cards.Count(child => child.ItemType == CoopViewportItemType.Difficulty && child.BeatmapSetIdentity == card.BeatmapSetIdentity)
                    : 0;

                nextItems[identity] = cachedItem;

                drive.Items.Add(item);

                if (card.CardIndex == viewport.SelectedIndex)
                    selectedCard = card;
            }

            activeItems = nextItems;

            // Keep the slice sorted by position — the base carousel binary-searches the item list
            // to compute its on-screen display range.
            drive.Items.Sort((a, b) => a.CarouselYPosition.CompareTo(b.CarouselYPosition));

            if (selectedCard != null)
                drive.SelectionModel = new GroupedBeatmap(null, getOrCreateBeatmap(selectedCard));

            Drive = drive;
            lastSelectedIndex = viewport.SelectedIndex;

            SnapshotApplied?.Invoke();
        }

        private static string getItemIdentity(CoopViewportCard card)
        {
            if (card.ItemType == CoopViewportItemType.BeatmapSet)
                return $"set:{card.BeatmapSetIdentity}";

            if (!string.IsNullOrEmpty(card.Md5Hash))
                return $"difficulty:{card.RulesetId}:{card.BeatmapSetIdentity}:{card.Md5Hash}";

            return $"difficulty:{card.RulesetId}:{card.BeatmapSetIdentity}:{card.BeatmapSetOnlineId}:{card.BeatmapOnlineId}:{card.DifficultyName}";
        }

        private static string buildCardContentSignature(CoopViewportCard card)
        {
            var invariant = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();

            if (card.ItemType == CoopViewportItemType.BeatmapSet)
            {
                sb.Append(card.BeatmapSetOnlineId).Append(':')
                  .Append(card.Title).Append(':')
                  .Append(card.TitleUnicode).Append(':')
                  .Append(card.Artist).Append(':')
                  .Append(card.ArtistUnicode).Append(':')
                  .Append(card.Mapper).Append(':')
                  .Append(card.RankedStatus).Append(':')
                  .Append(card.HasLocalBackground).Append(':')
                  .Append(card.RulesetId);

                return sb.ToString();
            }

            sb.Append(card.BeatmapSetOnlineId).Append(':')
              .Append(card.BeatmapOnlineId).Append(':')
              .Append(card.Md5Hash).Append(':')
              .Append(card.Title).Append(':')
              .Append(card.TitleUnicode).Append(':')
              .Append(card.Artist).Append(':')
              .Append(card.ArtistUnicode).Append(':')
              .Append(card.Mapper).Append(':')
              .Append(card.DifficultyName).Append(':')
              .Append(card.ItemType).Append(':')
              .Append(card.BeatmapSetIdentity).Append(':')
              .Append(card.StarRating.ToString(invariant)).Append(':')
              .Append(card.ModAdjustedStarRating.ToString(invariant)).Append(':')
              .Append(card.CircleSize.ToString(invariant)).Append(':')
              .Append(card.ApproachRate.ToString(invariant)).Append(':')
              .Append(card.OverallDifficulty.ToString(invariant)).Append(':')
              .Append(card.DrainRate.ToString(invariant)).Append(':')
              .Append(card.Bpm.ToString(invariant)).Append(':')
              .Append(card.LengthSeconds.ToString(invariant)).Append(':')
              .Append(card.CountCircles).Append(':')
              .Append(card.CountSliders).Append(':')
              .Append(card.CountSpinners).Append(':')
              .Append(card.RankedStatus).Append(':')
              .Append(card.LocalGrade).Append(':')
              .Append(card.HasLocalBackground).Append(':')
              .Append(card.HasLocalAudio).Append(':')
              .Append(card.MaxCombo).Append(':')
              .Append(card.PreviewTime).Append(':')
              .Append(card.RulesetId);

            return sb.ToString();
        }

        /// <summary>
        /// Builds a content fingerprint for a snapshot: filter state and every per-card display field,
        /// excluding selection, scroll offset, and sequence id. Those values can update the existing
        /// drive without replacing its carousel items.
        /// </summary>
        private static string BuildSignature(CoopSongSelectViewport viewport)
        {
            var sb = new StringBuilder();
            var invariant = CultureInfo.InvariantCulture;

            sb.Append(viewport.ContentHeight.ToString(invariant)).Append('|')
              .Append(viewport.TotalFilteredCount).Append('|')
              .Append(viewport.SearchText).Append('|')
              .Append(viewport.SortMode).Append('|')
              .Append(viewport.GroupMode).Append('|');

            foreach (var mod in viewport.Mods)
                sb.Append(mod).Append(',');

            sb.Append('|');

            foreach (var card in viewport.Cards)
            {
                sb.Append(card.CardIndex).Append(':')
                  .Append(card.BeatmapSetOnlineId).Append(':')
                  .Append(card.BeatmapOnlineId).Append(':')
                  .Append(card.Md5Hash).Append(':')
                  .Append(card.Title).Append(':')
                  .Append(card.TitleUnicode).Append(':')
                  .Append(card.Artist).Append(':')
                  .Append(card.ArtistUnicode).Append(':')
                  .Append(card.Mapper).Append(':')
                  .Append(card.DifficultyName).Append(':')
                  .Append(card.ContentTop.ToString(invariant)).Append(':')
                  .Append(card.ItemType).Append(':')
                  .Append(card.BeatmapSetIdentity).Append(':')
                  .Append(card.DrawHeight.ToString(invariant)).Append(':')
                  .Append(card.IsExpanded).Append(':')
                  .Append(card.StarRating.ToString(invariant)).Append(':')
                  .Append(card.ModAdjustedStarRating.ToString(invariant)).Append(':')
                  .Append(card.CircleSize.ToString(invariant)).Append(':')
                  .Append(card.ApproachRate.ToString(invariant)).Append(':')
                  .Append(card.OverallDifficulty.ToString(invariant)).Append(':')
                  .Append(card.DrainRate.ToString(invariant)).Append(':')
                  .Append(card.Bpm.ToString(invariant)).Append(':')
                  .Append(card.LengthSeconds.ToString(invariant)).Append(':')
                  .Append(card.CountCircles).Append(':')
                  .Append(card.CountSliders).Append(':')
                  .Append(card.CountSpinners).Append(':')
                  .Append(card.RankedStatus).Append(':')
                  .Append(card.LocalGrade).Append(':')
                  .Append(card.HasLocalBackground).Append(':')
                  .Append(card.HasLocalAudio).Append(':')
                  .Append(card.MaxCombo).Append(':')
                  .Append(card.PreviewTime).Append(':')
                  .Append(card.RulesetId).Append(';');
            }

            return sb.ToString();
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
                // instance so panels pick up the new value on the next rebuild. Run 6 Part 3: prefer
                // the mod-adjusted rating when present so mod toggles update every visible card.
                double effectiveRating = card.ModAdjustedStarRating >= 0 ? card.ModAdjustedStarRating : card.StarRating;

                if (cached.StarRating != effectiveRating)
                {
                    double previousRating = cached.StarRating;
                    cached.StarRating = effectiveRating;

                    // Run 8: panels on screen hold tracked difficulty-cache bindables seeded from the
                    // old value. Without an invalidate they keep showing the stale rating until the
                    // panel is recycled or the ruleset/mods change — which is why mirrored cards could
                    // sit on the base rating even after the host computed the adjusted one. Invalidate
                    // refreshes every tracked bindable for this beatmap (fileless beatmaps resolve
                    // synchronously to the current StarRating, so this is cheap).
                    difficultyCache.Invalidate(cached, cached);

                    // Star-rating audit trail: an in-place rating change means a mod toggle or a late
                    // host computation — exactly the transitions that are hard to verify by eye.
                    Logger.Log($"Peersu! star audit (client): \"{card.Title}\" [{card.DifficultyName}] md5={GetAuditMd5Prefix(card.Md5Hash)} rating {previousRating:0.00} -> {effectiveRating:0.00} (base={card.StarRating:0.00}, adj={card.ModAdjustedStarRating:0.00})", level: LogLevel.Verbose);
                }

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
                // Run 6 Part 3: prefer the host-computed mod-adjusted rating (falls back to the base
                // value) so mirrored cards track the host's mod selection live.
                StarRating = card.ModAdjustedStarRating >= 0 ? card.ModAdjustedStarRating : card.StarRating,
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

            // Attach the beatmap to a detached set; ApplySnapshot later combines matching set identities.
            beatmap.BeatmapSet = new BeatmapSetInfo(new[] { beatmap })
            {
                OnlineID = card.BeatmapSetOnlineId,
            };

            beatmapCache[key] = beatmap;

            // Star-rating audit trail: record the rating every newly streamed card starts with, so a
            // live session can be correlated against what the host actually computed and pushed.
            Logger.Log($"Peersu! star audit (client): \"{card.Title}\" [{card.DifficultyName}] md5={GetAuditMd5Prefix(card.Md5Hash)} initial rating {beatmap.StarRating:0.00} (base={card.StarRating:0.00}, adj={card.ModAdjustedStarRating:0.00})", level: LogLevel.Verbose);

            // Bound the synthetic-beatmap cache (~500 entries): dictionary enumeration follows insertion
            // order, so the first key is the oldest inserted entry. Long browsing sessions therefore never
            // grow the cache without limit.
            while (beatmapCache.Count > MaxCachedBeatmaps)
                beatmapCache.Remove(beatmapCache.Keys.First());

            return beatmap;
        }

        private static string GetAuditMd5Prefix(string md5Hash)
            => string.IsNullOrEmpty(md5Hash) ? "no-md5" : md5Hash.Substring(0, Math.Min(8, md5Hash.Length));
    }
}