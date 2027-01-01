// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.Collections.Generic;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Carousel;
using osu.Game.Online.Steam;
using osu.Game.Screens.Select;

namespace osu.Game.Tests.Screens.Select
{
    [TestFixture]
    public class CoopClientCarouselSourceTest
    {
        [Test]
        public void SelectionAndScrollUpdatesPreserveCarouselItems()
        {
            var source = new CoopClientCarouselSource(null, null);
            int snapshotAppliedCount = 0;
            source.SnapshotApplied += () => snapshotAppliedCount++;

            source.ApplySnapshot(createViewport(selectedIndex: 0, scrollOffset: 0));

            var originalDrive = source.Drive;
            var originalItems = originalDrive.Items;
            var originalFirstItem = originalItems[0];

            source.ApplySnapshot(createViewport(selectedIndex: 1, scrollOffset: 120));

            Assert.That(source.Drive, Is.SameAs(originalDrive));
            Assert.That(source.Drive.Items, Is.SameAs(originalItems));
            Assert.That(source.Drive.Items[0], Is.SameAs(originalFirstItem));
            Assert.That(((GroupedBeatmap)source.Drive.SelectionModel).Beatmap.MD5Hash, Is.EqualTo("map-two"));
            Assert.That(snapshotAppliedCount, Is.EqualTo(2), "selection changes must still refresh the carousel selection");

            source.ApplySnapshot(createViewport(selectedIndex: 1, scrollOffset: 240));

            Assert.That(source.Drive.ScrollPin, Is.EqualTo(240));
            Assert.That(snapshotAppliedCount, Is.EqualTo(2), "scroll-only updates must not refresh or rebuild carousel items");
        }

        [Test]
        public void OverlappingViewportSnapshotsReuseItemsAndMoveThemInPlace()
        {
            var source = new CoopClientCarouselSource(null, null);
            source.ApplySnapshot(createViewport(selectedIndex: 1, scrollOffset: 0));

            var existingMapTwo = source.Drive.Items[1];

            source.ApplySnapshot(new CoopSongSelectViewport
            {
                SelectedIndex = 1,
                ScrollOffset = 100,
                ContentHeight = 1000,
                TotalFilteredCount = 3,
                Cards = new List<CoopViewportCard>
                {
                    createCard(1, "map-two", 150),
                    createCard(2, "map-three", 250),
                },
            });

            Assert.That(source.Drive.Items[0], Is.SameAs(existingMapTwo), "unchanged visible cards must keep their CarouselItem identity");
            Assert.That(source.Drive.Items[0].CarouselYPosition, Is.EqualTo(150), "reused items must adopt the host's updated position");
            Assert.That(((GroupedBeatmap)source.Drive.Items[0].Model).Beatmap.MD5Hash, Is.EqualTo("map-two"));
        }

        [Test]
        public void StarRatingsRefreshEveryReusedDifficulty()
        {
            var source = new CoopClientCarouselSource(null, new BeatmapDifficultyCache());
            var initial = createViewport(selectedIndex: 0, scrollOffset: 0);
            initial.Cards[0].StarRating = 1.5;
            initial.Cards[1].StarRating = 2.5;
            source.ApplySnapshot(initial);

            var firstBeatmap = ((GroupedBeatmap)source.Drive.Items[0].Model).Beatmap;
            var secondBeatmap = ((GroupedBeatmap)source.Drive.Items[1].Model).Beatmap;

            var updated = createViewport(selectedIndex: 0, scrollOffset: 0);
            updated.Cards[0].StarRating = 3.5;
            updated.Cards[1].StarRating = 4.5;
            source.ApplySnapshot(updated);

            Assert.That(((GroupedBeatmap)source.Drive.Items[0].Model).Beatmap, Is.SameAs(firstBeatmap));
            Assert.That(((GroupedBeatmap)source.Drive.Items[1].Model).Beatmap, Is.SameAs(secondBeatmap));
            Assert.That(firstBeatmap.StarRating, Is.EqualTo(3.5));
            Assert.That(secondBeatmap.StarRating, Is.EqualTo(4.5));
        }

        [Test]
        public void HostLiveStarRatingsOverrideStoredRatingsOnMirroredCards()
        {
            var source = new CoopClientCarouselSource(null, new BeatmapDifficultyCache());
            var initial = createViewport(selectedIndex: 0, scrollOffset: 0);
            initial.Cards[0].StarRating = 2.25;
            initial.Cards[1].StarRating = 3;
            source.ApplySnapshot(initial);

            var firstBeatmap = ((GroupedBeatmap)source.Drive.Items[0].Model).Beatmap;
            var secondBeatmap = ((GroupedBeatmap)source.Drive.Items[1].Model).Beatmap;
            Assert.That(firstBeatmap.StarRating, Is.EqualTo(2.25), "cards without a host live rating show the stored rating");

            var withMods = createViewport(selectedIndex: 0, scrollOffset: 0);
            withMods.Cards[0].StarRating = 2.25;
            withMods.Cards[0].ModAdjustedStarRating = 2.89;
            withMods.Cards[1].StarRating = 3;
            withMods.Cards[1].ModAdjustedStarRating = 4.1;
            source.ApplySnapshot(withMods);

            Assert.That(firstBeatmap.StarRating, Is.EqualTo(2.89), "a mods change on the host must update reused mirrored cards");
            Assert.That(secondBeatmap.StarRating, Is.EqualTo(4.1));

            var newCard = createCard(2, "map-three", 200);
            newCard.ModAdjustedStarRating = 5.5;
            Assert.That(CoopClientCarouselSource.GetDisplayedStarRating(newCard), Is.EqualTo(5.5));
        }

        [Test]
        public void PreviewRequestTimeoutAppliesOnlyToTheActiveRequest()
        {
            const string md5Hash = "preview-map";
            const long timeoutMs = 10000;
            const long requestStart = 1000;
            var inFlight = new Dictionary<string, long> { [md5Hash] = requestStart };

            Assert.That(PeersuAssetRelay.IsPreviewClipRequestTimedOut(inFlight, md5Hash, requestStart, requestStart + timeoutMs - 1, timeoutMs), Is.False);
            Assert.That(PeersuAssetRelay.IsPreviewClipRequestTimedOut(inFlight, md5Hash, requestStart, requestStart + timeoutMs, timeoutMs), Is.True);

            inFlight[md5Hash] = requestStart + 5000;
            Assert.That(PeersuAssetRelay.IsPreviewClipRequestTimedOut(inFlight, md5Hash, requestStart, requestStart + timeoutMs, timeoutMs), Is.False,
                "an old timeout must not cancel a newer request for the same map");
        }

        [Test]
        public void PreviewClipDebouncerOnlyAllowsTheLatestPendingMap()
        {
            var debouncer = new PreviewClipRequestDebouncer();
            int firstGeneration = debouncer.Schedule("map-one");
            int repeatedGeneration = debouncer.Schedule("map-one");
            int latestGeneration = debouncer.Schedule("map-two");

            Assert.That(repeatedGeneration, Is.EqualTo(firstGeneration), "repeated snapshots for one selection must share a pending request");
            Assert.That(debouncer.TryConsume(firstGeneration, "map-one"), Is.False, "a changed selection must invalidate its earlier pending preview");
            Assert.That(debouncer.TryConsume(latestGeneration, "map-two"), Is.True);
            Assert.That(debouncer.TryConsume(latestGeneration, "map-two"), Is.False, "a pending request can only be consumed once");
        }

        private static CoopSongSelectViewport createViewport(int selectedIndex, double scrollOffset)
            => new CoopSongSelectViewport
            {
                SelectedIndex = selectedIndex,
                ScrollOffset = scrollOffset,
                ContentHeight = 1000,
                TotalFilteredCount = 2,
                Cards = new List<CoopViewportCard>
                {
                    createCard(0, "map-one", 0),
                    createCard(1, "map-two", 100),
                },
            };

        private static CoopViewportCard createCard(int cardIndex, string md5Hash, double contentTop)
            => new CoopViewportCard
            {
                CardIndex = cardIndex,
                ItemType = CoopViewportItemType.Difficulty,
                BeatmapSetIdentity = "set-one",
                ContentTop = contentTop,
                DrawHeight = 100,
                BeatmapSetOnlineId = 1,
                BeatmapOnlineId = cardIndex + 1,
                Md5Hash = md5Hash,
                Title = "title",
                Artist = "artist",
                Mapper = "mapper",
                DifficultyName = "difficulty",
                StarRating = 1,
            };
    }
}
