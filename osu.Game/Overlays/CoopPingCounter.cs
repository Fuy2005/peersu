// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Online.Steam;
using osuTK;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Compact bottom-right HUD pill showing live co-op connection latency — the latest ping/pong
    /// probe (<c>Ping: XX ms</c>) and the smoothed round-trip time (<c>RTT: XX ms</c>) — styled
    /// after <see cref="Graphics.UserInterface.FPSCounter"/>.
    /// <para>
    /// Visible only while the <see cref="OsuSetting.PeersuShowPingCounter"/> setting is enabled and
    /// the session is <see cref="SteamSessionState.Connected"/>. Docks flush in the bottom-right
    /// corner, or floats above the FPS counter whenever <see cref="OsuSetting.ShowFpsDisplay"/> is
    /// on.
    /// </para>
    /// </summary>
    public partial class CoopPingCounter : VisibilityContainer
    {
        private const float pill_height = 26;
        private const float corner_margin = 5;
        private const double update_interval_ms = 250;

        [Resolved(canBeNull: true)]
        private SteamP2PSession? session { get; set; }

        [Resolved]
        private OsuConfigManager config { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        private Container background = null!;
        private OsuSpriteText pingText = null!;
        private OsuSpriteText rttText = null!;

        private Bindable<bool> showPingCounter = null!;
        private Bindable<bool> showFpsDisplay = null!;

        private double nextUpdateTime;

        public CoopPingCounter()
        {
            AutoSizeAxes = Axes.Both;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChildren = new Drawable[]
            {
                new Container
                {
                    Height = pill_height,
                    Children = new Drawable[]
                    {
                        background = new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            CornerRadius = 5,
                            CornerExponent = 5f,
                            Masking = true,
                            Alpha = 0.4f,
                            Child = new Box
                            {
                                Colour = colours.Gray0,
                                RelativeSizeAxes = Axes.Both,
                            },
                        },
                        new FillFlowContainer
                        {
                            Anchor = Anchor.TopRight,
                            Origin = Anchor.TopRight,
                            AutoSizeAxes = Axes.Both,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(8, 0),
                            Margin = new MarginPadding { Right = 6 },
                            Children = new Drawable[]
                            {
                                pingText = new OsuSpriteText
                                {
                                    Font = OsuFont.Default.With(fixedWidth: true, size: 13, weight: FontWeight.SemiBold),
                                    Text = "Ping: -- ms",
                                },
                                rttText = new OsuSpriteText
                                {
                                    Font = OsuFont.Default.With(fixedWidth: true, size: 13, weight: FontWeight.SemiBold),
                                    Text = "RTT: -- ms",
                                },
                            },
                        },
                    },
                },
            };

            showPingCounter = config.GetBindable<bool>(OsuSetting.PeersuShowPingCounter);
            showFpsDisplay = config.GetBindable<bool>(OsuSetting.ShowFpsDisplay);

            showPingCounter.BindValueChanged(_ => updateVisibility());
            showFpsDisplay.BindValueChanged(_ => updateDocking(), true);

            if (session != null)
                session.State.BindValueChanged(_ => updateVisibility());

            updateVisibility();
        }

        protected override void PopIn() => this.FadeIn(100);

        protected override void PopOut() => this.FadeOut(100);

        protected override bool OnHover(HoverEvent e)
        {
            background.FadeTo(1, 200);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            background.FadeTo(0.4f, 200);
            base.OnHoverLost(e);
        }

        protected override void Update()
        {
            base.Update();

            if (Time.Current < nextUpdateTime)
                return;

            nextUpdateTime = Time.Current + update_interval_ms;

            double? ping = session?.LatestPingSampleMs > 0 ? session.LatestPingSampleMs : (double?) null;
            double? rtt = session?.SmoothedRttMs > 0 ? session.SmoothedRttMs : (double?) null;

            pingText.Text = ping is { } p ? $"Ping: {p:F0} ms" : "Ping: -- ms";
            rttText.Text = rtt is { } r ? $"RTT: {r:F0} ms" : "RTT: -- ms";
        }

        /// <summary>
        /// The pill is shown only while the setting is on and a co-op session is connected.
        /// </summary>
        private void updateVisibility()
        {
            State.Value = showPingCounter.Value && session?.State.Value == SteamSessionState.Connected
                ? Visibility.Visible
                : Visibility.Hidden;
        }

        /// <summary>
        /// Floats above the FPS counter (which is docked 5px from the bottom and 26px tall) while
        /// <see cref="OsuSetting.ShowFpsDisplay"/> is on; docks flush otherwise.
        /// </summary>
        private void updateDocking()
        {
            float targetY = showFpsDisplay.Value ? -(pill_height + corner_margin) : 0;
            this.MoveToY(targetY, 150, Easing.OutQuint);
        }
    }
}