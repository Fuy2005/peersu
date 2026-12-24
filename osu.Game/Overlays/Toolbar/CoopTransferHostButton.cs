// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Online.Steam;
using osuTK.Graphics;

namespace osu.Game.Overlays.Toolbar
{
    /// <summary>
    /// Peersu!'s "Transfer Host" button. Visible only while hosting an active co-op session and while
    /// no gameplay is running; clicking transfers host authority to the peer (MSG_HOST_TRANSFER),
    /// demoting the local player to client and promoting the peer to host.
    /// </summary>
    public partial class CoopTransferHostButton : Container
    {
        private const float button_height = 24;
        private const float button_width = 110;

        private static readonly Color4 baseColour = OsuColour.Gray(0.3f);
        private static readonly Color4 hoverColour = new Color4(0.3f, 0.3f, 0.3f, 1f);

        [Resolved(canBeNull: true)]
        private SteamP2PSession session { get; set; }

        [Resolved(canBeNull: true)]
        private CoopGameplaySync gameplaySync { get; set; }

        private Box backgroundBox;
        private Container tooltip;

        /// <summary>Current visibility state — guards Show/Hide so the per-frame poll doesn't retrigger fades.</summary>
        private bool shown;

        public CoopTransferHostButton()
        {
            Width = button_width;
            Height = button_height;
            Margin = new MarginPadding { Top = (Toolbar.HEIGHT - button_height) / 2 };
            Alpha = 0;

            Children = new Drawable[]
            {
                new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    CornerRadius = button_height / 2,
                    Masking = true,
                    Children = new Drawable[]
                    {
                        backgroundBox = new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = baseColour,
                        },
                    },
                },
                new OsuSpriteText
                {
                    Text = "Transfer Host",
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Font = OsuFont.GetFont(size: 11, weight: FontWeight.Bold),
                },
                tooltip = new Container
                {
                    Anchor = Anchor.TopRight,
                    Origin = Anchor.TopCentre,
                    Y = button_height + 6,
                    AutoSizeAxes = Axes.Both,
                    CornerRadius = 4,
                    Masking = true,
                    Alpha = 0,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = OsuColour.Gray(0.15f),
                        },
                        new OsuSpriteText
                        {
                            Text = "Hand host authority to your peer",
                            Anchor = Anchor.Centre,
                            Origin = Anchor.Centre,
                            Margin = new MarginPadding(6),
                            Font = OsuFont.GetFont(size: 12),
                            Shadow = true,
                        },
                    },
                },
            };
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            if (session == null)
                return;

            session.State.BindValueChanged(_ => updateVisibility(), false);
            session.IsHostBindable.BindValueChanged(_ => updateVisibility(), false);
        }

        protected override void Update()
        {
            base.Update();

            // CoopGameplaySync.IsActive is a plain bool (not bindable) — poll so the button hides the
            // moment gameplay starts and returns once it ends.
            updateVisibility();
        }

        protected override bool OnClick(ClickEvent e)
        {
            session?.TransferHost();
            return true;
        }

        protected override bool OnHover(HoverEvent e)
        {
            backgroundBox.FadeColour(hoverColour, 150, Easing.OutQuint);
            tooltip.FadeIn(150, Easing.OutQuint);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            backgroundBox.FadeColour(baseColour, 150, Easing.OutQuint);
            tooltip.FadeOut(150, Easing.OutQuint);
            base.OnHoverLost(e);
        }

        private void updateVisibility()
        {
            bool shouldShow = session != null
                              && session.IsCoopSessionActive
                              && session.IsHost
                              && gameplaySync?.IsActive != true;

            if (shouldShow == shown)
                return;

            shown = shouldShow;

            if (shouldShow)
                Show();
            else
                Hide();
        }
    }
}