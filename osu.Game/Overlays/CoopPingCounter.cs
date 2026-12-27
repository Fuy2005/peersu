// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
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
using osuTK.Graphics;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Compact bottom-right HUD pill showing co-op link latency, styled after
    /// <see cref="Graphics.UserInterface.FPSCounter"/>: collapsed it shows the latest one-way ping
    /// (RTT/2, e.g. <c>30ms</c>) over the rolling jitter (e.g. <c>±3ms</c>); hovering smoothly
    /// expands the pill to reveal <c>RTT/2</c> / <c>Jitter</c> labels and a small rolling bar graph
    /// of recent one-way samples.
    /// <para>
    /// Visible only while the <see cref="OsuSetting.PeersuShowPingCounter"/> setting is enabled and
    /// the session is <see cref="SteamSessionState.Connected"/>. Docks flush in the bottom-right
    /// corner, or floats above the FPS counter whenever <see cref="OsuSetting.ShowFpsDisplay"/> is
    /// on.
    /// </para>
    /// </summary>
    public partial class CoopPingCounter : VisibilityContainer
    {
        private const float collapsed_width = 72;
        private const float collapsed_height = 26;
        private const float expanded_width = 208;
        private const float expanded_height = 52;
        private const float idle_background_alpha = 0.4f;
        private const double expand_duration = 200;

        [Resolved(canBeNull: true)]
        private SteamP2PSession? session { get; set; }

        [Resolved]
        private OsuConfigManager config { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        /// <summary>
        /// The FPS counter this pill stacks above (and copies its width from). Resolved optionally so
        /// the pill still renders standalone if the counter is not mounted.
        /// </summary>
        [Resolved(canBeNull: true)]
        private Graphics.UserInterface.FPSCounter? fpsCounter { get; set; }

        private Container background = null!;
        private FillFlowContainer rttRow = null!;
        private FillFlowContainer jitterRow = null!;
        private OsuSpriteText rttLabel = null!;
        private OsuSpriteText rttValue = null!;
        private OsuSpriteText jitterLabel = null!;
        private OsuSpriteText jitterValue = null!;
        private PingSparkline sparkline = null!;

        private Bindable<bool> showPingCounter = null!;
        private Bindable<bool> showFpsDisplay = null!;

        private bool isExpanded;
        private double nextUpdateTime;

        /// <summary>Collapsed width; synced to the FPS counter's width while it is visible.</summary>
        private float collapsedWidth = collapsed_width;

        private bool? lastFpsVisible;

        public CoopPingCounter()
        {
            Width = collapsed_width;
            Height = collapsed_height;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            background = new Container
            {
                RelativeSizeAxes = Axes.Both,
                CornerRadius = 5,
                CornerExponent = 5,
                Masking = true,
                Alpha = idle_background_alpha,
                Child = new Box
                {
                    Colour = colours.Gray0,
                    RelativeSizeAxes = Axes.Both,
                },
            };

            rttLabel = new OsuSpriteText
            {
                Font = OsuFont.Default.With(size: 10, weight: FontWeight.SemiBold),
                Text = "RTT/2",
                Alpha = 0,
                // optically centre the smaller label against the 13px value next to it
                Margin = new MarginPadding { Top = 2 },
            };
            rttValue = new OsuSpriteText
            {
                Font = OsuFont.Default.With(fixedWidth: true, size: 13, weight: FontWeight.SemiBold),
                Text = "--ms",
            };
            jitterLabel = new OsuSpriteText
            {
                Font = OsuFont.Default.With(size: 10, weight: FontWeight.SemiBold),
                Text = "Jitter",
                Alpha = 0,
            };
            jitterValue = new OsuSpriteText
            {
                Font = OsuFont.Default.With(fixedWidth: true, size: 10, weight: FontWeight.SemiBold),
                Text = "\u00B1--ms",
            };

            sparkline = new PingSparkline(colours)
            {
                Anchor = Anchor.CentreRight,
                Origin = Anchor.CentreRight,
                Margin = new MarginPadding { Right = 10 },
                Alpha = 0,
            };

            rttRow = MakeRow(rttLabel, rttValue);
            rttRow.Y = -1;
            jitterRow = MakeRow(jitterLabel, jitterValue);
            jitterRow.Y = 12;

            InternalChildren = new Drawable[]
            {
                background,
                rttRow,
                jitterRow,
                sparkline,
            };

            showPingCounter = config.GetBindable<bool>(OsuSetting.PeersuShowPingCounter);
            showFpsDisplay = config.GetBindable<bool>(OsuSetting.ShowFpsDisplay);

            showPingCounter.BindValueChanged(_ => updateVisibility());
            showFpsDisplay.BindValueChanged(_ => updateDocking());

            // bugfix: the pill used to appear only after toggling the setting off/on while already
            // connected — watch the session state so connecting with the setting already on shows it
            // immediately (and dropping the connection hides it again).
            // Direct invocation (not Schedule): session state transitions fire on the update thread, and this pill
            // is a VisibilityContainer that starts Hidden — while hidden its Alpha is 0, so UpdateSubTree() skips
            // its Scheduler entirely and any queued delegate would never run (the pill could not appear on connect).
            if (session != null)
                session.State.ValueChanged += onSessionStateChanged;

            // the session may already be connected at load time — evaluate the initial visibility now.
            updateVisibility();
        }

        private void onSessionStateChanged(ValueChangedEvent<SteamSessionState> state) => updateVisibility();

        protected override void Dispose(bool isDisposing)
        {
            if (session != null)
                session.State.ValueChanged -= onSessionStateChanged;

            base.Dispose(isDisposing);
        }

        protected override void PopIn() => this.FadeIn(100);

        protected override void PopOut() => this.FadeOut(100);

        protected override bool OnHover(HoverEvent e)
        {
            setExpanded(true);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            setExpanded(false);
            base.OnHoverLost(e);
        }

        protected override void Update()
        {
            base.Update();

            // track the FPS counter's effective visibility (both the setting toggle and the Ctrl+F11
            // shortcut end up in its State) so the pill docks above it exactly while it is on screen.
            bool fpsVisible = fpsCounter != null && fpsCounter.State.Value == Visibility.Visible;

            if (lastFpsVisible != fpsVisible)
            {
                lastFpsVisible = fpsVisible;
                updateDocking();

                if (!fpsVisible && collapsedWidth != collapsed_width)
                {
                    collapsedWidth = collapsed_width;

                    if (!isExpanded)
                        Width = collapsedWidth;
                }
            }

            if (Time.Current < nextUpdateTime)
                return;

            nextUpdateTime = Time.Current + 250;

            // match the FPS counter's pill width while it is visible so the two stack cleanly.
            if (fpsVisible && fpsCounter != null)
            {
                float targetWidth = fpsCounter.DrawWidth;

                if (targetWidth > 0 && Math.Abs(targetWidth - collapsedWidth) > 0.5f)
                {
                    collapsedWidth = targetWidth;

                    if (!isExpanded)
                        Width = collapsedWidth;
                }
            }

            double latestOnewayMs = session != null && session.LatestPingSampleMs > 0 ? session.LatestPingSampleMs / 2 : -1;
            rttValue.Text = latestOnewayMs >= 0 ? $"{(int) Math.Round(latestOnewayMs)}ms" : "--ms";

            double jitterMs = -1;
            IReadOnlyList<double>? samples = session?.RecentRttSamples;

            if (samples != null && samples.Count >= 2)
            {
                // rolling mean absolute difference between consecutive one-way (RTT/2) samples
                double sum = 0;
                double previous = 0;

                for (int i = 0; i < samples.Count; i++)
                {
                    if (i > 0)
                        sum += Math.Abs(samples[i] - previous) / 2;
                    previous = samples[i];
                }

                jitterMs = sum / (samples.Count - 1);
            }

            jitterValue.Text = jitterMs >= 0 ? $"\u00B1{(int) Math.Round(jitterMs)}ms" : "\u00B1--ms";

            if (samples != null)
                sparkline.SetSamples(samples);
        }

        /// <summary>
        /// The pill is shown only while the setting is on and a co-op session is connected.
        /// </summary>
        private void updateVisibility()
        {
            bool shouldShow = showPingCounter.Value && session?.State.Value == SteamSessionState.Connected;
            State.Value = shouldShow ? Visibility.Visible : Visibility.Hidden;

            if (!shouldShow && isExpanded)
                setExpanded(false);
        }

        /// <summary>
        /// Floats the pill above the FPS counter (which is docked 5px from the bottom and 26px
        /// tall) while <see cref="OsuSetting.ShowFpsDisplay"/> is on.
        /// </summary>
        private void updateDocking()
        {
            // the FPS counter is docked 5px from the bottom and is 26px tall; stack above it only
            // while it is actually on screen (setting toggle or Ctrl+F11 shortcut).
            bool fpsVisible = fpsCounter != null && fpsCounter.State.Value == Visibility.Visible;
            float targetY = fpsVisible ? -(26 + 5) : 0;
            this.MoveToY(targetY, expand_duration, Easing.OutQuint);
        }

        private FillFlowContainer MakeRow(params OsuSpriteText[] children) => new FillFlowContainer
        {
            Anchor = Anchor.TopRight,
            Origin = Anchor.TopRight,
            AutoSizeAxes = Axes.Both,
            Direction = FillDirection.Horizontal,
            Spacing = new Vector2(6, 0),
            Margin = new MarginPadding { Right = 8 },
            Children = children,
        };

        /// <summary>
        /// Smoothly resizes the pill between its collapsed (values only) and expanded (labels plus
        /// sparkline) states. Expanded rows slide 105px left (clearing the 95px-wide sparkline docked
        /// 10px from the right edge plus an 8px gap) while labels and sparkline fade in.
        /// </summary>
        private void setExpanded(bool expanded)
        {
            if (isExpanded == expanded)
                return;

            isExpanded = expanded;

            const Easing easing = Easing.OutQuint;

            this.ResizeTo(new Vector2(expanded ? expanded_width : collapsedWidth,
                                      expanded ? expanded_height : collapsed_height), expand_duration, easing);

            rttRow.MoveTo(new Vector2(expanded ? -105 : 0, expanded ? 8 : -1), expand_duration, easing);
            jitterRow.MoveTo(new Vector2(expanded ? -105 : 0, expanded ? 28 : 12), expand_duration, easing);

            rttLabel.FadeTo(expanded ? 1 : 0, expand_duration);
            jitterLabel.FadeTo(expanded ? 1 : 0, expand_duration);
            sparkline.FadeTo(expanded ? 1 : 0, expand_duration);
            background.FadeTo(expanded ? 1 : idle_background_alpha, expand_duration);
        }

        /// <summary>
        /// Compact rolling bar graph of recent one-way (RTT/2) samples. Bars are bottom-aligned and
        /// right-anchored (latest sample rightmost); heights scale against the window maximum and
        /// colours follow absolute latency thresholds.
        /// </summary>
        private partial class PingSparkline : Container
        {
            private const int bar_count = 32;
            private const float bar_width = 2;
            private const float bar_gap = 1;
            private const float max_bar_height = 30;

            private readonly Box[] bars;
            private readonly OsuColour colours;

            public PingSparkline(OsuColour colours)
            {
                this.colours = colours;

                Size = new Vector2(bar_count * (bar_width + bar_gap) - bar_gap, max_bar_height + 2);

                bars = new Box[bar_count];
                for (int i = 0; i < bar_count; i++)
                {
                    bars[i] = new Box
                    {
                        X = i * (bar_width + bar_gap),
                        Width = bar_width,
                        Height = 0,
                        Y = max_bar_height,
                        Colour = colours.Lime0,
                        Alpha = 0.85f,
                    };
                    AddInternal(bars[i]);
                }
            }

            public void SetSamples(IReadOnlyList<double> rttSamplesMs)
            {
                int visible = Math.Min(rttSamplesMs.Count, bar_count);
                int firstSample = rttSamplesMs.Count - visible;
                double maxOnewayMs = 0;

                for (int i = firstSample; i < rttSamplesMs.Count; i++)
                    maxOnewayMs = Math.Max(maxOnewayMs, rttSamplesMs[i] / 2);

                double scale = Math.Max(maxOnewayMs, 5);

                for (int i = 0; i < bar_count - visible; i++)
                    bars[i].Height = 0;

                for (int i = 0; i < visible; i++)
                {
                    double onewayMs = rttSamplesMs[firstSample + i] / 2;
                    float height = (float) Math.Max(1.5, onewayMs / scale * max_bar_height);
                    bars[bar_count - visible + i].Height = height;
                    bars[bar_count - visible + i].Y = max_bar_height - height;
                    bars[bar_count - visible + i].Colour = colourFor(onewayMs);
                }
            }

            private Color4 colourFor(double onewayMs) =>
                onewayMs < 60 ? colours.Lime0 : onewayMs < 120 ? colours.Orange2 : colours.Red;
        }
    }
}