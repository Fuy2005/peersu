// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Game.Online.API
{
    /// <summary>
    /// Peersu: community beatmap mirror download chain.
    /// Official bancho (<c>beatmapsets/&#123;id&#125;/download</c>) is never contacted;
    /// mirrors are tried in order and the caller falls back to other means
    /// (e.g. Steam P2P session sync) when every mirror fails.
    /// </summary>
    public static class BeatmapMirrorChain
    {
        /// <summary>
        /// Mirror base URLs, each followed by the beatmap set id (produces the .osz download URL).
        /// </summary>
        public static readonly string[] Mirrors =
        {
            @"https://osu.direct/api/d/",
            @"https://catboy.best/d/",
            @"https://nekoha.moe/api/d/",
        };

        /// <summary>
        /// Public no-auth beatmap search endpoints tried in order when searching via mirror
        /// (catboy.best / Mino primary, osu.direct fallback).
        /// Note: beatconnect.io (not .to) requires a Patreon API key for its search API.
        /// </summary>
        public static readonly string[] SearchMirrors =
        {
            @"https://catboy.best/api/v2/search",
            @"https://osu.direct/api/v2/search",
        };

        public static readonly string Primary = Mirrors[0];
    }
}