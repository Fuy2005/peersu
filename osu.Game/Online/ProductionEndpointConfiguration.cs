// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Game.Online
{
    public class ProductionEndpointConfiguration : EndpointConfiguration
    {
        public ProductionEndpointConfiguration()
        {
            // Peersu: official osu! client credentials removed — login is BYO-only (see Settings).
            WebsiteUrl = APIUrl = @"https://osu.ppy.sh";
            SpectatorUrl = "https://spectator.osu.ppy.sh/spectator";
            MultiplayerUrl = "https://spectator.osu.ppy.sh/multiplayer";
            MetadataUrl = "https://spectator.osu.ppy.sh/metadata";
            BeatmapSubmissionServiceUrl = "https://bss.ppy.sh";
        }
    }
}
