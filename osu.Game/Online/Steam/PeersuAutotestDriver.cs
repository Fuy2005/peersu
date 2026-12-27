// Copyright (c) pili.ppy.ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.IO;
using Steamworks;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osuTK;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Self-drives the Peersu! live two-window autotest (launched with <c>--peersu-autotest host</c> /
    /// <c>--peersu-autotest client</c> plus an isolated <c>--osu-data-path</c> per instance). No physical
    /// input is required: the host creates a session and publishes the room file under %TEMP%, the client
    /// reads it and connects, and both sides then exercise the full M8b protocol — free-mode map request
    /// + client auto-accept (exercising the sender toast and recipient prompt UI live), gameplay-start
    /// broadcast, ready handshake, role-gated Aim/Tap frame exchange and the completion handshake — before
    /// logging <c>[Peersu!] AUTOTEST PASSED</c> and exiting.
    /// Transport: normally Steam Datagram Relay via lobby/relay connect; when <c>PEERSU_LOOPBACK=1</c>
    /// (auto-set by the autotest launcher) both peers run over a localhost TCP channel instead, which is
    /// required for the two-instance test because both windows run under one Steam account (Steam refuses
    /// relay connections to one's own identity).
    /// This is a protocol-level test: it does not load a beatmap (isolated data directories start empty).
    /// </summary>
    public partial class PeersuAutotestDriver : Component
    {
        /// <summary>File under %TEMP% through which the host publishes the room code (lobby ID) to the client.</summary>
        public const string RoomCodeFileName = "peersu-room.txt";

        private const float PhaseTimeout = 45f;
        private const float OverallTimeout = 180f;
        private const float ExitDelay = 2f;

        private const int AutotestBeatmapOnlineId = 999001;
        private const string AutotestBeatmapHash = "peersu-autotest-map";
        private const string AutotestBeatmapTitle = "Peersu Autotest Map";

        /// <summary>How long the client's recipient prompt stays up before the autotest auto-accepts it.</summary>
        private const double MapRequestAutoAcceptDwellSeconds = 3.0;

        private const int FrameBurstCount = 8;
        private const float FrameSendInterval = 0.15f;
        private const float ExchangeVerifyDelay = 3f;

        private enum Phase
        {
            AwaitSteam,
            AwaitRoomFile,
            AwaitLobby,
            AwaitPeer,
            AwaitMapRequest,
            AwaitMapRequestPrompt,
            AwaitStart,
            Handshake,
            ExchangeInput,
            AwaitCompletion,
            Finished,
        }

        private readonly string role;
        private readonly bool isHost;
        private readonly SteamP2PSession session;
        private readonly CoopGameplaySync gameplaySync;
        private readonly CoopInputSync inputSync;
        private readonly bool steamAvailable;
        private readonly bool loopback;
        private readonly Action onFinished;

        private readonly string roomCodePath;
        private readonly string logFilePath;

        private Phase phase = Phase.AwaitSteam;
        private DateTimeOffset phaseStartedAt = DateTimeOffset.Now;
        private DateTimeOffset overallStartedAt = DateTimeOffset.Now;
        private float exitCountdown = -1f;

        private DateTimeOffset nextFrameSendAt = DateTimeOffset.MinValue;
        private int frameSendCount;
        private int receivedCursorFrames;
        private int receivedTapFrames;
        private bool peerReady;
        private bool peerCompleted;
        private bool completionSent;
        private bool startReceived;
        private bool mapRequestAccepted;
        private bool mapRequestReceived;
        private DateTimeOffset mapRequestReceivedAt;
        private bool autoAccepted;
        private bool wasConnected;

        public PeersuAutotestDriver(string role, SteamP2PSession session, CoopGameplaySync gameplaySync,
                                    CoopInputSync inputSync, bool steamAvailable, Action onFinished)
        {
            this.role = role;
            isHost = role == "host";
            this.session = session;
            this.gameplaySync = gameplaySync;
            this.inputSync = inputSync;
            this.steamAvailable = steamAvailable;
            loopback = SteamP2PSession.LoopbackEnabled;
            this.onFinished = onFinished;

            roomCodePath = Path.Combine(Path.GetTempPath(), RoomCodeFileName);
            logFilePath = Path.Combine(Path.GetTempPath(), $"peersu-autotest-{role}.log");

            gameplaySync.PeerReadyReceived += onPeerReady;
            gameplaySync.GameplayCompleteReceived += onPeerCompleted;
            gameplaySync.GameplayStartReceived += onGameplayStart;
            inputSync.PeerCursorMoved += _ => receivedCursorFrames++;
            inputSync.PeerTap += (_, __) => receivedTapFrames++;
            session.MapRequestReceived += onMapRequestReceived;
            session.MapRequestAccepted += onMapRequestAccepted;
            session.RoomCode.BindValueChanged(onRoomCodeChanged);
            session.State.BindValueChanged(onSessionStateChanged);
        }

        protected override void Update()
        {
            base.Update();

            // wall-clock based so the harness is frame-rate independent (Component.Update has no delta).
            DateTimeOffset now = DateTimeOffset.Now;
            float phaseTime = (float)(now - phaseStartedAt).TotalSeconds;
            float overallTime = (float)(now - overallStartedAt).TotalSeconds;

            if (phase == Phase.Finished)
            {
                if (exitCountdown > 0)
                {
                    exitCountdown -= 1f / 60f;

                    if (exitCountdown <= 0)
                        onFinished?.Invoke();
                }

                return;
            }

            if (overallTime > OverallTimeout)
            {
                Fail($"overall timeout ({OverallTimeout}s) reached while in phase {phase}.");
                return;
            }

            switch (phase)
            {
                case Phase.AwaitSteam:
                    // loopback mode runs without Steam (transport is a localhost TCP channel),
                    // so the Steam availability checks below do not apply.
                    if (!loopback)
                    {
                        if (!steamAvailable)
                        {
                            Fail("Steam is not available (SteamClient not valid) — cannot run the autotest.");
                            return;
                        }

                        if (session.State.Value == SteamSessionState.Unavailable)
                        {
                            Fail("session state is Unavailable — Steam client not valid.");
                            return;
                        }
                    }

                    if (session.State.Value == SteamSessionState.Idle)
                    {
                        if (isHost)
                        {
                            Log(loopback ? "starting loopback host..." : "creating lobby...");
                            // enter AwaitLobby *before* hosting: in loopback mode the room file is published
                            // synchronously from the room-code callback, and onRoomCodeChanged ignores
                            // callbacks that arrive outside AwaitLobby.
                            SetPhase(Phase.AwaitLobby);
                            session.Host();
                        }
                        else
                        {
                            Log("waiting for the host to publish the room code file...");
                            SetPhase(Phase.AwaitRoomFile);
                        }
                    }

                    break;

                case Phase.AwaitRoomFile:
                    if (File.Exists(roomCodePath))
                    {
                        string[] lines = File.ReadAllText(roomCodePath).Trim().Split('\n');

                        if (loopback)
                        {
                            // loopback room file: line 0 is informational, line 1 is the host's loopback TCP port.
                            if (lines.Length > 1 && int.TryParse(lines[1].Trim(), out int loopbackPort) && loopbackPort > 0)
                            {
                                Log($"host loopback port {loopbackPort} found; connecting over loopback.");
                                session.ConnectLoopback(loopbackPort);
                                SetPhase(Phase.AwaitPeer);
                            }
                            else
                            {
                                Fail("room file does not contain a valid loopback port.");
                            }
                        }
                        else if (lines.Length > 1 && ulong.TryParse(lines[1].Trim(), out ulong hostSteamId) && hostSteamId != 0)
                        {
                            Log($"host Steam ID {hostSteamId} found; connecting to relay directly.");
                            session.ConnectToHost(hostSteamId);
                            SetPhase(Phase.AwaitPeer);
                        }
                        else if (ulong.TryParse(lines[0].Trim(), out _))
                        {
                            Log($"room file found; joining lobby {lines[0].Trim()}...");
                            session.Join(lines[0].Trim());
                            SetPhase(Phase.AwaitPeer);
                        }
                        else
                        {
                            Fail("room file does not contain a valid room code.");
                        }
                    }

                    break;

                case Phase.AwaitLobby:
                    // progress arrives via the room-code callback.
                    break;

                case Phase.AwaitPeer:
                    // progress arrives via the session-state callback (peer connection established).
                    if (phaseTime > PhaseTimeout)
                        Fail("peer never connected (timed out waiting for the session to become Connected).");

                    break;

                case Phase.AwaitMapRequest:
                    // host side: waiting for the client to accept the free-mode map request (the client's
                    // recipient prompt UI is showing meanwhile; its auto-accept fires MapRequestAccepted).
                    if (mapRequestAccepted)
                    {
                        Log("client accepted the map request — broadcasting the gameplay start.");
                        StartGameplayRound();
                    }
                    else if (phaseTime > PhaseTimeout)
                        Fail("client never accepted the map request.");

                    break;

                case Phase.AwaitMapRequestPrompt:
                    // client side: waiting for the host's map request; once received (the recipient prompt
                    // UI is showing), dwell briefly so the prompt is visibly up, then auto-accept.
                    if (mapRequestReceived && !autoAccepted && now >= mapRequestReceivedAt.AddSeconds(MapRequestAutoAcceptDwellSeconds))
                    {
                        autoAccepted = true;
                        Log($"recipient prompt was up for {MapRequestAutoAcceptDwellSeconds}s; auto-accepting (simulating the Accept click).");
                        session.RespondToMapRequest(accept: true);
                        SetPhase(Phase.AwaitStart);
                    }
                    else if (phaseTime > PhaseTimeout)
                        Fail("host never sent a map request.");

                    break;

                case Phase.AwaitStart:
                    // the start packet may arrive before this phase is entered; it is cached in onGameplayStart.
                    if (startReceived)
                    {
                        Log("gameplay start received from host.");
                        SetPhase(Phase.Handshake);
                    }
                    else if (phaseTime > PhaseTimeout)
                    {
                        Fail("host never broadcast the gameplay start.");
                    }

                    break;

                case Phase.Handshake:
                    if (peerReady)
                    {
                        Log("ready handshake complete (both players confirmed ready).");
                        SetPhase(Phase.ExchangeInput);
                    }
                    else if (phaseTime > PhaseTimeout)
                    {
                        Fail("peer never confirmed ready.");
                    }

                    break;

                case Phase.ExchangeInput:
                    if (now >= nextFrameSendAt && frameSendCount < FrameBurstCount)
                    {
                        nextFrameSendAt = now.AddMilliseconds(FrameSendInterval * 1000);
                        SendNextFrame();
                    }

                    if (frameSendCount >= FrameBurstCount && phaseTime > ExchangeVerifyDelay)
                    {
                        int receivedFrames = isHost ? receivedTapFrames : receivedCursorFrames;

                        if (receivedFrames > 0)
                        {
                            Log($"input exchange verified ({receivedFrames} peer frame(s) received).");
                            SetPhase(Phase.AwaitCompletion);
                        }
                        else
                        {
                            Fail($"no peer input frames received after sending {FrameBurstCount} frame(s).");
                        }
                    }

                    break;

                case Phase.AwaitCompletion:
                    if (peerCompleted)
                    {
                        Log("completion handshake confirmed by peer.");
                        Pass();
                    }
                    else if (phaseTime > PhaseTimeout)
                    {
                        Fail("peer never reported completion.");
                    }

                    break;
            }
        }

        private void SendNextFrame()
        {
            frameSendCount++;

            if (isHost)
            {
                // Aim role: stream gamefield-space cursor positions (unreliable/NoDelay by design).
                inputSync.SendCursorMove(new Vector2(120 + frameSendCount * 60, 240 + frameSendCount * 20));
            }
            else
            {
                // Tap role: alternate press/release edges across two actions (reliable/NoNagle by design).
                inputSync.SendTap(frameSendCount % 2, frameSendCount % 4 < 2);
            }
        }

        private void onRoomCodeChanged(ValueChangedEvent<string> e)
        {
            if (!string.IsNullOrEmpty(e.NewValue) && isHost && phase == Phase.AwaitLobby)
            {
                try
                {
                    // line 1 carries the host's connection target: the loopback TCP port in loopback mode,
                    // otherwise the host Steam ID (the client prefers the Steam ID because both autotest
                    // peers run under the same Steam account, and joining one's own lobby is a no-op —
                    // the relay connection only needs the host Steam ID).
                    string line2 = loopback
                        ? session.LoopbackPort.ToString()
                        : SteamClient.SteamId.ToString();

                    // publish atomically: write to a temp file, then move into place, so the client can
                    // never observe a half-written room file (File.Exists becomes true only when complete).
                    string tempPath = roomCodePath + ".tmp";
                    File.WriteAllText(tempPath, $"{e.NewValue}\n{line2}");
                    File.Move(tempPath, roomCodePath, true);
                }
                catch (Exception ex)
                {
                    Fail($"failed to publish the room code file: {ex.Message}");
                    return;
                }

                Log($"room file published to {roomCodePath}.");
                SetPhase(Phase.AwaitPeer);
            }
        }

        private void onSessionStateChanged(ValueChangedEvent<SteamSessionState> e)
        {
            SteamSessionState state = e.NewValue;
            // the peer connection is only usable once State is Connected (lobby membership alone
            // is not enough — SendMessage fails before the connection handshake completes).
            if (state == SteamSessionState.Connected)
            {
                if (wasConnected)
                    return;

                wasConnected = true;

                if (phase != Phase.AwaitPeer)
                    return;

                Log("peer connection established.");

                if (isHost)
                {
                    // free-mode map-request leg (live UI exercise): send a synthetic request; the client's
                    // recipient prompt shows and auto-accepts after a dwell, and the resulting
                    // MapRequestAccepted drives the gameplay-start broadcast (StartGameplayRound).
                    if (!session.SendMapRequest(CreateAutotestMapRequest()))
                    {
                        Fail("host failed to send the autotest map request.");
                        return;
                    }

                    Log($"sent free-mode map request ('{AutotestBeatmapTitle}') — waiting for client accept.");
                    SetPhase(Phase.AwaitMapRequest);
                }
                else
                {
                    // roles are assigned deterministically by the session on connect (client = Tap),
                    // so no manual SwitchRole workaround is needed here any more.
                    // wait for the host's map request: the recipient prompt UI shows, then we auto-accept
                    // (simulating the Accept click) before the gameplay-start packet can arrive.
                    SetPhase(Phase.AwaitMapRequestPrompt);
                }

                return;
            }

            if (wasConnected && (state == SteamSessionState.Idle || state == SteamSessionState.Connecting)
                && phase is not (Phase.AwaitSteam or Phase.AwaitRoomFile or Phase.AwaitLobby or Phase.AwaitPeer or Phase.Finished))
            {
                Fail("peer connection lost mid-test.");
            }
        }

        /// <summary>Host side, after the client accepted the map request: announce the round exactly
        /// like the real free-mode flow does (gameplay-start broadcast + ready confirmation).</summary>
        private void StartGameplayRound()
        {
            if (!gameplaySync.BroadcastGameplayStart(AutotestBeatmapOnlineId, AutotestBeatmapHash))
            {
                Fail("host failed to broadcast the gameplay-start packet.");
                return;
            }

            Log($"broadcast gameplay start (map {AutotestBeatmapOnlineId}).");
            gameplaySync.SendPlayerReady();
            Log("sent player-ready confirmation.");
            SetPhase(Phase.Handshake);
        }

        private static CoopMapRequestInfo CreateAutotestMapRequest() => new()
        {
            BeatmapId = AutotestBeatmapOnlineId,
            SetOrderId = 7654321,
            DurationMs = 123456,
            StarRating = 5.43f,
            ModTypes = { "HD", "DT" },
            Title = AutotestBeatmapTitle,
            Artist = "Autotest Artist",
            DifficultyName = "Insane",
        };

        private void onMapRequestReceived(CoopMapRequestInfo info)
        {
            mapRequestReceived = true;
            mapRequestReceivedAt = DateTimeOffset.Now;
            Log($"map request received ('{info?.Title ?? "(null)"}') — recipient prompt UI should be showing now.");
        }

        private void onMapRequestAccepted()
        {
            mapRequestAccepted = true;
            Log("map request accepted by the client.");
        }

        private void onGameplayStart(int beatmapOnlineId, string beatmapHash)
        {
            if (isHost)
                return;

            // cache unconditionally: the packet may arrive before the client enters the AwaitStart phase.
            startReceived = true;

            // the round is active now (CoopGameplaySync reset its state when this packet arrived), so the
            // ready confirmation can actually be sent — mirroring the real flow where each client confirms
            // readiness once its beatmap is loaded.
            gameplaySync.SendPlayerReady();
            Log("gameplay start received; sent player-ready confirmation.");
        }

        private void onPeerReady()
        {
            if (peerReady)
                return;

            peerReady = true;
            Log("peer ready confirmation received.");
        }

        private void onPeerCompleted(byte outcome)
        {
            if (peerCompleted)
                return;

            peerCompleted = true;
            Log($"peer completion report received (outcome {outcome}).");
        }

        private void SetPhase(Phase newPhase)
        {
            Log($"phase: {phase} -> {newPhase}");

            phase = newPhase;
            phaseStartedAt = DateTimeOffset.Now;

            if (newPhase == Phase.ExchangeInput)
            {
                frameSendCount = 0;
                nextFrameSendAt = DateTimeOffset.MinValue;
            }

            if (newPhase == Phase.AwaitCompletion && !completionSent)
            {
                completionSent = true;
                gameplaySync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                Log("sent map-completion report (outcome: completed).");
            }
        }

        private void Pass()
        {
            Log("[Peersu!] AUTOTEST PASSED");
            Finish();
        }

        private void Fail(string reason)
        {
            Log($"[Peersu!] AUTOTEST FAILED — {reason}");
            Finish();
        }

        private void Finish()
        {
            if (phase == Phase.Finished)
                return;

            phase = Phase.Finished;
            exitCountdown = ExitDelay;

            Log("autotest finished; exiting.");
        }

        private void Log(string message)
        {
            Logger.Log($"Peersu! autotest ({role}): {message}");

            try
            {
                File.AppendAllText(logFilePath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // best-effort mirror of the Logger output; never fail the test because of it.
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            gameplaySync.PeerReadyReceived -= onPeerReady;
            gameplaySync.GameplayCompleteReceived -= onPeerCompleted;
            gameplaySync.GameplayStartReceived -= onGameplayStart;
            session.MapRequestReceived -= onMapRequestReceived;
            session.MapRequestAccepted -= onMapRequestAccepted;

            base.Dispose(isDisposing);
        }
    }
}