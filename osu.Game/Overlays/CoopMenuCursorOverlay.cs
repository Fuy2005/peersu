// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence information.

#nullable disable

using System;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Input;
using osu.Framework.Utils;
using osu.Game.Configuration;
using osu.Game.Online.Steam;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Displays the peer's menu cursor as a <c>peer-cursor.png</c> sprite at the vanilla
    /// <c>MenuCursorContainer</c> on-screen size (<see cref="peer_cursor_scale"/>) while a co-op session
    /// is live and gameplay is not running (main menu / song select). The local cursor position and
    /// left-button press state are streamed to the peer via <see cref="CoopInputSync.SendMenuCursor"/> at
    /// up to 240 Hz while moving, with a 250 ms keep-alive while stationary and immediate sends on press edges;
    /// each received position is followed directly, with damping only during packet gaps. On the peer's press edge a masked
    /// inner-only silhouette (<c>peer-cursor-inner.png</c>, yellow outline removed) fades the green arrow
    /// body and dot to blue <c>Color4(0.35f, 0.75f, 1f, 1f)</c> while the yellow outline stays pure
    /// yellow, fading back on release, with a quiet, slightly pitched-up cursor-tap sample (colour-only
    /// click feedback — no scale animation). Purely cosmetic — it never intercepts pointer input.
    /// <para>
    /// Hidden for the whole co-op gameplay round (paused included): during a round the peer's real cursor
    /// is already visible on the frozen gameplay screen via <c>CoopInputBridge</c>, which streams it in
    /// gamefield space (aspect-ratio independent). The normalised 0..1 wire format used here is only
    /// valid outside gameplay, where no shared playfield exists — showing it during a round would place
    /// the ghost at a window-relative position that drifts on peers with a different window aspect ratio.
    /// </para>
    /// <para>
    /// Visibility is controlled by <see cref="OsuSetting.PeersuShowPeerMenuCursor"/> ("Show peer menu cursor"
    /// in the Peersu! settings section): when disabled the ghost is hidden and its click sound suppressed,
    /// but local cursor streaming continues — each peer's display is governed by their own setting.
    /// </para>
    /// </summary>
    public partial class CoopMenuCursorOverlay : Container
    {
        /// <summary>Minimum spacing between position sends while the cursor is moving (240 Hz).</summary>
        private const double send_interval = 1000.0 / 240;

        /// <summary>Keep-alive send interval while the cursor is stationary.</summary>
        private const double keepalive_interval = 250;

        /// <summary>Damping applied while tracking the peer's last known position.</summary>
        private const float damp_value = 40;

        /// <summary>Colour-only click feedback (no scale): tint the ghost on press, fade back on release.</summary>
        private const float click_colour_fade_in = 60;
        private const float click_colour_fade_out = 150;

        /// <summary>Matches the vanilla <c>MenuCursorContainer</c> cursor on-screen size (base_scale 0.15).</summary>
        private const float peer_cursor_scale = 0.15f;

        private static readonly Color4 press_colour = new Color4(0.35f, 0.75f, 1f, 1f);

        /// <summary>Quiet, slightly pitched-up variant of the vanilla UI/cursor-tap sample.</summary>
        private const float tap_volume = 0.20f;
        private const double tap_frequency = 1.18;

        private readonly CoopInputSync inputSync;
        private readonly CoopGameplaySync gameplaySync;

        private Container cursorContainer;
        private Sprite cursorSprite;
        private Sprite tintSprite;
        private Sample tapSample;
        private Bindable<bool> showPeerCursor;

        private InputManager input;

        // Latest position + press state received from the peer (normalised 0..1). Incoming events are raised
        // on the update thread (see CoopInputSync), so plain fields are safe here.
        private float incomingX;
        private float incomingY;
        private bool incomingPressed;
        private bool hasIncoming;
        private bool hasNewIncoming;

        // Current damped ghost position (normalised 0..1; -1 until the first position snaps).
        private float ghostX = -1;
        private float ghostY = -1;

        private float lastSentX = float.NaN;
        private float lastSentY = float.NaN;
        private bool lastSentPressed;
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
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config, TextureStore textures, AudioManager audio)
        {
            showPeerCursor = config.GetBindable<bool>(OsuSetting.PeersuShowPeerMenuCursor);
            tapSample = audio.Samples.Get(@"UI/cursor-tap");

            cursorContainer = new Container
            {
                Scale = new Vector2(peer_cursor_scale),
                Anchor = Anchor.TopLeft,
                Origin = Anchor.TopLeft,
                Alpha = 0,
                Children = new Drawable[]
                {
                    cursorSprite = new Sprite
                    {
                        Texture = textures.Get(@"Cursor/peer-cursor"),
                        Anchor = Anchor.TopLeft,
                        Origin = Anchor.TopLeft,
                    },
                    // Masked inner-only silhouette (yellow outline removed): on press this fades in over
                    // the green arrow body/dot, tinting them blue while the yellow outline stays untouched.
                    tintSprite = new Sprite
                    {
                        Texture = textures.Get(@"Cursor/peer-cursor-inner"),
                        Anchor = Anchor.TopLeft,
                        Origin = Anchor.TopLeft,
                        Colour = press_colour,
                        Alpha = 0,
                    },
                },
            };

            AddInternal(cursorContainer);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            input = GetContainingInputManager();
        }

        protected override void Update()
        {
            base.Update();

            bool sessionVisible = gameplaySync.IsCoopSessionActive && !gameplaySync.IsActive;

            // Local streaming is independent of local display: the peer's own setting governs their ghost.
            if (sessionVisible)
                sendLocalCursor();

            if (!sessionVisible || !showPeerCursor.Value)
            {
                hideGhost(resetTracking: true);
                return;
            }

            if (!hasIncoming)
            {
                hideGhost(resetTracking: false);
                return;
            }

            if (ghostX < 0)
            {
                // First position after (re)showing — snap directly to it.
                ghostX = incomingX;
                ghostY = incomingY;
            }
            else if (hasNewIncoming)
            {
                ghostX = incomingX;
                ghostY = incomingY;
            }
            else
            {
                ghostX = (float)Interpolation.DampContinuously(ghostX, incomingX, damp_value, Time.Elapsed);
                ghostY = (float)Interpolation.DampContinuously(ghostY, incomingY, damp_value, Time.Elapsed);
            }

            hasNewIncoming = false;
            cursorContainer.X = ghostX * DrawWidth;
            cursorContainer.Y = ghostY * DrawHeight;

            if (cursorContainer.Alpha != 1)
                cursorContainer.Alpha = 1;
        }

        /// <summary>
        /// Hides the ghost. When <paramref name="resetTracking"/> is true, also resets the tracked position and
        /// press state so a re-show snaps to the peer's latest state instead of resuming a stale ghost.
        /// </summary>
        private void hideGhost(bool resetTracking)
        {
            if (cursorContainer.Alpha != 0)
                cursorContainer.Alpha = 0;

            if (!resetTracking)
                return;

            hasIncoming = false;
            hasNewIncoming = false;
            ghostX = -1;
            ghostY = -1;
            incomingPressed = false;
            tintSprite.ClearTransforms();
            tintSprite.Alpha = 0;
        }

        /// <summary>
        /// Sends the local cursor's normalised position and left-button press state to the peer, throttled
        /// to 240 Hz while moving and falling back to a keep-alive send every <see cref="keepalive_interval"/>
        /// while stationary. Press edges bypass the throttle so the peer's click feedback is instant.
        /// </summary>
        private void sendLocalCursor()
        {
            if (input == null || input.CurrentState.Mouse == null || DrawWidth <= 0 || DrawHeight <= 0)
                return;

            double now = Time.Current;

            Vector2 localPosition = ToLocalSpace(input.CurrentState.Mouse.Position);

            float normX = Math.Clamp(localPosition.X / DrawWidth, 0f, 1f);
            float normY = Math.Clamp(localPosition.Y / DrawHeight, 0f, 1f);
            bool pressed = input.CurrentState.Mouse.IsPressed(MouseButton.Left);

            bool moved = float.IsNaN(lastSentX) || normX != lastSentX || normY != lastSentY;
            bool pressChanged = pressed != lastSentPressed;

            if (!pressChanged)
            {
                if (!float.IsNaN(lastSentX) && now - lastSendTime < send_interval)
                    return;

                if (!moved && now - lastKeepaliveTime < keepalive_interval)
                    return;
            }

            // The sync object itself refuses to send when no peer is connected.
            inputSync.SendMenuCursor(normX, normY, pressed);

            lastSentX = normX;
            lastSentY = normY;
            lastSentPressed = pressed;
            lastSendTime = now;

            if (moved || pressChanged)
                lastKeepaliveTime = now;
        }

        /// <summary>
        /// Handles an incoming peer cursor packet: stores the position and, on a press-state edge, applies
        /// the colour-only click feedback (tint in on press, fade back out on release) plus the tap sample.
        /// </summary>
        private void peerMenuCursorMoved(float x, float y, bool pressed)
        {
            incomingX = x;
            incomingY = y;
            hasIncoming = true;
            hasNewIncoming = true;

            if (pressed == incomingPressed)
                return;

            incomingPressed = pressed;

            if (!showPeerCursor.Value)
                return;

            if (pressed)
            {
                tintSprite.FadeTo(1f, click_colour_fade_in, Easing.OutQuint);
                playTapSample();
            }
            else
            {
                tintSprite.FadeTo(0f, click_colour_fade_out, Easing.OutQuint);
            }
        }

        private void playTapSample()
        {
            if (tapSample == null)
                return;

            var channel = tapSample.GetChannel();
            channel.Volume.Value = tap_volume;
            channel.Frequency.Value = tap_frequency;
            channel.Play();
        }

        protected override void Dispose(bool isDisposing)
        {
            inputSync.PeerMenuCursorMoved -= peerMenuCursorMoved;

            base.Dispose(isDisposing);
        }
    }
}