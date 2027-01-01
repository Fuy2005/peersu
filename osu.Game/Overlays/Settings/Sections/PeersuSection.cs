// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays.Settings.Sections
{
    /// <summary>
    /// Peersu! 2-player co-op session settings: host a lobby (producing a shareable room code)
    /// or join an existing lobby by room code over Steam Datagram Relay.
    /// </summary>
    public partial class PeersuSection : SettingsSection
    {
        public override LocalisableString Header => "peersu!";

        public override Drawable CreateIcon() => new Container
        {
            RelativeSizeAxes = Axes.Both,
            Children = new Drawable[]
            {
                new SpriteIcon
                {
                    RelativeSizeAxes = Axes.Both,
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Alpha = 0.4f,
                    Icon = OsuIcon.RulesetOsu,
                },
                new SpriteIcon
                {
                    RelativeSizeAxes = Axes.Both,
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Icon = OsuIcon.Online,
                },
            },
        };

        public PeersuSection()
        {
            FlowContent.Add(new PeersuConnectionSettings());
        }
    }
}