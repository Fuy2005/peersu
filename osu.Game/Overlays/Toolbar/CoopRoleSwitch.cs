// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Framework.Utils;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Online.Steam;
using osuTK.Graphics;

namespace osu.Game.Overlays.Toolbar
{
    /// <summary>
    /// Peersu!'s top-HUD sliding Aim/Tap role switch.
    /// Visible only while a co-op session is active; clicking it swaps the local role and sends a
    /// role-change packet so the peer's switch stays an inverse mirror (Aim &lt;-&gt; Tap).
    /// </summary>
    public partial class CoopRoleSwitch : Container
    {
        private const float switch_width = 110;
        private const float switch_height = 24;
        private const float slide_duration = 300;

        private static readonly Color4 baseColour = OsuColour.Gray(0.3f);
        private static readonly Color4 hoverColour = new Color4(0.3f, 0.3f, 0.3f, 1f);
        private static readonly Color4 highlightColour = new Color4(1f, 0.72f, 0.3f, 1f);

        [Resolved(canBeNull: true)]
        private SteamP2PSession session { get; set; }

        private Box backgroundBox;
        private Container highlight;
        private OsuSpriteText aimLabel;
        private OsuSpriteText tapLabel;

        /// <summary>Current visibility state — guards the visibility transitions so repeated state changes don't retrigger them.</summary>
        private bool shown;

        public CoopRoleSwitch()
        {
            // Part 4 (Run 2): start collapsed (width 0) so the toolbar has no invisible gap before the
            // first session. The switch stays in the tree permanently and collapses/expands via width —
            // see updateVisibility.
            Width = 0;
            Height = switch_height;
            Alpha = 0;
            Margin = new MarginPadding { Top = (Toolbar.HEIGHT - switch_height) / 2 };

            Children = new Drawable[]
            {
                new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    CornerRadius = switch_height / 2,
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
                highlight = new Container
                {
                    Width = switch_width / 2,
                    Height = switch_height,
                    CornerRadius = switch_height / 2,
                    Masking = true,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = highlightColour,
                        },
                    },
                },
                aimLabel = new OsuSpriteText
                {
                    Text = "Aim",
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.Centre,
                    X = switch_width / 4,
                    Font = OsuFont.GetFont(size: 11, weight: FontWeight.Bold),
                    Alpha = 0.4f,
                },
                tapLabel = new OsuSpriteText
                {
                    Text = "Tap",
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.Centre,
                    X = switch_width * 3 / 4,
                    Font = OsuFont.GetFont(size: 11, weight: FontWeight.Bold),
                },
            };
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            if (session == null)
                return;

            session.State.BindValueChanged(_ => updateVisibility(), true);
            session.LocalRole.BindValueChanged(role => updateRole(role.NewValue), true);

            updateVisibility();
        }

        protected override bool OnClick(ClickEvent e)
        {
            // Peersu!: client input lock (GOALS.md Part 4) — only the host may swap roles; the client's
            // switch remains a mirror of the host's state.
            if (session?.IsClientInputLocked == true)
                return true;

            session?.SwitchRole();
            return true;
        }

        protected override bool OnHover(HoverEvent e)
        {
            backgroundBox.FadeColour(hoverColour, 150, Easing.OutQuint);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            backgroundBox.FadeColour(baseColour, 150, Easing.OutQuint);
        }

        private void updateVisibility()
        {
            bool shouldShow = session?.IsCoopSessionActive == true;

            if (shouldShow == shown)
                return;

            shown = shouldShow;

            // Part 4 (Run 2): never use Show()/Hide() here — Hide() expires the drawable's lifetime and
            // the framework removes it from the toolbar for good, after which Show() can't bring it back
            // (the switch would vanish forever after a session ends). Instead the switch stays in the
            // tree permanently and collapses its toolbar slot via width when hidden.
            if (shouldShow)
            {
                Width = switch_width;
                InvalidateParentAutoSize();
                this.FadeIn(150, Easing.OutQuint);
            }
            else
            {
                this.FadeOut(150, Easing.OutQuint);
                Scheduler.AddDelayed(() =>
                {
                    if (!shown)
                    {
                        Width = 0;
                        InvalidateParentAutoSize();
                    }
                }, 150);
            }
        }

        /// <summary>
        /// Notifies the toolbar's auto-sizing ancestors that the switch's slot width just changed.
        /// A Width change only emits DrawSize invalidation, which auto-sizing containers (which
        /// re-measure on RequiredParentSizeToFit/Presence) ignore — without this the expanded
        /// switch never receives a layout slot. Same root cause as the "Transfer Host never
        /// renders" bug fixed in <see cref="CoopTransferHostButton"/>.
        /// </summary>
        private void InvalidateParentAutoSize()
        {
            for (Drawable d = this; d != null; d = d.Parent)
                d.Invalidate(Invalidation.RequiredParentSizeToFit);
        }

        private void updateRole(CoopRole role)
        {
            bool aimActive = role == CoopRole.Aim;

            highlight.MoveToX(aimActive ? 0 : switch_width / 2, slide_duration, Easing.OutQuint);
            aimLabel.FadeTo(aimActive ? 1f : 0.4f, slide_duration, Easing.OutQuint);
            tapLabel.FadeTo(aimActive ? 0.4f : 1f, slide_duration, Easing.OutQuint);
        }
    }
}