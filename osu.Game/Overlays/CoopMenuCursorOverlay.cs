// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence information.

#nullable disable

using System;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input;
using osu.Framework.Utils;
using osu.Game.Online.Steam;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Displays the peer's menu cursor as a ghost dot while a co-op session is live and gameplay is not
    /// running (main menu / song select). The local cursor is streamed to the peer via
    /// <see cref="CoopInputSync.SendMenuCursor"/> at ~60 Hz while moving, with a 250 ms
    /// keep-alive while stationary; incoming positions are damped toward for smooth tracking.
    /// Purely cosmetic — it never intercepts pointer input.
    /// <para>
    /// Hidden for the whole co-op gameplay round (paused included): during a round the peer's real cursor
    /// is already visible on the frozen gameplay screen via <c>CoopInputBridge</c>, which streams it in
    /// gamefield space (aspect-ratio independent). The normalised 0..1 wire format used here is only
    /// valid outside gameplay, where no shared playfield exists — showing it during a round would place
    /// the ghost at a window-relative position that drifts on peers with a different window aspect ratio.
    /// </para>
    /// </summary>
    public partial class CoopMenuCursorOverlay : Container
    {
        /// <summary>Minimum spacing between position sends while the cursor is moving (~60 Hz).</summary>
        private const double send_interval = 16;

        /// <summary>Keep-alive send interval while the cursor is stationary.</summary>
        private const double keepalive_interval = 250;

        /// <summary>Normalised movement below this threshold does not trigger an immediate send.</summary>
        private const float move_threshold = 0.0005f;

        /// <summary>Damping applied while tracking the peer's last known position.</summary>
        private const float damp_value = 40;

        private const float fill_size = 22f;
        private const float outline_size = 30f;

        private static readonly Color4 fill_colour = new Color4(0.35f, 1f, 0.45f, 0.95f);
        private static readonly Color4 outline_colour = new Color4(1f, 0.9f, 0.25f, 0.9f);

        private readonly CoopInputSync inputSync;
        private readonly CoopGameplaySync gameplaySync;

        private readonly Circle outline;
        private readonly Circle fill;

        private InputManager input;

        // Latest position received from the peer (normalised 0..1). Incoming events are raised on the
        // update thread (see CoopInputSync), so plain fields are safe here.
        private float incomingX;
        private float incomingY;
        private bool hasIncoming;

        // Current damped ghost position (normalised 0..1; -1 until the first position snaps).
        private float ghostX = -1;
        private float ghostY = -1;

        private float lastSentX = float.NaN;
        private float lastSentY = float.NaN;
        private double lastSendTime;
        private double lastKeepaliveTime;

        public CoopMenuCursorOverlay(CoopInputSync inputSync, CoopGameplaySync gameplaySync)
        {
            ArgumentNullException.ThrowIfNull(inputSync);
            ArgumentNullException.ThrowIfNull(gameplaySync);

            this.inputSync = inputSync;
            this.gameplaySync = gameplaySync;

            RelativeSizeAxes = Axes.Both;

            inputSync.PeerMenuCursorMoved += peerMenuCursorMoved;

            Add(outline = new Circle
            {
                Size = new Vector2(outline_size),
                Colour = outline_colour,
                Alpha = 0,
            });

            Add(fill = new Circle
            {
                Size = new Vector2(fill_size),
                Colour = fill_colour,
                Alpha = 0,
            });
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            input = GetContainingInputManager();
        }

        protected override void Update()
        {
            base.Update();

            // Hidden for the whole co-op round (paused included): the bridge streams the peer's real
            // cursor in gamefield space during a round, and the normalised 0..1 format below is only
            // aspect-ratio-independent outside gameplay — see the class remarks.
            bool shouldShow = gameplaySync.IsCoopSessionActive && !gameplaySync.IsActive;

            if (!shouldShow)
            {
                if (fill.Alpha != 0)
                {
                    fill.Alpha = 0;
                    outline.Alpha = 0;
                }

                // Reset so the next incoming position snaps instead of damping from a stale location.
                hasIncoming = false;
                ghostX = -1;
                ghostY = -1;
                return;
            }

            sendLocalCursor();

            if (!hasIncoming)
            {
                fill.Alpha = 0;
                outline.Alpha = 0;
                return;
            }

            if (ghostX < 0)
            {
                // First position of this session — snap directly to it.
                ghostX = incomingX;
                ghostY = incomingY;
            }
            else
            {
                ghostX = (float)Interpolation.DampContinuously(ghostX, incomingX, damp_value, Time.Elapsed);
                ghostY = (float)Interpolation.DampContinuously(ghostY, incomingY, damp_value, Time.Elapsed);
            }

            float centreX = ghostX * DrawWidth;
            float centreY = ghostY * DrawHeight;

            fill.X = centreX - fill_size / 2;
            fill.Y = centreY - fill_size / 2;
            outline.X = centreX - outline_size / 2;
            outline.Y = centreY - outline_size / 2;
            fill.Alpha = 1;
            outline.Alpha = 1;
        }

        /// <summary>
        /// Sends the local cursor's normalised position to the peer, throttled to ~60 Hz while moving
        /// and falling back to a keep-alive send every <see cref="keepalive_interval"/> while stationary.
        /// </summary>
        private void sendLocalCursor()
        {
            if (input == null || DrawWidth <= 0 || DrawHeight <= 0)
                return;

            double now = Time.Current;

            if (now - lastSendTime < send_interval)
                return;

            if (input.CurrentState.Mouse == null)
                return;

            Vector2 localPosition = ToLocalSpace(input.CurrentState.Mouse.Position);

            float normX = Math.Clamp(localPosition.X / DrawWidth, 0f, 1f);
            float normY = Math.Clamp(localPosition.Y / DrawHeight, 0f, 1f);

            bool moved = float.IsNaN(lastSentX)
                         || Math.Abs(normX - lastSentX) > move_threshold
                         || Math.Abs(normY - lastSentY) > move_threshold;

            if (!moved && now - lastKeepaliveTime < keepalive_interval)
                return;

            // The sync object itself refuses to send when no peer is connected.
            inputSync.SendMenuCursor(normX, normY);

            lastSentX = normX;
            lastSentY = normY;
            lastSendTime = now;
            lastKeepaliveTime = now;
        }

        private void peerMenuCursorMoved(float x, float y)
        {
            incomingX = x;
            incomingY = y;
            hasIncoming = true;
        }

        /// <summary>
        /// The ghost cursor is purely cosmetic — it must never intercept pointer input.
        /// </summary>
        public override bool ReceivePositionalInputAt(Vector2 screenSpacePos) => false;

        protected override void Dispose(bool isDisposing)
        {
            inputSync.PeerMenuCursorMoved -= peerMenuCursorMoved;

            base.Dispose(isDisposing);
        }
    }
}