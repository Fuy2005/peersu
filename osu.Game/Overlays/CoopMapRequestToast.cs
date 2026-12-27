// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Sender-side transient status toast for a free-mode map request (GOALS.md Part 2):
    /// shows "Map request sent" + a spinner + a Cancel button while pending, then a green ✓
    /// (accepted) or red ✕ (denied) for ~1s before auto-hiding. Automatically hidden while no
    /// co-op map request activity is in flight.
    /// </summary>
    public partial class CoopMapRequestToast : Container
    {
        private const float toast_width = 300;

        private enum ToastState
        {
            Hidden,
            Pending,
            Result,
        }

        private readonly SteamP2PSession session;

        private Container background;
        private Container spinner;
        private OsuSpriteText statusText;
        private RoundedButton cancelButton;

        private ToastState state = ToastState.Hidden;

        public CoopMapRequestToast(SteamP2PSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));

            Width = toast_width;
            AutoSizeAxes = Axes.Y;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Child = background = new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                CornerRadius = 10,
                Masking = true,
                Colour = new Color4(20, 20, 30, 235),
                Child = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(10, 0),
                    Padding = new MarginPadding(12),
                    Children = new Drawable[]
                    {
                        spinner = new Container
                        {
                            Size = new Vector2(18),
                            Child = new Box
                            {
                                Size = new Vector2(18, 4),
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Colour = Color4.White,
                            },
                        },
                        statusText = new OsuSpriteText
                        {
                            Font = new FontUsage("trebuchetms", 14),
                        },
                        cancelButton = new DangerousRoundedButton
                        {
                            Text = "Cancel",
                            Action = () => Schedule(onCancelClicked),
                        },
                    },
                },
            };

            session.MapRequestSent += onMapRequestSent;
            session.MapRequestAccepted += onMapRequestAccepted;
            session.MapRequestDenied += onMapRequestDenied;
            session.MapRequestExpired += onMapRequestExpired;
        }

        protected override void Update()
        {
            base.Update();

            // spin the pending indicator (roughly one turn per 0.9s).
            if (state == ToastState.Pending)
                spinner.Rotation += (float)(Clock.ElapsedFrameTime * 0.4);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            session.MapRequestSent -= onMapRequestSent;
            session.MapRequestAccepted -= onMapRequestAccepted;
            session.MapRequestDenied -= onMapRequestDenied;
            session.MapRequestExpired -= onMapRequestExpired;
        }

        private void onMapRequestSent() => Schedule(ShowPending);

        private void onMapRequestAccepted() => Schedule(() => ShowResult(true));

        private void onMapRequestDenied() => Schedule(() => ShowResult(false));

        // Bugfix (free-mode load deadlock): the peer never answered and the session's outgoing timeout
        // freed the request lock — stop the spinner and show the expired result instead of spinning forever.
        private void onMapRequestExpired() => Schedule(() => ShowResult(false, expired: true));

        private void onCancelClicked()
        {
            session.CancelMapRequest();
            HideToast();
        }

        private void ShowPending()
        {
            state = ToastState.Pending;

            statusText.Text = "Map request sent…";
            statusText.Colour = Color4.White;
            spinner.Alpha = 1;
            cancelButton.Alpha = 1;

            this.FadeIn(200, Easing.Out);
        }

        private void ShowResult(bool accepted, bool expired = false)
        {
            state = ToastState.Result;

            spinner.Alpha = 0;
            cancelButton.Alpha = 0;

            statusText.Text = expired
                ? "✕  Request expired — no response"
                : accepted ? "✓  Request accepted" : "✕  Request declined";
            statusText.Colour = (accepted && !expired) ? Color4.LawnGreen : Color4.OrangeRed;

            this.FadeIn(200, Easing.Out);

            // auto-hide ~1s after the result is shown, but only if no newer state superseded it.
            this.Delay(1000).Schedule(() =>
            {
                if (state == ToastState.Result)
                    HideToast();
            });
        }

        private void HideToast()
        {
            state = ToastState.Hidden;
            this.FadeOut(250, Easing.Out);
        }
    }
}