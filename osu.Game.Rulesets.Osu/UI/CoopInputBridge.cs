// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Input.StateChanges;
using osu.Game.Online.Steam;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.Objects.Drawables;
using osu.Game.Rulesets.UI;
using osuTK;

namespace osu.Game.Rulesets.Osu.UI
{
    /// <summary>
    /// Bridges local gameplay input to a co-op peer and applies the peer's input to the local playfield.
    /// </summary>
    /// <remarks>
    /// Strict role separation: the Aim-role peer streams only cursor positions, the Tap-role peer streams
    /// only tap press/release edges, and both clients apply the peer's stream locally. Coordinates travel in
    /// gamefield space (the canonical hitobject space — the same space replays are recorded in), which is
    /// resolution-independent and maps 1:1 across the two clients.
    /// <para>
    /// Remote cursor positions are applied via <see cref="MousePositionAbsoluteInput"/> before queued taps are
    /// triggered, mirroring the ordering the touch input mapper uses ("update position, then trigger the
    /// action"), so receptors judge taps against fresh hover state. Physical mouse movement is gated off while
    /// holding the Tap role so the local mouse cannot fight the peer's injected cursor, and local tap inputs
    /// (mouse clicks / tap keys) are gated off while holding the Aim role so only the Tap peer's clicks hit.
    /// </para>
    /// <para>
    /// The bridge never interferes while a replay/spectator playback owns the input state, and never while no
    /// co-op session is connected.
    /// </para>
    /// </remarks>
    public partial class CoopInputBridge : Component
    {
        /// <summary>
        /// Resend the last cursor position after this much idle time so a dropped (unreliable) cursor packet
        /// cannot leave the peer's cursor stale until the local mouse moves again.
        /// </summary>
        private const double cursor_keepalive_interval_ms = 250;

        /// <summary>
        /// Cap on queued remote taps within one frame. Human double-clicks are ~10/s; anything past this is
        /// abnormal and dropped rather than allowed to grow unbounded.
        /// </summary>
        private const int max_queued_remote_taps = 64;

        private readonly OsuInputManager inputManager;
        private readonly OsuPlayfield playfield;
        private readonly CoopInputSync inputSync;
        private readonly CoopGameplaySync gameplaySync;
        private readonly IFrameStableClock gameplayClock;

        // Remote state received from the peer (events fire on the update thread, possibly between update ticks).
        private bool hasPendingRemoteCursor;
        private Vector2 pendingRemoteCursor;
        private readonly Queue<(int actionCode, bool pressed)> pendingRemoteTaps = new();

        // Local capture state.
        private Vector2? lastSentCursor;
        private double lastCursorSendTime = double.NegativeInfinity;
        private readonly List<OsuAction> lastSentPressedActions = new();
        private bool? lastTapSenderState;
        private bool cursorGateOverridden;
        private bool tapGateOverridden;

        // Local hit prediction state (TapBias Aim role): objects already auto-judged locally, plus the
        // pending release of a predicted press (held briefly, then released in Update()).
        private readonly HashSet<OsuHitObject> predictedHitObjects = new();
        private bool pendingPredictedRelease;
        private double pendingPredictedReleaseTime;

        public CoopInputBridge(OsuInputManager inputManager, OsuPlayfield playfield, CoopInputSync inputSync, CoopGameplaySync gameplaySync, IFrameStableClock gameplayClock)
        {
            this.inputManager = inputManager;
            this.playfield = playfield;
            this.inputSync = inputSync;
            this.gameplaySync = gameplaySync;
            this.gameplayClock = gameplayClock;

            inputSync.PeerCursorMoved += onPeerCursorMoved;
            inputSync.PeerTap += onPeerTap;
            inputSync.PeerInputState += onPeerInputState;
        }

        protected override void Update()
        {
            base.Update();

            // Replay/spectator playback and inactive sessions must not touch input state at all.
            if (inputManager.ReplayInputHandler != null || !inputSync.IsActive)
            {
                clearQueuedRemoteInput();
                restoreCursorGate();
                restoreTapGate();
                drainPendingPredictedPress();
                return;
            }

            applyRoleGating();
            applyRemoteInput();
            captureLocalInput();
            updateLocalHitPrediction();
        }

        protected override void Dispose(bool isDisposing)
        {
            inputSync.PeerCursorMoved -= onPeerCursorMoved;
            inputSync.PeerTap -= onPeerTap;
            inputSync.PeerInputState -= onPeerInputState;

            // Peersu!: restoring the role gates touches the Realm-backed key binding store
            // (AllowUserTapInputs → ReloadMappings), which must only run on the update thread. When
            // gameplay is exited this bridge can be disposed on a background disposal queue, so the
            // gates are only restored here when actually on the update thread — otherwise the input
            // manager is being torn down together with us and there are no live gates left to restore.
            if (ThreadSafety.IsUpdateThread)
            {
                restoreCursorGate();
                restoreTapGate();
            }

            base.Dispose(isDisposing);
        }

        #region role gating

        /// <summary>
        /// Role gating, both directions. While holding the Tap role the peer's injected cursor is authoritative,
        /// so local physical mouse movement is gated off (<see cref="OsuInputManager.AllowUserCursorMovement"/>).
        /// While holding the Aim role the local mouse stays free to drive the cursor, but local tap inputs are
        /// gated off (<see cref="OsuInputManager.AllowUserTapInputs"/>) so only the Tap peer's clicks hit circles.
        /// Both gates only affect raw local input — remote injection (<see cref="MousePositionAbsoluteInput"/>
        /// and <c>TriggerPressed</c>) bypasses them, which is what lets each client display and judge the peer's input.
        /// </summary>
        private void applyRoleGating()
        {
            if (inputSync.IsCursorSender)
            {
                // Aim role: the local mouse must be free to drive the cursor, but the local player must not tap.
                restoreCursorGate();

                if (!tapGateOverridden)
                {
                    inputManager.AllowUserTapInputs = false;
                    tapGateOverridden = true;
                }

                return;
            }

            // Tap role: the peer's injected cursor is authoritative, so block local physical mouse movement.
            // Programmatic injection (MousePositionAbsoluteInput) is unaffected by the gate.
            if (!cursorGateOverridden)
            {
                inputManager.AllowUserCursorMovement = false;
                cursorGateOverridden = true;
            }

            // Local taps are exactly the Tap role's job — clear any stale Aim-role gate.
            restoreTapGate();
        }

        private void restoreCursorGate()
        {
            if (cursorGateOverridden)
            {
                inputManager.AllowUserCursorMovement = true;
                cursorGateOverridden = false;
            }
        }

        private void restoreTapGate()
        {
            if (tapGateOverridden)
            {
                inputManager.AllowUserTapInputs = true;
                tapGateOverridden = false;
            }
        }

        #endregion

        #region remote input application

        private void applyRemoteInput()
        {
            // Cursor first: tap judging (receptor IsHovered) must see the latest peer cursor position.
            if (hasPendingRemoteCursor)
            {
                var screenSpacePosition = playfield.GamefieldToScreenSpace(pendingRemoteCursor);

                new MousePositionAbsoluteInput { Position = screenSpacePosition }.Apply(inputManager.CurrentState, inputManager);

                hasPendingRemoteCursor = false;
            }

            while (pendingRemoteTaps.Count > 0)
            {
                var (actionCode, pressed) = pendingRemoteTaps.Dequeue();

                if (!isKnownActionCode(actionCode))
                    continue;

                if (pressed)
                    inputManager.KeyBindingContainer.TriggerPressed(toOsuAction(actionCode));
                else
                    inputManager.KeyBindingContainer.TriggerReleased(toOsuAction(actionCode));
            }
        }

        private void onPeerCursorMoved(Vector2 gamefieldPosition)
        {
            pendingRemoteCursor = gamefieldPosition;
            hasPendingRemoteCursor = true;
        }

        private void onPeerTap(int actionCode, bool pressed)
        {
            if (pendingRemoteTaps.Count >= max_queued_remote_taps)
                return;

            pendingRemoteTaps.Enqueue((actionCode, pressed));
        }

        private void onPeerInputState(Vector2? gamefieldPosition, IReadOnlyList<int> pressedActionCodes)
        {
            if (gamefieldPosition.HasValue)
            {
                pendingRemoteCursor = gamefieldPosition.Value;
                hasPendingRemoteCursor = true;
            }

            foreach (var actionCode in pressedActionCodes)
            {
                if (pendingRemoteTaps.Count >= max_queued_remote_taps)
                    return;

                pendingRemoteTaps.Enqueue((actionCode, true));
            }
        }

        private void clearQueuedRemoteInput()
        {
            hasPendingRemoteCursor = false;
            pendingRemoteTaps.Clear();

            lastSentCursor = null;
            lastCursorSendTime = double.NegativeInfinity;
            lastSentPressedActions.Clear();
            lastTapSenderState = null;
        }

        #endregion

        #region local input capture

        private void captureLocalInput()
        {
            if (inputSync.IsCursorSender)
                captureCursor();

            captureTaps();
        }

        private void captureCursor()
        {
            var mouseState = inputManager.CurrentState.Mouse;

            if (!mouseState.IsPositionValid)
                return;

            var position = mouseState.Position;

            if (float.IsNaN(position.X) || float.IsInfinity(position.X) ||
                float.IsNaN(position.Y) || float.IsInfinity(position.Y))
                return;

            var gamefieldPosition = playfield.ScreenSpaceToGamefield(position);

            bool moved = !lastSentCursor.HasValue || lastSentCursor.Value != gamefieldPosition;
            bool keepaliveDue = lastSentCursor.HasValue
                                && Time.Current - lastCursorSendTime >= cursor_keepalive_interval_ms;

            if (!moved && !keepaliveDue)
                return;

            if (inputSync.SendCursorMove(gamefieldPosition))
            {
                lastSentCursor = gamefieldPosition;
                lastCursorSendTime = Time.Current;
            }
        }

        private void captureTaps()
        {
            bool isTapSender = inputSync.IsTapSender;

            if (isTapSender)
            {
                var currentPressed = inputManager.PressedActions.Where(isGameplayAction).ToList();

                if (lastTapSenderState != true)
                {
                    // Just entered the Tap role (or capture state was reset): adopt the currently held actions
                    // as the baseline so peer-injected presses are not echoed back to the peer.
                    lastSentPressedActions.Clear();
                    lastSentPressedActions.AddRange(currentPressed);
                }
                else
                {
                    foreach (var action in currentPressed.Except(lastSentPressedActions))
                        inputSync.SendTap(toActionCode(action), true);

                    foreach (var action in lastSentPressedActions.Except(currentPressed))
                        inputSync.SendTap(toActionCode(action), false);
                }

                lastSentPressedActions.Clear();
                lastSentPressedActions.AddRange(currentPressed);
            }
            else if (lastTapSenderState == true && lastSentPressedActions.Count > 0)
            {
                // Left the Tap role with buttons still held: release them remotely so the peer does not keep
                // a stuck press state.
                foreach (var action in lastSentPressedActions)
                    inputSync.SendTap(toActionCode(action), false);

                lastSentPressedActions.Clear();
            }

            lastTapSenderState = isTapSender;
        }

        #endregion

        #region local hit prediction (TapBias)

        /// <summary>
        /// How early before an object's start time a predicted hit may fire (mirrors OsuModRelax's leniency).
        /// </summary>
        private const double prediction_leniency_ms = 12;

        /// <summary>
        /// How long a predicted press is held before releasing. A same-frame press + release is a no-op in the
        /// input pipeline (the net state change is zero), so predicted taps hold briefly, then release.
        /// </summary>
        private const double predicted_hold_ms = 25;

        /// <summary>
        /// Peersu! Part 5: invisible Relax-style hit prediction for the Aim role in TapBias. The Aimer's own
        /// taps are gated off, so their cursor auto-judges objects it hovers over on beat — giving zero-latency
        /// local hit feedback while the Tapper stays the authoritative player. Predicted hits run through the
        /// normal judgement pipeline (the Tapper's authoritative judgments correct them via the co-op sync) and
        /// are never sent over the wire (only the Tap role captures taps).
        /// </summary>
        private void updateLocalHitPrediction()
        {
            bool active = gameplaySync != null && gameplaySync.ShouldPredictLocalHits
                          && gameplayClock != null && !gameplayClock.IsPaused.Value && !gameplayClock.IsRewinding;

            if (!active)
            {
                // Prediction stopped (session ended, paused, rewinding): drain any pending press so the
                // injected button can never stay stuck down.
                drainPendingPredictedPress();
                return;
            }

            double time = playfield.Clock.CurrentTime;

            if (pendingPredictedRelease && time >= pendingPredictedReleaseTime)
            {
                inputManager.KeyBindingContainer.TriggerReleased(OsuAction.LeftButton);
                pendingPredictedRelease = false;
            }

            foreach (var drawable in playfield.HitObjectContainer.AliveObjects.OfType<DrawableOsuHitObject>())
            {
                // AliveObjects is time-ordered: nothing later than this can be within the leniency window yet.
                if (time < drawable.HitObject.StartTime - prediction_leniency_ms)
                    break;

                if (drawable.IsHit)
                    continue;

                switch (drawable)
                {
                    case DrawableHitCircle circle:
                        triggerPredictedHit(circle, time);
                        break;

                    case DrawableSlider slider when !slider.HeadCircle.IsHit:
                        triggerPredictedHit(slider.HeadCircle, time);
                        break;
                }
            }
        }

        private void triggerPredictedHit(DrawableHitCircle drawable, double time)
        {
            if (!drawable.HitArea.IsHovered)
                return;

            // Only fire while the object is actually inside its hit window (relax leniency is baked into CanBeHit).
            if (drawable.HitObject.HitWindows == null || !drawable.HitObject.HitWindows.CanBeHit(time - drawable.HitObject.StartTime))
                return;

            // Dedup: a press is judged over the following frames, during which the object stays un-hit —
            // re-triggering every frame would queue multiple judgements on the same object.
            if (!predictedHitObjects.Add(drawable.HitObject))
                return;

            inputManager.KeyBindingContainer.TriggerPressed(OsuAction.LeftButton);
            pendingPredictedRelease = true;
            pendingPredictedReleaseTime = time + predicted_hold_ms;
        }

        private void drainPendingPredictedPress()
        {
            if (pendingPredictedRelease)
            {
                inputManager.KeyBindingContainer.TriggerReleased(OsuAction.LeftButton);
                pendingPredictedRelease = false;
            }
        }

        #endregion

        #region action code mapping

        private static bool isGameplayAction(OsuAction action)
            => action is OsuAction.LeftButton or OsuAction.RightButton or OsuAction.Smoke;

        private static bool isKnownActionCode(int actionCode)
            => actionCode == CoopProtocol.ACTION_LEFT_BUTTON
            || actionCode == CoopProtocol.ACTION_RIGHT_BUTTON
            || actionCode == CoopProtocol.ACTION_SMOKE;

        private static int toActionCode(OsuAction action) => action switch
        {
            OsuAction.LeftButton => CoopProtocol.ACTION_LEFT_BUTTON,
            OsuAction.RightButton => CoopProtocol.ACTION_RIGHT_BUTTON,
            OsuAction.Smoke => CoopProtocol.ACTION_SMOKE,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        private static OsuAction toOsuAction(int actionCode) => actionCode switch
        {
            CoopProtocol.ACTION_LEFT_BUTTON => OsuAction.LeftButton,
            CoopProtocol.ACTION_RIGHT_BUTTON => OsuAction.RightButton,
            CoopProtocol.ACTION_SMOKE => OsuAction.Smoke,
            _ => throw new ArgumentOutOfRangeException(nameof(actionCode)),
        };

        #endregion
    }
}