// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using osu.Game.Database;

namespace osu.Game.Tests.Database
{
    /// <summary>
    /// Focused coverage for the peersu! star-rating repair scan (<see cref="BackgroundDataStoreProcessor.classifyStoredStarRating"/>
    /// and <see cref="BackgroundDataStoreProcessor.buildPeersuStarRatingCeilingQuery"/>). Regression: live-library forensics found
    /// contaminated stored ratings (738 records stuck at exactly 0.0, impossible values up to 392★) while the vanilla repair query
    /// only selected <c>StarRating &lt; 0</c> — those were never recomputed and the song-select carousel displayed them verbatim.
    /// </summary>
    [TestFixture]
    public class PeersuStarRatingRepairTests
    {
        [Test]
        public void NeverComputedRatingsAreFlaggedMissing()
        {
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(-1, @"osu"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Missing));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(-0.5, @"mania"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Missing));
        }

        [Test]
        public void ExactlyZeroRatingsAreFlaggedZeroed()
        {
            foreach (string ruleset in new[] { @"osu", @"taiko", @"mania", @"fruits" })
                Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(0, ruleset),
                    Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Zeroed), $"ruleset {ruleset}");
        }

        [Test]
        public void PlausibleRatingsStayValid()
        {
            // Values at or below the ceiling must never be flagged — the boundary is strictly "greater than".
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(5.6, @"osu"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(14.9, @"osu"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(15, @"osu"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(19.9, @"mania"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(20, @"mania"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
        }

        [Test]
        public void ImpossibleRatingsAreFlaggedOutOfRange()
        {
            // The first four are values observed in the live library; the rest probe just above each ceiling.
            (double Rating, string Ruleset)[] cases =
            {
                (392.11, @"osu"),
                (97.42, @"taiko"),
                (324.94, @"mania"),
                (149.04, @"fruits"),
                (15.1, @"osu"),
                (15.1, @"taiko"),
                (20.1, @"mania"),
                (15.1, @"fruits"),
            };

            foreach ((double rating, string ruleset) in cases)
                Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(rating, ruleset),
                    Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.OutOfRange), $"{rating}★ on {ruleset}");
        }

        [Test]
        public void UnknownRulesetsCarryNoCeiling()
        {
            // Custom/unknown rulesets only get the missing/zero classes — an unusual-but-computed value is left alone.
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(50, @"some_custom_ruleset"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Valid));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(-1, @"some_custom_ruleset"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Missing));
            Assert.That(BackgroundDataStoreProcessor.classifyStoredStarRating(0, @"some_custom_ruleset"), Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingIssue.Zeroed));
        }

        [Test]
        public void CeilingQueryCoversEveryKnownRuleset()
        {
            var (query, arguments) = BackgroundDataStoreProcessor.buildPeersuStarRatingCeilingQuery();

            Assert.That(arguments.Length, Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingSanityCeilings.Count),
                "one query argument per known ruleset");

            // Whitespace-normalised so the assertion pins values, not formatting.
            string normalizedQuery = query.Replace(" ", "");

            foreach (var pair in BackgroundDataStoreProcessor.PeersuStarRatingSanityCeilings)
            {
                string ceilingLiteral = pair.Value.ToString(CultureInfo.InvariantCulture);
                Assert.That(normalizedQuery, Does.Contain($">{ceilingLiteral}"), $"the ceiling for {pair.Key} must appear in the query");
            }

            // One link-traversal clause per ruleset (LINQ Where cannot traverse links, hence the raw filter engine).
            int clauseCount = query.Split(new[] { "Ruleset.ShortName ==" }, StringSplitOptions.None).Length - 1;
            Assert.That(clauseCount, Is.EqualTo(BackgroundDataStoreProcessor.PeersuStarRatingSanityCeilings.Count));

            // Every placeholder $0..$N-1 must be present so no argument is orphaned.
            for (int i = 0; i < arguments.Length; i++)
                Assert.That(query, Does.Contain($"${i}"), $"placeholder ${i} missing from query");
        }
    }
}