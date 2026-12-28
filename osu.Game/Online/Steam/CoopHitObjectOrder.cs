// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using osu.Game.Rulesets.Judgements;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Scoring;

namespace osu.Game.Online.Steam
{
    internal static class CoopHitObjectOrder
    {
        public static List<HitObject> Enumerate(IEnumerable<HitObject> hitObjects)
        {
            var ordered = new List<HitObject>();
            addInJudgementOrder(hitObjects, ordered);
            return ordered;
        }

        public static double LastJudgementTime(IEnumerable<HitObject> judgementOrder, double currentTime)
        {
            foreach (HitObject hitObject in judgementOrder)
                currentTime = Math.Max(currentTime, hitObject.GetEndTime() + hitObject.MaximumJudgementOffset);

            return currentTime;
        }

        public static IEnumerable<(int Index, JudgementResult Result)> CreateMissingJudgements(
            IReadOnlyList<HitObject> judgementOrder,
            IReadOnlyDictionary<int, JudgementResult> localResults,
            IDictionary<int, HitResult> pendingCorrections,
            IDictionary<int, JudgementResult> deferredMisses)
        {
            for (int i = 0; i < judgementOrder.Count; i++)
            {
                if (localResults.ContainsKey(i))
                    continue;

                HitObject hitObject = judgementOrder[i];
                JudgementResult result;

                if (!deferredMisses.TryGetValue(i, out result))
                    result = new JudgementResult(hitObject, hitObject.Judgement);
                else
                    deferredMisses.Remove(i);

                if (pendingCorrections.TryGetValue(i, out HitResult authoritativeResult))
                {
                    result.Type = authoritativeResult;
                    pendingCorrections.Remove(i);
                }
                else if (result.Type == HitResult.None)
                    result.Type = result.Judgement.MinResult;

                yield return (i, result);
            }
        }

        private static void addInJudgementOrder(IEnumerable<HitObject> hitObjects, List<HitObject> ordered)
        {
            foreach (HitObject hitObject in hitObjects)
            {
                addInJudgementOrder(hitObject.NestedHitObjects, ordered);
                ordered.Add(hitObject);
            }
        }
    }
}
