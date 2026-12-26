// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Framework.Logging;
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

        /// <summary>Current visibility state — guards the visibility transitions so the per-frame poll doesn't retrigger them.</summary>
        private bool shown;

        public CoopTransferHostButton()
        {
            // Part 4 (Run 2): start collapsed (width 0) so the toolbar has no invisible gap before the
            // first session. The button stays in the tree permanently and collapses/expands via width —
            // see updateVisibility.
            Width = 0;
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

            // GOALS.md Run 6 Part 2: also re-evaluate on every host-role change event (transfers can
            // flip back and forth repeatedly), so the button reappears the moment authority lands back
            // on this side. The per-frame Update() poll remains the backstop for the non-bindable
            // CoopGameplaySync.IsActive condition.
            session.HostChanged += onHostChanged;
        }

        private void onHostChanged() => updateVisibility();

        protected override void Dispose(bool isDisposing)
        {
            if (session != null)
                session.HostChanged -= onHostChanged;

            base.Dispose(isDisposing);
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

            // Part 4 (Run 2): never use Show()/Hide() here — Hide() expires the drawable's lifetime and
            // the framework removes it from the toolbar for good, after which Show() can't bring it back
            // (this is why the button vanished after the first round). Instead the button stays in the
            // tree permanently and collapses its toolbar slot via width when hidden.
            //
            // Run 7 Part 3: re-assert against the LIVE draw state instead of early-returning on an
            // unchanged `shown` flag. If an external factor collapses the button (a toolbar re-layout
            // that re-measures the slot without this button's RequiredParentSizeToFit invalidation, a
            // zeroed alpha, …), `shown` stays true and the old early-return would leave the button
            // invisible forever — including for a player who just received host authority via transfer.
            // Re-assert only when the live state has actually collapsed (Width 0 / Alpha 0), so the
            // per-frame poll never restarts the fade-in transition or fights the fade-out.
            if (shouldShow)
            {
                if (shown && Width == button_width && Alpha > 0)
                    return;

                bool wasHidden = !shown;
                shown = true;
                Width = button_width;
                InvalidateParentAutoSize();
                this.FadeIn(150, Easing.OutQuint);

                if (wasHidden)
                {
                    // Run 3 observability: the live-test report could not tell whether the button ever
                    // rendered, so log the exact moment the host-side visibility condition is met.
                    Logger.Log("Peersu! transfer host button now visible (connected + host + not in gameplay).");
                }

                return;
            }

            if (!shown)
                return;

            shown = false;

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

        /// <summary>
        /// Notifies the toolbar's auto-sizing ancestors that this button's slot width just changed.
        /// Setting <see cref="Drawable.Width"/> only emits a DrawSize invalidation, but every
        /// auto-sizing container in the path (the toolbar's FillFlowContainer, the right-button
        /// container and the toolbar grid) only re-measures its children when
        /// RequiredParentSizeToFit/Presence is invalidated. Without this notification the expanded
        /// button never receives a layout slot and the toolbar keeps its old width — the root cause
        /// of the "Transfer Host never renders" bug.
        /// </summary>
        private void InvalidateParentAutoSize()
        {
            for (Drawable d = this; d != null; d = d.Parent)
                d.Invalidate(Invalidation.RequiredParentSizeToFit);
        }
    }
}