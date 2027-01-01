// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Carousel;
using osu.Game.Screens.Select;

namespace osu.Game.Tests.Screens.Select
{
    /// <summary>
    /// Focused coverage for the mirrored-viewport card selection logic (<see cref="SoloSongSelect.selectPeersuViewportItemIndices"/>).
    /// Regression: after a filter change that produces a flat difficulty list (no set panels), the host used to stream only the
    /// selected map because every non-selected <see cref="GroupedBeatmap"/> row was skipped — the mirror collapsed to one card.
    /// </summary>
    [TestFixture]
    public class CoopViewportSelectionTest
    {
        private const float rowHeight = 96f;

        [Test]
        public void FlatDifficultyListStreamsEveryVisibleRow()
        {
            // Sort/Group = Difficulty (or Group = RankAchieved, Sort+Group = LastPlayed) produce a flat list of
            // difficulty rows with no GroupedBeatmapSet panels at all. Every in-range row is a real visible card.
            var items = new List<CarouselItem>();
            for (int i = 0; i < 10; i++)
                items.Add(createDifficultyRow(setId: i, top: i * rowHeight));

            // Rows occupy y=0..960; a 288 px viewport at scroll 0 plus the streaming margin covers rows 0-4.
            var indices = SoloSongSelect.selectPeersuViewportItemIndices(items, scrollOffset: 0, viewportHeight: 288, selectedIndex: 2);

            Assert.That(indices.Count, Is.GreaterThan(1), "a flat list must stream multiple visible rows, not just the selected map");
            Assert.That(indices.Contains(2), Is.True, "the selected row streams alongside its neighbours");
            Assert.That(indices.All(i => items[i].CarouselYPosition < 288 + PanelBeatmapStandalone.HEIGHT * 2 + rowHeight),
                Is.True, "rows far below the streamed range must not be mirrored");
        }

        [Test]
        public void FlatDifficultyListStreamsEveryVisibleRowEvenWithNoSelection()
        {
            var items = new List<CarouselItem>();
            for (int i = 0; i < 6; i++)
                items.Add(createDifficultyRow(setId: i, top: i * rowHeight));

            // Filters just changed and nothing is selected yet (selectedIndex = -1): the visible rows must still stream.
            var indices = SoloSongSelect.selectPeersuViewportItemIndices(items, scrollOffset: 0, viewportHeight: 288, selectedIndex: -1);

            Assert.That(indices.Count, Is.GreaterThan(1), "a flat list with no selection must still mirror its visible rows");
            Assert.That(indices.Contains(0), Is.True);
        }

        [Test]
        public void GroupedListRestrictsDifficultiesToSelectedSet()
        {
            // Grouped layout: three set panels, each followed by two difficulty rows.
            var items = new List<CarouselItem>();
            double top = 0;

            for (int setId = 0; setId < 3; setId++)
            {
                items.Add(new CarouselItem(new GroupedBeatmapSet(null, createSet(setId))) { CarouselYPosition = top, DrawHeight = rowHeight });
                top += rowHeight;
                items.Add(createDifficultyRow(setId, top));
                top += rowHeight;
                items.Add(createDifficultyRow(setId, top));
                top += rowHeight;
            }

            // Selection is the second difficulty of set 1 (items[5]); only that set's difficulties may stream as rows.
            var indices = SoloSongSelect.selectPeersuViewportItemIndices(items, scrollOffset: 0, viewportHeight: 288, selectedIndex: 5);

            var streamedDifficulties = indices.Where(i => items[i].Model is GroupedBeatmap).ToList();
            Assert.That(streamedDifficulties.Count, Is.GreaterThan(0), "the selected set's difficulties must stream");
            Assert.That(streamedDifficulties.All(i => ((GroupedBeatmap)items[i].Model).Beatmap.BeatmapSet!.ID == getSetId(1)),
                Is.True, "difficulties of other sets must not stream in a grouped list");

            // The selected set's panel is kept as the header context for its visible difficulties.
            Assert.That(indices.Contains(3), Is.True, "the header panel of the represented set must stream alongside its difficulties");
        }

        private static CarouselItem createDifficultyRow(int setId, double top)
        {
            var beatmap = new BeatmapInfo
            {
                MD5Hash = $"md5-{setId}",
                DifficultyName = "Normal",
            };

            beatmap.BeatmapSet = new BeatmapSetInfo(new[] { beatmap })
            {
                ID = getSetId(setId),
            };

            return new CarouselItem(new GroupedBeatmap(null, beatmap))
            {
                CarouselYPosition = top,
                DrawHeight = rowHeight,
            };
        }

        private static BeatmapSetInfo createSet(int setId)
        {
            var beatmap = new BeatmapInfo
            {
                MD5Hash = $"md5-{setId}",
                DifficultyName = "Normal",
            };

            return new BeatmapSetInfo(new[] { beatmap })
            {
                ID = getSetId(setId),
            };
        }

        private static Guid getSetId(int setId) => new Guid($"00000000-0000-0000-0000-{setId:D12}");
    }
}