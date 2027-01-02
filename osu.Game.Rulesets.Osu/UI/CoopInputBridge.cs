// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Input.StateChanges;
using osu.Game.Online.Steam;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Mods;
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
    /// Role separation: the Aim-role peer streams only cursor positions, the Tap-role peer streams
    /// only tap press/release edges, and both clients apply the peer's stream locally. Coordinates travel in
    /// gamefield space (the canonical hitobject space — the same space replays are recorded in), which is
    /// resolution-independent and maps 1:1 across the two clients.
    /// <para>
    /// Automation ownership overrides the raw role split: while Autopilot is active the Tap peer drives the
    /// automation and streams its single cursor to the Aim peer; while Relax is active the Aim peer drives
    /// the auto-tap and streams them to the Tap peer. Both automation mods suppress themselves on the
    /// non-owning client (see <c>CoopRoleGating</c>), so exactly one cursor and one tap source exist per
    /// playfield.
    /// </para>
    /// <para>
    /// Remote cursor positions are applied via <see cref="MousePositionAbsoluteInput"/> before queued taps are
    /// triggered, mirroring the ordering the touch input mapper uses ("update position, then trigger the
    /// action"), so receptors judge taps against fresh hover state. Raw local mouse movement is gated off
    /// whenever the cursor is owned elsewhere (a streamed peer cursor or a streamed automation cursor), and
    /// raw local tap inputs are gated off whenever taps are owned elsewhere — see <see cref="applyRoleGating"/>.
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

        /// <summary>Maximum movement-send rate of 240 Hz.</summary>
        private const double cursor_min_send_interval_ms = 1000.0 / 240;

        /// <summary>
        /// Cap on queued remote taps within one frame. Human double-clicks are ~10/s; anything past this is
        /// abnormal and dropped rather than allowed to grow unbounded.
        /// </summary>
        private const int max_queued_remote_taps = 64;

        /// <summary>
        /// Cap on the latency-bias lead (ms) applied to the streamed Autopilot cursor, so a large RTT
        /// sample cannot overshoot the peer's playfield.
        /// </summary>
        private const double max_latency_lead_ms = 100;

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

        // Peersu!: Aim-bias tapper cursor opacity — the user setting applied to the gameplay cursor while the
        // local client is the AimBias Tap role, plus the alpha value this bridge last wrote (null = never
        // written) so restoring is a one-shot and replay/spectator fades keep ownership when we stand down.
        private readonly Bindable<float> tapperCursorOpacity;
        private float? lastWrittenTapperCursorAlpha;

        // Local hit prediction state (TapBias / CoBias Aim role): objects already auto-judged locally, plus the
        // pending release of a predicted press (held briefly, then released in Update()).
        private readonly HashSet<OsuHitObject> predictedHitObjects = new();
        private bool pendingPredictedRelease;
        private double pendingPredictedReleaseTime;

        // Co-Bias timestamp evaluation state (Aimer holds cursor history & evaluates Tapper's timestamped
        // clicks + every 1 ms while held; results are sent to BOTH clients for diff-only correction without
        // replaying hitsounds).
        private const double co_bias_cursor_history_ms = 3000;
        private const double co_bias_max_hold_eval_ms = 5000;
        private readonly List<(double TimeMs, Vector2 Pos)> coBiasCursorHistory = new();
        private readonly Dictionary<int, double> coBiasHeldLastEvalMs = new();
        private readonly HashSet<int> coBiasEvaluatedIndices = new();
        private readonly List<osu.Game.Rulesets.Objects.HitObject> coBiasJudgementOrder;
        private readonly Dictionary<osu.Game.Rulesets.Objects.HitObject, int> coBiasObjectIndices;

        // Automation ownership (from the ruleset's mod list): Relax's auto-tap is generated by the Aim
        // peer, Autopilot's cursor by the Tap peer.
        private readonly bool relaxActive;
        private readonly bool autopilotActive;

        // Recent captured cursor (gamefield space), used to derive movement velocity for the
        // latency-bias lead on the streamed Autopilot cursor.
        private Vector2? lastCapturedCursor;
        private double lastCapturedCursorTime;

        public CoopInputBridge(OsuInputManager inputManager, OsuPlayfield playfield, CoopInputSync inputSync, CoopGameplaySync gameplaySync, IFrameStableClock gameplayClock, IReadOnlyList<Mod> mods, Bindable<float> tapperCursorOpacity, IReadOnlyList<OsuHitObject> beatmapHitObjects = null)
        {
            this.inputManager = inputManager;
            this.playfield = playfield;
            this.inputSync = inputSync;
            this.gameplaySync = gameplaySync;
            this.gameplayClock = gameplayClock;
            this.tapperCursorOpacity = tapperCursorOpacity;

            if (beatmapHitObjects != null)
            {
                coBiasJudgementOrder = CoopHitObjectOrder.Enumerate(beatmapHitObjects);
                coBiasObjectIndices = new Dictionary<osu.Game.Rulesets.Objects.HitObject, int>(coBiasJudgementOrder.Count);

                for (int i = 0; i < coBiasJudgementOrder.Count; i++)
                    coBiasObjectIndices[coBiasJudgementOrder[i]] = i;
            }

            relaxActive = mods != null && mods.Any(m => m is OsuModRelax);
            autopilotActive = mods != null && mods.Any(m => m is OsuModAutopilot);

            // Peersu!: tell the sync service which automation is active so stream ownership follows the
            // automation owner (Tap peer for Autopilot, Aim peer for Relax) rather than the raw role.
            inputSync.RelaxActive = relaxActive;
            inputSync.AutopilotActive = autopilotActive;

            inputSync.PeerCursorMoved += onPeerCursorMoved;
            inputSync.PeerTap += onPeerTap;
            inputSync.PeerInputState += onPeerInputState;

            if (gameplaySync != null)
                gameplaySync.TimestampedTapReceived += onCoBiasTimestampedTap;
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
                restoreTapperCursorOpacity();
                drainPendingPredictedPress();
                return;
            }

            applyRoleGating();
            applyTapperCursorOpacity();
            recordCoBiasCursorSample();
            applyRemoteInput();
            captureLocalInput();
            updateLocalHitPrediction();
            updateCoBiasHeldEvaluations();
        }

        protected override void Dispose(bool isDisposing)
        {
            inputSync.PeerCursorMoved -= onPeerCursorMoved;
            inputSync.PeerTap -= onPeerTap;
            inputSync.PeerInputState -= onPeerInputState;

            if (gameplaySync != null)
                gameplaySync.TimestampedTapReceived -= onCoBiasTimestampedTap;

            // Peersu!: restoring the role gates touches the Realm-backed key binding store
            // (AllowUserTapInputs → ReloadMappings), which must only run on the update thread. When
            // gameplay is exited this bridge can be disposed on a background disposal queue, so the
            // gates are only restored here when actually on the update thread — otherwise the input
            // manager is being torn down together with us and there are no live gates left to restore.
            if (ThreadSafety.IsUpdateThread)
            {
                restoreCursorGate();
                restoreTapGate();
                restoreTapperCursorOpacity();
            }

            base.Dispose(isDisposing);
        }

        #region role gating

        /// <summary>
        /// Role gating, automation-aware. The local mouse may drive the cursor only while the Aim role owns
        /// it and no automation cursor is streamed here (Relax keeps the Aim player's own mouse free to steer
        /// the auto-tap) — while Autopilot is active the cursor is generated by the Tap peer and injected
        /// remotely, so the local mouse is gated off on both clients (<see cref="OsuInputManager.AllowUserCursorMovement"/>).
        /// Local tap inputs are gated off on the Aim role, and on the Tap role while Relax is active (the Aim
        /// peer's streamed auto-tap replaces them) (<see cref="OsuInputManager.AllowUserTapInputs"/>).
        /// Both gates only affect raw local input — remote injection (<see cref="MousePositionAbsoluteInput"/>
        /// and <c>TriggerPressed</c>) bypasses them, which is what lets each client display and judge the peer's input.
        /// </summary>
        private void applyRoleGating()
        {
            // The local mouse drives the cursor only when the Aim role owns it and no automation cursor is
            // streamed here (Autopilot's Tap-peer-generated cursor is injected remotely instead).
            bool localMouseOwnsCursor = inputSync.LocalRole == CoopRole.Aim && !autopilotActive;

            if (localMouseOwnsCursor)
                restoreCursorGate();
            else if (!cursorGateOverridden)
            {
                // Programmatic injection (MousePositionAbsoluteInput) is unaffected by the gate.
                inputManager.AllowUserCursorMovement = false;
                cursorGateOverridden = true;
            }

            // The Tap role's raw clicks are the tap source only while Relax is inactive (the Aim peer's
            // streamed auto-tap replaces them); the Aim role never taps locally.
            if (inputSync.LocalRole == CoopRole.Tap && !relaxActive)
                restoreTapGate();
            else if (!tapGateOverridden)
            {
                inputManager.AllowUserTapInputs = false;
                tapGateOverridden = true;
            }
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

        /// <summary>
        /// Peersu!: "Aim-bias tapper cursor opacity" setting. On the Tap client of an AimBias session the drawn
        /// gameplay cursor is the network-injected Aimer position, so users can dim it to tell it apart from their
        /// own input; this applies the setting to <see cref="Playfield.Cursor"/>'s container alpha (which multiplies
        /// through to the cursor skin, trail and ripples). Written every frame while dimming so transient fades
        /// cannot override the setting, and written once more to restore full opacity when the condition ends. The
        /// replay path owns cursor alpha exclusively and this bridge stands down there (<see cref="Update"/>), so
        /// no fight is possible; outside an AimBias session as Tap role nothing is ever written.
        /// </summary>
        private void applyTapperCursorOpacity()
        {
            if (tapperCursorOpacity == null || playfield.Cursor == null)
                return;

            float target = CoopRoleGating.IsAimBiasTapper ? Math.Clamp(tapperCursorOpacity.Value, 0f, 1f) : 1f;

            if (target < 1f || lastWrittenTapperCursorAlpha != null)
            {
                playfield.Cursor.Alpha = target;
                lastWrittenTapperCursorAlpha = target;
            }
        }

        private void restoreTapperCursorOpacity()
        {
            if (lastWrittenTapperCursorAlpha == null || playfield.Cursor == null)
                return;

            playfield.Cursor.Alpha = 1f;
            lastWrittenTapperCursorAlpha = null;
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

            bool suppressRemoteTapInjection = gameplaySync != null && gameplaySync.IsCoBiasEvaluator;

            while (pendingRemoteTaps.Count > 0)
            {
                var (actionCode, pressed) = pendingRemoteTaps.Dequeue();

                // Co-Bias: the Aimer already plays hitsounds via its local Relax-style prediction,
                // so never inject raw remote tap presses here (prevents replaying hitsounds on the same note).
                if (suppressRemoteTapInjection || !isKnownActionCode(actionCode))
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
            lastCapturedCursor = null;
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

            // Peersu!: while Autopilot drives the cursor the local mouse is gated off, so the position comes
            // from the automation's injections — the framework's IsPositionValid flag (set by raw mouse
            // tracking) may never become true, so don't require it in that case.
            if (!mouseState.IsPositionValid && !autopilotActive)
                return;

            var position = mouseState.Position;

            if (float.IsNaN(position.X) || float.IsInfinity(position.X) ||
                float.IsNaN(position.Y) || float.IsInfinity(position.Y))
                return;

            // An unset input state reads as zero; skip it rather than stream a bogus corner position.
            if (!lastCapturedCursor.HasValue && position == Vector2.Zero)
                return;

            var gamefieldPosition = playfield.ScreenSpaceToGamefield(position);

            // Latency-bias correction: while Autopilot streams the cursor, advance it along the recent
            // movement by half the round-trip time so the Aim peer's injected cursor arrives at roughly the
            // capture moment instead of a RTT late (the automation keeps re-injecting every frame, so this
            // only smooths the perceived lag of the streamed stream).
            var sendPosition = gamefieldPosition;

            if (autopilotActive && gameplaySync != null && lastCapturedCursor.HasValue)
            {
                double leadMs = Math.Min(gameplaySync.SmoothedRttMs / 2, max_latency_lead_ms);
                double dt = Time.Current - lastCapturedCursorTime;

                if (leadMs > 0 && dt > 0)
                {
                    var velocity = (gamefieldPosition - lastCapturedCursor.Value) / (float)dt;
                    sendPosition += velocity * (float)leadMs;
                }
            }

            lastCapturedCursor = gamefieldPosition;
            lastCapturedCursorTime = Time.Current;

            bool moved = !lastSentCursor.HasValue || lastSentCursor.Value != gamefieldPosition;
            bool keepaliveDue = lastSentCursor.HasValue
                                && Time.Current - lastCursorSendTime >= cursor_keepalive_interval_ms;
            bool movementRateLimited = moved
                                       && Time.Current - lastCursorSendTime < cursor_min_send_interval_ms;

            if ((!moved || movementRateLimited) && !keepaliveDue)
                return;

            if (inputSync.SendCursorMove(sendPosition))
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
                    {
                        int actionCode = toActionCode(action);
                        inputSync.SendTap(actionCode, true);

                        if (gameplaySync != null && gameplaySync.SyncBias == CoopSyncBias.CoBias)
                            gameplaySync.SendTimestampedTap(playfield.Clock.CurrentTime, actionCode, true);
                    }

                    foreach (var action in lastSentPressedActions.Except(currentPressed))
                    {
                        int actionCode = toActionCode(action);
                        inputSync.SendTap(actionCode, false);

                        if (gameplaySync != null && gameplaySync.SyncBias == CoopSyncBias.CoBias)
                            gameplaySync.SendTimestampedTap(playfield.Clock.CurrentTime, actionCode, false);
                    }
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
            // Peersu!: prediction is disabled while Relax is active — the Aim peer's auto-tap already judges
            // every object, and a synthetic second tap would double-judge them.
            bool active = gameplaySync != null && gameplaySync.ShouldPredictLocalHits && !relaxActive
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
                        triggerPredictedHit(circle, time, time + predicted_hold_ms);
                        break;

                    case DrawableSlider slider when !slider.HeadCircle.IsHit:
                        // Hold through the entire slider duration (ticks, repeats, tail) instead of releasing after 25 ms,
                        // which caused the Aimer's local Relax-style prediction to drop sliders and show 50s.
                        double sliderHoldUntil = Math.Max(time + predicted_hold_ms, slider.HitObject.EndTime);
                        triggerPredictedHit(slider.HeadCircle, time, sliderHoldUntil);
                        break;
                }
            }
        }

        private void triggerPredictedHit(DrawableHitCircle drawable, double time, double holdUntilTime)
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

            // If a previous predicted hold hasn't released yet (e.g. a fast circle right after a slider/circle),
            // release it first so the new press registers cleanly.
            if (pendingPredictedRelease)
                inputManager.KeyBindingContainer.TriggerReleased(OsuAction.LeftButton);

            inputManager.KeyBindingContainer.TriggerPressed(OsuAction.LeftButton);
            pendingPredictedRelease = true;
            pendingPredictedReleaseTime = Math.Max(time + predicted_hold_ms, holdUntilTime);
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

        #region Co-Bias timestamped evaluation

        private void recordCoBiasCursorSample()
        {
            if (gameplaySync == null || !gameplaySync.IsCoBiasEvaluator || gameplayClock == null || gameplayClock.IsPaused.Value || gameplayClock.IsRewinding)
                return;

            var mouseState = inputManager.CurrentState.Mouse;
            if (!mouseState.IsPositionValid && !autopilotActive)
                return;

            var pos = mouseState.Position;
            if (float.IsNaN(pos.X) || float.IsInfinity(pos.X) || float.IsNaN(pos.Y) || float.IsInfinity(pos.Y))
                return;

            double timeMs = playfield.Clock.CurrentTime;
            var gamefieldPos = playfield.ScreenSpaceToGamefield(pos);

            if (coBiasCursorHistory.Count > 0 && timeMs < coBiasCursorHistory[^1].TimeMs)
            {
                // Clock rewound / restarted — clear stale samples.
                coBiasCursorHistory.Clear();
                coBiasHeldLastEvalMs.Clear();
                coBiasEvaluatedIndices.Clear();
            }

            if (coBiasCursorHistory.Count > 0 && Math.Abs(timeMs - coBiasCursorHistory[^1].TimeMs) < 0.01)
                coBiasCursorHistory[^1] = (timeMs, gamefieldPos);
            else
                coBiasCursorHistory.Add((timeMs, gamefieldPos));

            double cutoff = timeMs - co_bias_cursor_history_ms;
            int pruneCount = 0;

            while (pruneCount < coBiasCursorHistory.Count && coBiasCursorHistory[pruneCount].TimeMs < cutoff)
                pruneCount++;

            if (pruneCount > 0)
                coBiasCursorHistory.RemoveRange(0, pruneCount);
        }

        private void onCoBiasTimestampedTap(double songTimeMs, int actionCode, bool pressed)
        {
            if (gameplaySync == null || !gameplaySync.IsCoBiasEvaluator || !isKnownActionCode(actionCode))
                return;

            if (actionCode == CoopProtocol.ACTION_SMOKE)
                return;

            if (pressed)
            {
                coBiasHeldLastEvalMs[actionCode] = songTimeMs;
                evaluateCoBiasAtTime(songTimeMs);
            }
            else if (coBiasHeldLastEvalMs.TryGetValue(actionCode, out double startMs))
            {
                double endMs = Math.Min(songTimeMs, startMs + co_bias_max_hold_eval_ms);

                for (double t = startMs + 1.0; t <= endMs; t += 1.0)
                    evaluateCoBiasAtTime(t);

                if (endMs > startMs)
                    evaluateCoBiasAtTime(endMs);

                coBiasHeldLastEvalMs.Remove(actionCode);
            }
        }

        private void updateCoBiasHeldEvaluations()
        {
            if (gameplaySync == null || !gameplaySync.IsCoBiasEvaluator || coBiasHeldLastEvalMs.Count == 0
                || gameplayClock == null || gameplayClock.IsPaused.Value || gameplayClock.IsRewinding)
                return;

            double nowMs = playfield.Clock.CurrentTime;
            var keys = coBiasHeldLastEvalMs.Keys.ToList();

            foreach (int actionCode in keys)
            {
                double startMs = coBiasHeldLastEvalMs[actionCode];
                if (nowMs <= startMs)
                    continue;

                double endMs = Math.Min(nowMs, startMs + co_bias_max_hold_eval_ms);

                for (double t = startMs + 1.0; t <= endMs; t += 1.0)
                    evaluateCoBiasAtTime(t);

                coBiasHeldLastEvalMs[actionCode] = endMs;
            }
        }

        private void evaluateCoBiasAtTime(double targetTimeMs)
        {
            if (coBiasJudgementOrder == null || coBiasObjectIndices == null || coBiasCursorHistory.Count == 0)
                return;

            Vector2 cursorPos = sampleCoBiasCursorAtTime(targetTimeMs);

            for (int i = 0; i < coBiasJudgementOrder.Count; i++)
            {
                if (coBiasEvaluatedIndices.Contains(i))
                    continue;

                if (coBiasJudgementOrder[i] is not OsuHitObject osuObj)
                    continue;

                // Only circles and slider heads are click-judged by this evaluator.
                if (osuObj is not HitCircle && osuObj is not SliderHeadCircle)
                    continue;

                double timeDelta = targetTimeMs - osuObj.StartTime;
                if (osuObj.HitWindows == null)
                    continue;

                // Objects are ordered roughly by judgement time; skip any clearly outside the window.
                if (!osuObj.HitWindows.CanBeHit(timeDelta))
                    continue;

                float radius = (float)osuObj.Radius;
                Vector2 objPos = osuObj.StackedPosition;

                if (Vector2.DistanceSquared(cursorPos, objPos) > radius * radius)
                    continue;

                var result = osuObj.HitWindows.ResultFor(timeDelta);
                if (result == osu.Game.Rulesets.Scoring.HitResult.None)
                    continue;

                coBiasEvaluatedIndices.Add(i);
                gameplaySync.SendCoBiasJudgment(i, result);
                return;
            }
        }

        private Vector2 sampleCoBiasCursorAtTime(double targetTimeMs)
        {
            if (coBiasCursorHistory.Count == 1 || targetTimeMs <= coBiasCursorHistory[0].TimeMs)
                return coBiasCursorHistory[0].Pos;

            int last = coBiasCursorHistory.Count - 1;
            if (targetTimeMs >= coBiasCursorHistory[last].TimeMs)
                return coBiasCursorHistory[last].Pos;

            int lo = 0;
            int hi = last;

            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                double midTime = coBiasCursorHistory[mid].TimeMs;

                if (midTime < targetTimeMs)
                    lo = mid + 1;
                else if (midTime > targetTimeMs)
                    hi = mid - 1;
                else
                    return coBiasCursorHistory[mid].Pos;
            }

            var a = coBiasCursorHistory[hi];
            var b = coBiasCursorHistory[lo];
            double span = b.TimeMs - a.TimeMs;
            float alpha = span > 0 ? (float)((targetTimeMs - a.TimeMs) / span) : 0f;
            return Vector2.Lerp(a.Pos, b.Pos, Math.Clamp(alpha, 0f, 1f));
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