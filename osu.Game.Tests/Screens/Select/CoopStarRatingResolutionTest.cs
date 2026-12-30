// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using NUnit.Framework;
using osu.Game.Screens.Select;

namespace osu.Game.Tests.Screens.Select
{
    /// <summary>
    /// Focused coverage for the streamed base star-rating decision (<see cref="SoloSongSelect.selectPeersuBaseStarRatingValue"/>),
    /// shared by the mirrored carousel cards and the peer's header/mod-menu rating.
    /// Regression: the host used to short-circuit on any stored Realm value >= 0, so stale or contaminated
    /// records (e.g. a whole library cluster sitting at 3.79★) were streamed verbatim while vanilla — which
    /// seeds with the stored value but converges to a live difficulty-cache computation — showed the truth.
    /// </summary>
    [TestFixture]
    public class CoopStarRatingResolutionTest
    {
        [Test]
        public void ComputedRatingWinsOverStaleStoredValue()
        {
            // The exact live-session failure: stored 3.79 (stale) vs freshly computed 5.25 — the card and
            // the wire must carry the computed value, never the stale one.
            var computed = new Dictionary<string, double> { ["abc123"] = 5.25 };

            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(3.79, "abc123", computed), Is.EqualTo(5.25));
        }

        [Test]
        public void StoredValueSeedsWhileComputationInFlight()
        {
            // Vanilla's approximate-start bindable: before the computation lands, a populated stored value
            // seeds the display instead of showing "-"/0.
            var computed = new Dictionary<string, double>();

            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(4.2, "abc123", computed), Is.EqualTo(4.2));
        }

        [Test]
        public void FreshImportWithoutComputationShowsPlaceholder()
        {
            // Realm carries -1 for fresh imports and nothing has been computed yet — the wire value is 0,
            // which the peer renders as "0*" rather than blank.
            var computed = new Dictionary<string, double>();

            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(-1, "abc123", computed), Is.EqualTo(0));
        }

        [Test]
        public void ComputedRatingWinsOverUnpopulatedStoredValue()
        {
            var computed = new Dictionary<string, double> { ["abc123"] = 6.5 };

            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(-1, "abc123", computed), Is.EqualTo(6.5));
        }

        [Test]
        public void MissingMd5NeverReadsComputedCache()
        {
            // A card without an md5 can never match a computation key — it must fall back to its stored
            // value (or 0) instead of accidentally reading another map's computed rating.
            var computed = new Dictionary<string, double> { [""] = 9.9 };

            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(3.5, string.Empty, computed), Is.EqualTo(3.5));
            Assert.That(SoloSongSelect.selectPeersuBaseStarRatingValue(-1, string.Empty, computed), Is.EqualTo(0));
        }
    }
}