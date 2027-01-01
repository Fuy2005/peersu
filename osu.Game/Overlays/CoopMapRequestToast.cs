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
    /// Sender-side panel for a free-mode map request. Status stays beside the message, with Cancel below it.
    /// </summary>
    public partial class CoopMapRequestToast : Container
    {
        private enum ToastState
        {
            Hidden,
            Pending,
            Result,
        }

        private readonly SteamP2PSession session;

        /// <summary>
        /// Delay before the "Connected" notice may show. A map request from the peer typically lands within
        /// ~100 ms of the connection (senders fire it straight after connecting), so showing the compact
        /// panel immediately would flash the old-style pill in front of the new recipient card for that
        /// moment — wait briefly instead; an incoming request cancels the pending notice outright.
        /// </summary>
        private const int connected_notice_delay_ms = 700;

        private OsuSpriteText statusText;
        private SpriteIcon resultIcon;
        private Container spinner;
        private SpriteIcon spinnerIcon;
        private DangerousRoundedButton cancelButton;
        private ScheduledDelegate autoHideTask;
        private bool connectedNoticePending;
        private int connectedNoticeGeneration;
        private bool disposed;
        private ToastState state = ToastState.Hidden;

        public CoopMapRequestToast(SteamP2PSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));

            AutoSizeAxes = Axes.Both;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Child = new Container
            {
                AutoSizeAxes = Axes.Both,
                CornerRadius = 8,
                Masking = true,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(48, 48, 54, 248),
                    },
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 5),
                        Padding = new MarginPadding(8),
                        Children = new Drawable[]
                        {
                            new FillFlowContainer
                            {
                                AutoSizeAxes = Axes.Both,
                                Direction = FillDirection.Horizontal,
                                Spacing = new Vector2(7, 0),
                                Children = new Drawable[]
                                {
                                    statusText = new OsuSpriteText
                                    {
                                        Text = "Map request sent",
                                        Font = new FontUsage("trebuchetms", 14, "Bold"),
                                        Colour = Color4.White,
                                    },
                                    new Container
                                    {
                                        Size = new Vector2(16),
                                        Children = new Drawable[]
                                        {
                                            spinner = new Container
                                            {
                                                RelativeSizeAxes = Axes.Both,
                                                Child = spinnerIcon = new SpriteIcon
                                                {
                                                    Anchor = Anchor.Centre,
                                                    Origin = Anchor.Centre,
                                                    Size = new Vector2(16),
                                                    Icon = FontAwesome.Solid.CircleNotch,
                                                    Colour = Color4.White,
                                                },
                                            },
                                            resultIcon = new SpriteIcon
                                            {
                                                Anchor = Anchor.Centre,
                                                Origin = Anchor.Centre,
                                                Size = new Vector2(16),
                                                Alpha = 0,
                                            },
                                        },
                                    },
                                },
                            },
                            cancelButton = new DangerousRoundedButton
                            {
                                Text = "Cancel",
                                Width = 82,
                                Height = 28,
                                Action = onCancelClicked,
                            },
                        },
                    },
                },
            };

            session.MapRequestSent += onMapRequestSent;
            session.MapRequestAccepted += onMapRequestAccepted;
            session.MapRequestDenied += onMapRequestDenied;
            session.MapRequestTimedOut += onMapRequestTimedOut;
            session.MapRequestReceived += onMapRequestReceived;
            session.PeerConnectionLost += onPeerConnectionLost;
            session.PeerConnected += onPeerConnected;
        }

        protected override void Update()
        {
            base.Update();

            if (state == ToastState.Pending)
                spinnerIcon.Rotation += (float)(Clock.ElapsedFrameTime * 0.4);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            disposed = true;
            autoHideTask?.Cancel();
            CancelPendingConnectedNotice();
            session.MapRequestSent -= onMapRequestSent;
            session.MapRequestAccepted -= onMapRequestAccepted;
            session.MapRequestDenied -= onMapRequestDenied;
            session.MapRequestTimedOut -= onMapRequestTimedOut;
            session.MapRequestReceived -= onMapRequestReceived;
            session.PeerConnectionLost -= onPeerConnectionLost;
            session.PeerConnected -= onPeerConnected;
        }

        // Session events fire on the update thread; invoke directly so transforms can show this hidden panel.
        private void onMapRequestSent() => ShowPending();

        private void onMapRequestAccepted() => ShowResult(true);

        private void onMapRequestDenied() => ShowResult(false);

        private void onMapRequestTimedOut() => ShowCompactNotice("Request timed out", 1500);

        // Disconnect safety net: the connection dropped (or this side left) — overwrite whatever request
        // UI is showing with a compact "Peer disconnected"/"Disconnected" notice held for 3 s.
        private void onPeerConnectionLost(bool isLocal) => ShowCompactNotice(isLocal ? "Disconnected" : "Peer disconnected", 3000);

        // Connection safety net: the peer connected — same compact slot, green check mark, held for 3 s.
        // Debounced (see connected_notice_delay_ms): a map request landing right behind the connection
        // cancels the pending notice so the recipient card owns the slot with no old-panel flash.
        private void onPeerConnected()
        {
            CancelPendingConnectedNotice();

            int generation = ++connectedNoticeGeneration;
            connectedNoticePending = true;

            // Use the session update scheduler rather than this drawable's Scheduler: while Alpha == 0
            // (hidden), osu!framework skips updating this drawable, so Scheduler.AddDelayed never fires.
            session.ScheduleDelayed(() =>
            {
                if (disposed || !connectedNoticePending || generation != connectedNoticeGeneration)
                    return;

                connectedNoticePending = false;

                if (session.MapRequestActive || session.IncomingMapRequestPending)
                {
                    // a request UI owns this slot — never stack the compact notice on top of it
                    Logger.Log("Peersu!: connected notice skipped — a map request is already active.", level: LogLevel.Verbose);
                    return;
                }

                ShowCompactNotice("Connected", 3000, FontAwesome.Solid.Check, Color4.LawnGreen);
            }, connected_notice_delay_ms);
        }

        /// <summary>
        /// The recipient's big prompt owns this screen slot: when a map request arrives while the compact
        /// "Connected" notice is still waiting to show — or already showing — clear it instantly so the
        /// old-style panel never flashes in front of (or reappears after) the new card. Session events fire
        /// on the update thread; transforms are applied this frame.
        /// </summary>
        private void onMapRequestReceived(CoopMapRequestInfo info)
        {
            if (connectedNoticePending)
            {
                CancelPendingConnectedNotice();
                Logger.Log("Peersu!: debounced connected notice cancelled by incoming map request — recipient card takes the slot with no compact flash.", level: LogLevel.Verbose);
            }

            if (state != ToastState.Result)
                return;

            Logger.Log("Peersu!: compact notice cleared by incoming map request — recipient prompt takes over the slot.", level: LogLevel.Verbose);
            autoHideTask?.Cancel();
            autoHideTask = null;
            state = ToastState.Hidden;
            this.ClearTransforms();
            Alpha = 0;
            X = Width;
        }

        private void CancelPendingConnectedNotice()
        {
            connectedNoticePending = false;
            connectedNoticeGeneration++;
        }

        private void onCancelClicked()
        {
            session.CancelMapRequest();
            HideToast();
        }

        private void ShowPending()
        {
            CancelPendingConnectedNotice();
            autoHideTask?.Cancel();
            autoHideTask = null;

            // When a compact notice is already showing (e.g. the "Connected" check), switch content in
            // place — the old unconditional teleport-off-screen + re-entrance yanked the visible pill away
            // and slid it back, reading as a flash of stale content before the pending state settled.
            bool wasHidden = state == ToastState.Hidden;

            state = ToastState.Pending;
            resultIcon.Alpha = 0;
            spinner.Alpha = 1;
            cancelButton.Alpha = 1;
            statusText.Text = "Map request sent";
            cancelButton.Width = statusText.DrawWidth + 23;

            if (wasHidden)
                this.MoveToX(Width, 0)
                    .FadeIn(200, Easing.Out)
                    .MoveToX(0, 350, Easing.Out);

            Logger.Log("Peersu!: sender map-request panel shown.", level: LogLevel.Verbose);
        }

        private void ShowResult(bool accepted)
        {
            state = ToastState.Result;
            spinner.Alpha = 0;
            cancelButton.Alpha = 0;
            resultIcon.Icon = accepted ? FontAwesome.Solid.Check : FontAwesome.Solid.Times;
            resultIcon.Colour = accepted ? Color4.LawnGreen : Color4.OrangeRed;
            resultIcon.Alpha = 1;

            autoHideTask?.Cancel();
            autoHideTask = Scheduler.AddDelayed(() =>
            {
                if (state == ToastState.Result)
                    HideToast();
            }, 1000);
        }

        /// <summary>
        /// Compact notice display shared by the timeout rule, the disconnect safety net and the connect
        /// notice: an icon beside a short message, held for holdMs while the session still counts any
        /// request as active. When this side's panel was hidden (the receiver's request UI is the big
        /// overlay) it slides in from the right edge and rests at exactly the sender panel's coordinates —
        /// the old entrance faded the panel in while parked off-screen, so the receiver never saw it
        /// properly; when already showing (sender) it just switches content in place.
        /// </summary>
        private void ShowCompactNotice(string text, int holdMs, IconUsage? icon = null, Color4? colour = null)
        {
            // any higher-priority notice (timeout/disconnect) supersedes a still-debounced "Connected"
            CancelPendingConnectedNotice();

            bool wasHidden = state == ToastState.Hidden;

            autoHideTask?.Cancel();
            state = ToastState.Result;
            spinner.Alpha = 0;
            cancelButton.Alpha = 0;
            resultIcon.Icon = icon ?? FontAwesome.Solid.Exclamation;
            resultIcon.Colour = colour ?? Color4.Orange;
            resultIcon.Alpha = 1;
            statusText.Text = text;
            cancelButton.Width = statusText.DrawWidth + 23;

            // same entrance as ShowPending: teleport off-screen, fade in while sliding to the resting X=0
            // anchor — identical final coordinates on both players.
            if (wasHidden)
                this.MoveToX(Width, 0).FadeIn(150, Easing.Out).MoveToX(0, 300, Easing.Out);

            autoHideTask = Scheduler.AddDelayed(() =>
            {
                if (state == ToastState.Result)
                    HideToast();
            }, holdMs);
        }

        private void HideToast()
        {
            state = ToastState.Hidden;
            autoHideTask?.Cancel();
            this.MoveToX(Width, 350, Easing.Out)
                .FadeOut(200, Easing.Out);
        }
    }
}