// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Play
{
    /// <summary>
    /// A full-screen "waiting for players" indicator used during the co-op ready handshake (before
    /// gameplay begins, while the local clock is held until the peer also confirms readiness) and
    /// after the local player has finished while still waiting for the partner to complete.
    /// <para>
    /// This drawable is purely informational — it never intercepts input, so the player can still
    /// pause, retry or exit while it is visible.
    /// </para>
    /// </summary>
    public partial class PeersuWaitingOverlay : Container
    {
        private OsuSpriteText titleText = null!;
        private OsuSpriteText subtitleText = null!;
        private FillFlowContainer dotContainer = null!;

        /// <summary>Whether the overlay is currently showing a waiting state.</summary>
        public bool IsWaiting { get; private set; }

        public PeersuWaitingOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChild = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.Black.Opacity(0.55f),
                    },
                    new FillFlowContainer
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Direction = FillDirection.Vertical,
                        AutoSizeAxes = Axes.Both,
                        Spacing = new Vector2(0, 12),
                        Children = new Drawable[]
                        {
                            titleText = new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Font = OsuFont.GetFont(size: 34, weight: FontWeight.Bold),
                                Colour = Color4.White,
                            },
                            subtitleText = new OsuSpriteText
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Font = OsuFont.GetFont(size: 18, weight: FontWeight.Regular),
                                Colour = Color4.White.Opacity(0.75f),
                            },
                            dotContainer = new FillFlowContainer
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Direction = FillDirection.Horizontal,
                                AutoSizeAxes = Axes.Both,
                                Spacing = new Vector2(9, 0),
                                Margin = new MarginPadding { Top = 10 },
                            },
                        },
                    },
                },
            };

            // three staggered, pulsing dots — a classic "waiting" indicator.
            for (int i = 0; i < 3; i++)
            {
                int index = i;

                // a leaf Box has no CornerRadius/Masking (those live on CompositeDrawable), so each dot is a
                // rounded, masked container wrapping a filling box — the standard filled-circle pattern.
                var dot = new Container
                {
                    Width = 9,
                    Height = 9,
                    CornerRadius = 4.5f,
                    Masking = true,
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Alpha = 0.25f,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = Color4.White,
                        },
                    },
                };

                dotContainer.Add(dot);

                dot.Delay(index * 160)
                   .FadeTo(1f, 380, Easing.OutQuad)
                   .Then()
                   .FadeTo(0.25f, 380, Easing.InQuad)
                   .Loop();
            }
        }

        /// <summary>
        /// Shows the overlay with the given title/subtitle.
        /// </summary>
        public void ShowWaiting(string title, string? subtitle = null)
        {
            IsWaiting = true;

            UpdateText(title, subtitle);

            this.FadeTo(1, 250, Easing.OutQuad);
        }

        /// <summary>
        /// Updates the displayed title/subtitle without changing visibility.
        /// </summary>
        public void UpdateText(string title, string? subtitle = null)
        {
            titleText.Text = title;
            subtitleText.Text = subtitle ?? string.Empty;
            subtitleText.Alpha = string.IsNullOrEmpty(subtitle) ? 0 : 1;
        }

        /// <summary>
        /// Hides the overlay.
        /// </summary>
        public void FadeOutWaiting()
        {
            IsWaiting = false;
            this.FadeOut(250, Easing.OutQuad);
        }

        /// <summary>
        /// This overlay is purely informational and must never intercept input (the player can still
        /// pause / exit while it is visible), so it reports that it contains no positional input.
        /// </summary>
        public override bool ReceivePositionalInputAt(Vector2 screenSpacePos) => false;
    }
}