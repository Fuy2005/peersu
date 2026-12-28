// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Online.Steam;
using osu.Game.Rulesets.Judgements;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Scoring;

namespace osu.Game.Tests.Online.Steam
{
    [TestFixture]
    public class CoopHitObjectOrderTest
    {
        [Test]
        public void TestNestedObjectsUseJudgementProcessorOrder()
        {
            var root = new TestHitObject();
            var nested = new TestHitObject();
            var deeplyNested = new TestHitObject();
            var nextRoot = new TestHitObject();
            deeplyNested.StartTime = 700;
            deeplyNested.JudgementOffset = 50;

            root.AddChild(nested);
            nested.AddChild(deeplyNested);

            Assert.That(CoopHitObjectOrder.Enumerate(new[] { root, nextRoot }),
                        Is.EqualTo(new HitObject[] { deeplyNested, nested, root, nextRoot }));
            Assert.That(CoopHitObjectOrder.LastJudgementTime(CoopHitObjectOrder.Enumerate(new[] { root, nextRoot }), 100),
                        Is.EqualTo(750));
        }

        [Test]
        public void TestMissingJudgementsUsePendingAuthoritativeResultsAndFallbacks()
        {
            var applied = new TestHitObject();
            var deferred = new TestHitObject();
            var pending = new TestHitObject();
            var unresolved = new TestHitObject();

            var localResult = new JudgementResult(applied, applied.Judgement) { Type = HitResult.Great };
            var deferredMiss = new JudgementResult(deferred, deferred.Judgement) { Type = HitResult.Miss };
            var localResults = new Dictionary<int, JudgementResult> { [0] = localResult };
            var pendingCorrections = new Dictionary<int, HitResult>
            {
                [1] = HitResult.Ok,
                [2] = HitResult.Meh,
            };
            var deferredMisses = new Dictionary<int, JudgementResult> { [1] = deferredMiss };

            var missing = CoopHitObjectOrder.CreateMissingJudgements(
                new HitObject[] { applied, deferred, pending, unresolved },
                localResults,
                pendingCorrections,
                deferredMisses).ToArray();

            Assert.That(missing.Select(entry => entry.Index), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(missing.Select(entry => entry.Result.Type), Is.EqualTo(new[] { HitResult.Ok, HitResult.Meh, HitResult.Miss }));
            Assert.That(missing[0].Result, Is.SameAs(deferredMiss));
            Assert.That(pendingCorrections, Is.Empty);
            Assert.That(deferredMisses, Is.Empty);
        }

        private class TestHitObject : HitObject
        {
            public double JudgementOffset { get; set; }

            public override double MaximumJudgementOffset => JudgementOffset;

            public void AddChild(HitObject child) => AddNested(child);
        }
    }
}
