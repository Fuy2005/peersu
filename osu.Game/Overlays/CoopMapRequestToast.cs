// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Logging;
using osu.Framework.Threading;
using osuTK;
using osuTK.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Sender-side status toast for a free-mode map request (GOALS.md Part 2):
    /// shows "Map request sent" + a spinner + a Cancel button while pending, then a green checkmark
    /// (accepted) or red cross (denied) for ~1s before auto-hiding. Automatically hidden while no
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

        // Bugfix (toast never appeared): Drawable.IsPresent is alpha-based, and UpdateSubTree() skips both
        // Scheduler tasks AND Update() while a drawable is invisible (Alpha <= ~0.0001). This component
        // starts at Alpha = 0, so the original Schedule(ShowPending)-style show paths could never run.
        // Transforms still process while invisible, so session events (which fire on the update thread)
        // invoke Show/Hide directly. autoHideTask tracks the pending result auto-hide so a superseding
        // state can cancel it.
        private ScheduledDelegate autoHideTask;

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
                            // Direct invocation: button actions run on the update thread; Schedule() would be
                            // skipped while this component is invisible (see class comment).
                            Action = onCancelClicked,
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

            // Spin the pending indicator (roughly one turn per 0.9s). Update() only runs while visible,
            // which is fine - the spinner is only shown in that state anyway.
            if (state == ToastState.Pending)
                spinner.Rotation += (float)(Clock.ElapsedFrameTime * 0.4);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            autoHideTask?.Cancel();
            session.MapRequestSent -= onMapRequestSent;
            session.MapRequestAccepted -= onMapRequestAccepted;
            session.MapRequestDenied -= onMapRequestDenied;
            session.MapRequestExpired -= onMapRequestExpired;
        }

        // Direct invocation (not Schedule): session events fire on the update thread, and transforms run
        // even while this component is invisible - see class comment for why Schedule() could never work.
        private void onMapRequestSent() => ShowPending();

        private void onMapRequestAccepted() => ShowResult(true);

        private void onMapRequestDenied() => ShowResult(false);

        // Bugfix (free-mode load deadlock): the peer never answered and the session's outgoing timeout
        // freed the request lock - stop the spinner and show the expired result instead of spinning forever.
        private void onMapRequestExpired() => ShowResult(false, expired: true);

        private void onCancelClicked()
        {
            session.CancelMapRequest();
            HideToast();
        }

        private void ShowPending()
        {
            state = ToastState.Pending;

            statusText.Text = "Map request sent...";
            statusText.Colour = Color4.White;
            spinner.Alpha = 1;
            cancelButton.Alpha = 1;

            this.FadeIn(200, Easing.Out);

            // Verbose (not Important): OsuGame.forwardGeneralLogToNotifications posts every Important-level
            // entry as an on-screen error notification, which would double up over this toast.
            Logger.Log("Peersu!: sender toast is now SHOWING pending state.", level: LogLevel.Verbose);
        }

        private void ShowResult(bool accepted, bool expired = false)
        {
            state = ToastState.Result;

            spinner.Alpha = 0;
            cancelButton.Alpha = 0;

            statusText.Text = expired
                ? "X  Request expired - no response"
                : accepted ? "OK  Request accepted" : "X  Request declined";
            statusText.Colour = (accepted && !expired) ? Color4.LawnGreen : Color4.OrangeRed;

            this.FadeIn(200, Easing.Out);

            // Auto-hide ~1s after the result is shown; a superseding result cancels the pending hide first.
            autoHideTask?.Cancel();
            autoHideTask = Scheduler.AddDelayed(() =>
            {
                if (state == ToastState.Result)
                    HideToast();
            }, 1000);

            Logger.Log($"Peersu!: sender toast is now SHOWING result state ({statusText.Text}).", level: LogLevel.Verbose);
        }

        private void HideToast()
        {
            state = ToastState.Hidden;
            autoHideTask?.Cancel();
            this.FadeOut(250, Easing.Out);
        }
    }
}