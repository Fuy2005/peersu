// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens.Play.Leaderboards;

namespace osu.Game.Online.Leaderboards
{
    /// <summary>
    /// Peersu: short-lived in-memory cache for public (unauthenticated) leaderboard fetches,
    /// so repeatedly opening the same leaderboard does not hammer the osu! API.
    /// </summary>
    public static class PublicLeaderboardCache
    {
        private static readonly TimeSpan cacheTtl = TimeSpan.FromMinutes(5);

        private static readonly Dictionary<string, CacheEntry> cache = new Dictionary<string, CacheEntry>();

        private record CacheEntry(LeaderboardScores Scores, DateTime FetchedAt);

        public static string MakeKey(IBeatmapInfo beatmap, IRulesetInfo ruleset, BeatmapLeaderboardScope scope, IReadOnlyList<Mod>? mods, int userId)
        {
            string modsKey = mods == null ? string.Empty : string.Join(@",", mods.Select(m => m.Acronym).OrderBy(a => a, StringComparer.Ordinal));
            return $"{beatmap.OnlineID}:{ruleset.OnlineID}:{scope}:{modsKey}:{userId}";
        }

        public static bool TryGet(string key, out LeaderboardScores scores)
        {
            lock (cache)
            {
                if (cache.TryGetValue(key, out var entry) && entry != null && DateTime.Now - entry.FetchedAt < cacheTtl)
                {
                    scores = entry.Scores;
                    return true;
                }

                cache.Remove(key);
                scores = null!;
                return false;
            }
        }

        public static void Set(string key, LeaderboardScores scores)
        {
            lock (cache)
                cache[key] = new CacheEntry(scores, DateTime.Now);
        }
    }
}