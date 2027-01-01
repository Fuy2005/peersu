// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using osu.Framework.IO.Network;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Overlays.BeatmapListing;
using osu.Game.Rulesets;

namespace osu.Game.Online.API.Requests
{
    /// <summary>
    /// Peersu: anonymous beatmap search request against <see cref="BeatmapMirrorChain.SearchMirrors"/>
    /// (catboy.best primary, osu.direct fallback). Never attaches an osu! bearer token.
    /// </summary>
    public class SearchBeatmapSetsMirrorRequest : APIRequest<SearchBeatmapSetsResponse>
    {
        public const int PAGE_SIZE = 50;

        public int MirrorIndex { get; set; }

        private readonly string query;
        private readonly RulesetInfo ruleset;
        private readonly SearchCategory searchCategory;
        private readonly int page;
        private readonly SearchExplicit explicitContent;

        public SearchBeatmapSetsMirrorRequest(
            string query,
            RulesetInfo ruleset,
            SearchCategory searchCategory = SearchCategory.Any,
            int page = 0,
            SearchExplicit explicitContent = SearchExplicit.Hide)
        {
            this.query = query;
            this.ruleset = ruleset;
            this.searchCategory = searchCategory;
            this.page = Math.Max(0, page);
            this.explicitContent = explicitContent;
        }

        protected override string Target => string.Empty;

        protected override string Uri => BeatmapMirrorChain.SearchMirrors[MirrorIndex];

        public override bool RequiresAuthentication => false;

        public override bool AttachBearerToken => false;

        protected override WebRequest CreateWebRequest()
        {
            var req = new OsuWebRequest(Uri)
            {
                Timeout = 15000,
            };

            if (!string.IsNullOrEmpty(query))
                req.AddParameter("query", query);

            if (ruleset?.OnlineID >= 0)
                req.AddParameter("mode", ruleset.OnlineID.ToString(CultureInfo.InvariantCulture));

            int? statusParam = searchCategory switch
            {
                SearchCategory.Any => null,
                SearchCategory.Ranked => 1,
                SearchCategory.Qualified => 3,
                SearchCategory.Loved => 4,
                SearchCategory.Pending => 0,
                SearchCategory.Wip => -1,
                SearchCategory.Graveyard => -2,
                SearchCategory.Leaderboard => 1,
                _ => null,
            };

            if (statusParam.HasValue)
                req.AddParameter("status", statusParam.Value.ToString(CultureInfo.InvariantCulture));

            req.AddParameter("limit", PAGE_SIZE.ToString(CultureInfo.InvariantCulture));
            req.AddParameter("offset", (page * PAGE_SIZE).ToString(CultureInfo.InvariantCulture));
            req.AddParameter("nsfw", explicitContent == SearchExplicit.Show ? "true" : "false");

            return req;
        }

        protected override void PostProcess()
        {
            string raw = WebRequest?.GetResponseString();

            if (string.IsNullOrWhiteSpace(raw))
            {
                Fail(new InvalidOperationException("Mirror search returned an empty response."));
                return;
            }

            try
            {
                string trimmed = raw.TrimStart();
                SearchBeatmapSetsResponse parsed;

                if (trimmed.StartsWith('['))
                {
                    var sets = JsonConvert.DeserializeObject<List<APIBeatmapSet>>(trimmed) ?? new List<APIBeatmapSet>();
                    parsed = new SearchBeatmapSetsResponse
                    {
                        BeatmapSets = sets,
                        Total = sets.Count,
                    };
                }
                else
                {
                    parsed = JsonConvert.DeserializeObject<SearchBeatmapSetsResponse>(trimmed);
                }

                if (parsed?.BeatmapSets == null)
                {
                    Fail(new InvalidOperationException("Mirror search returned an unexpected JSON shape."));
                    return;
                }

                TriggerSuccess(parsed);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }
    }
}
