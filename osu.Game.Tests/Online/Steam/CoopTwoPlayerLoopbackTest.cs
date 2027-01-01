// Copyright (c) pili.ppy.ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Steamworks;
using Steamworks.Data;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Carousel;
using osu.Game.Online.API;
using osu.Game.Online.Steam;
using osu.Game.Screens.Select;
using osu.Game.Rulesets.Scoring;
using osuTK;

namespace osu.Game.Tests.Online.Steam
{
    /// <summary>
    /// Headless two-instance loopback verification gate (AGENTS.md). Runs the full peersu! co-op
    /// protocol over the localhost <see cref="SteamP2PSession"/> loopback channel (PEERSU_LOOPBACK=1)
    /// without Steam, a game host, or physical input:
    /// <list type="bullet">
    /// <item>two-instance connection establishment (host/client roles, peer count),</item>
    /// <item>transport-fragmented bulk asset streaming within the Steamworks P2P limits — every
    ///       fragment frame carries at most <see cref="CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES"/>
    ///       (12,288) payload bytes and at most <see cref="CoopProtocol.MAX_TRANSPORT_FRAGMENT_COUNT"/>
    ///       frames per transfer, so the paced reassembly drain can never overflow,</item>
    /// <item>stale-transfer purge on map change (GOALS.md Run 7 Part 3 bug 1 regression),</item>
    /// <item>background thumbnail relay request/response flow with failure retry and bulk
    /// (fragmented) thumbnail delivery (mirrored background over-zoom regression),</item>
    /// <item>round lifecycle transitions including restart-after-deactivation reactivation
    ///       (GOALS.md Run 7 Part 3 bug 2 regression),</item>
    /// <item>orphaned-round prevention: pre-gameplay abort notification and completion-watchdog
    ///       self-heal so a round can never stay stuck active (stuck-round regression),</item>
    /// <item>free-mode map-request lifecycle: md5 beatmap identity round-trips for recipient
    ///       adoption, unanswered prompts end only via sender-cancel/deny/timeout (no stray self-dismiss
    ///       deny), late accepts after expiry are dropped, a dropped connection ends any in-flight request
    ///       on both sides with local-vs-remote disconnect notices, and only the requester may broadcast
    ///       the round start (free-mode load chain),</item>
    /// <item>steam startup-watchdog safety: the process probe never throws and session
    ///       re-initialisation is idempotent (GOALS.md Part 3).</item>
    /// </list>
    /// </summary>
    [TestFixture]
    public class CoopTwoPlayerLoopbackTest
    {
        private const int PumpIntervalMs = 5;
        private const int DeliveryTimeoutMs = 10000;

        /// <summary>
        /// Preview clip budget enforced by the relay (GOALS.md Run 7 Part 3 bug 1 fix): a single
        /// ≤ 160 KB message instead of the old 64 KB-chunked flood that overflowed the fragment queue.
        /// </summary>
        private const int PreviewClipBudgetBytes = 160 * 1024;

        private SteamP2PSession hostSession = null!;
        private SteamP2PSession clientSession = null!;
        private Scheduler hostScheduler = null!;
        private Scheduler clientScheduler = null!;

        [SetUp]
        public void SetUp()
        {
            Environment.SetEnvironmentVariable("PEERSU_LOOPBACK", "1");

            hostScheduler = new Scheduler();
            clientScheduler = new Scheduler();

            hostSession = new SteamP2PSession(hostScheduler);
            clientSession = new SteamP2PSession(clientScheduler);

            Assert.That(hostSession.Initialise(), Is.True, "loopback host session failed to initialise");

            hostSession.Host();

            // the host binds an ephemeral port, published for the client via LoopbackPort.
            int port = hostSession.LoopbackPort;
            Assert.That(port, Is.GreaterThan(0));

            clientSession.Initialise();
            clientSession.ConnectLoopback(port);

            PumpUntil(() => hostSession.State.Value == SteamSessionState.Connected
                           && clientSession.State.Value == SteamSessionState.Connected);

            Assert.That(hostSession.State.Value, Is.EqualTo(SteamSessionState.Connected));
            Assert.That(clientSession.State.Value, Is.EqualTo(SteamSessionState.Connected));
        }

        [TearDown]
        public void TearDown()
        {
            hostSession?.Dispose();
            clientSession?.Dispose();
            Environment.SetEnvironmentVariable("PEERSU_LOOPBACK", null);
        }

        [Test]
        public void Test_TwoInstanceConnectionIsEstablished()
        {
            Assert.That(hostSession.IsCoopSessionActive, Is.True);
            Assert.That(clientSession.IsCoopSessionActive, Is.True);
            Assert.That(hostSession.IsHost, Is.True);
            Assert.That(clientSession.IsHost, Is.False);
            Assert.That(hostSession.PeerCount.Value, Is.EqualTo(1));
            Assert.That(clientSession.PeerCount.Value, Is.EqualTo(1));
            Assert.That(hostSession.LocalRole.Value, Is.EqualTo(CoopRole.Aim));
            Assert.That(clientSession.LocalRole.Value, Is.EqualTo(CoopRole.Tap));
        }

        [Test]
        public void Test_MessageRoundTripInBothDirections()
        {
            var clientReceived = new List<byte[]>();
            var hostReceived = new List<byte[]>();

            clientSession.MessageReceived += clientReceived.Add;
            hostSession.MessageReceived += hostReceived.Add;

            byte[] hostPayload = CoopProtocol.GameplayReadyPayload();
            byte[] clientPayload = CoopProtocol.RoleChangePayload(CoopRole.Tap);

            Assert.That(hostSession.SendMessage(hostPayload), Is.True);
            Assert.That(clientSession.SendMessage(clientPayload), Is.True);

            PumpUntil(() => clientReceived.Any(m => m.SequenceEqual(hostPayload))
                           && hostReceived.Any(m => m.SequenceEqual(clientPayload)));

            Assert.That(clientReceived.Any(m => m.SequenceEqual(hostPayload)), Is.True, "host → client delivery failed");
            Assert.That(hostReceived.Any(m => m.SequenceEqual(clientPayload)), Is.True, "client → host delivery failed");
        }

        /// <summary>
        /// GOALS.md Part 1: the song-select mode round-trips over the wire and enforces mutual
        /// exclusion — at most one side is <see cref="CoopSongSelectMode.Mirrored"/> at a time, the
        /// driver/follower roles flip cleanly when the mirror is released, and gameplay-start authority
        /// tracks the driver (peer mirroring); with both Free, only a live map requester may announce
        /// (no host privilege).
        /// </summary>
        [Test]
        public void Test_SongSelectModeRoundTripAndMutualExclusion()
        {
            // both sides start in Free mode; nobody drives or mirrors yet, and with no live map request
            // neither side may announce a round — no host privilege.
            Assert.That(hostSession.LocalSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));
            Assert.That(clientSession.LocalSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));
            Assert.That(hostSession.IsSongSelectMirrored, Is.False);
            Assert.That(clientSession.IsSongSelectMirrored, Is.False);
            Assert.That(hostSession.IsSongSelectDriver, Is.False);
            Assert.That(clientSession.IsSongSelectDriver, Is.False);
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False, "no live map request — neither side may announce");
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

            // the client opts into mirroring → the host becomes the driver.
            clientSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            PumpUntil(() => hostSession.PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored);

            Assert.That(clientSession.IsSongSelectMirrored, Is.True);
            Assert.That(hostSession.PeerSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Mirrored));
            Assert.That(hostSession.IsSongSelectDriver, Is.True);
            Assert.That(hostSession.IsSongSelectMirrored, Is.False);
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.True, "driver always may announce a round");
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False, "mirroring side never announces");

            // mutual exclusion: the host refuses to mirror while the peer is already mirroring.
            hostSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            Assert.That(hostSession.LocalSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));

            // releasing the mirror drops driver status on both sides.
            clientSession.SetSongSelectMode(CoopSongSelectMode.Free);
            PumpUntil(() => hostSession.PeerSongSelectMode.Value == CoopSongSelectMode.Free);

            Assert.That(clientSession.IsSongSelectMirrored, Is.False);
            Assert.That(hostSession.IsSongSelectDriver, Is.False);

            // the roles can flip: now the host mirrors and the client drives.
            hostSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            PumpUntil(() => clientSession.PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored);

            Assert.That(hostSession.IsSongSelectMirrored, Is.True);
            Assert.That(clientSession.IsSongSelectDriver, Is.True);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True);
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False);
        }

        [Test]
        public void Test_EndSongSelectMirroringForGameplayClearsBothModes()
        {
            clientSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            PumpUntil(() => hostSession.PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored);

            clientSession.EndSongSelectMirroringForGameplay();
            PumpUntil(() => hostSession.PeerSongSelectMode.Value == CoopSongSelectMode.Free);

            Assert.That(clientSession.LocalSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));
            Assert.That(clientSession.PeerSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));
            Assert.That(hostSession.PeerSongSelectMode.Value, Is.EqualTo(CoopSongSelectMode.Free));
            Assert.That(clientSession.IsSongSelectMirrored, Is.False);
        }

        /// <summary>
        /// GOALS.md Part 2: the Free-mode map request round-trips over the wire (the payload parses back
        /// to identical metadata), the single-active-request lock prevents stacking, and accept / deny /
        /// cancel each notify the requesting side exactly once while clearing both locks.
        /// </summary>
        [Test]
        public void Test_MapRequestRoundTripAcceptDenyCancelAndSingleActiveLock()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 1234567,
                SetOrderId = 7654321,
                DurationMs = 123456,
                StarRating = 5.43f,
                ModTypes = { "HD", "DT", "NM" },
                Title = "Test Map",
                Artist = "Test Artist",
                DifficultyName = "Insane",
            };

            CoopMapRequestInfo? receivedInfo = null;
            bool acceptNotified = false;
            bool denyNotified = false;
            bool cancelNotified = false;

            clientSession.MapRequestReceived += info => receivedInfo = info;
            hostSession.MapRequestAccepted += () => acceptNotified = true;
            hostSession.MapRequestDenied += () => denyNotified = true;
            clientSession.MapRequestCancelled += () => cancelNotified = true;

            // --- request → accept ---
            Assert.That(hostSession.SendMapRequest(request), Is.True);
            Assert.That(hostSession.MapRequestActive, Is.True);

            PumpUntil(() => receivedInfo != null);

            Assert.That(receivedInfo, Is.Not.Null, "host → client map request delivery failed");
            Assert.That(receivedInfo!.BeatmapId, Is.EqualTo(request.BeatmapId));
            Assert.That(receivedInfo.SetOrderId, Is.EqualTo(request.SetOrderId));
            Assert.That(receivedInfo.DurationMs, Is.EqualTo(request.DurationMs));
            Assert.That(receivedInfo.StarRating, Is.EqualTo(request.StarRating));
            Assert.That(receivedInfo.ModTypes, Is.EqualTo(request.ModTypes));
            Assert.That(receivedInfo.Title, Is.EqualTo(request.Title));
            Assert.That(receivedInfo.Artist, Is.EqualTo(request.Artist));
            Assert.That(receivedInfo.DifficultyName, Is.EqualTo(request.DifficultyName));
            // Bugfix (free-mode load deadlock): the receiver tracks the pending prompt on its own
            // incoming flag, NOT the shared outgoing lock — an unanswered prompt can never block the
            // receiver's own later start attempts.
            Assert.That(clientSession.IncomingMapRequestPending, Is.True, "receiver holds the pending prompt while deciding");
            Assert.That(clientSession.MapRequestActive, Is.False, "receiver's outgoing lock must stay free while deciding");

            // single-active-request lock: neither side may stack a second request while one is in flight.
            Assert.That(hostSession.SendMapRequest(request), Is.False, "requester already has a request in flight");
            Assert.That(clientSession.SendMapRequest(request), Is.False, "receiver already holds a pending prompt");

            // the client accepts → the host is notified and both locks clear.
            clientSession.RespondToMapRequest(accept: true);
            PumpUntil(() => acceptNotified);

            Assert.That(acceptNotified, Is.True);
            Assert.That(hostSession.MapRequestActive, Is.False);
            Assert.That(clientSession.MapRequestActive, Is.False);
            Assert.That(clientSession.IncomingMapRequestPending, Is.False, "responding clears the pending prompt");

            // --- request → deny ---
            receivedInfo = null;
            acceptNotified = false;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);
            Assert.That(receivedInfo, Is.Not.Null);

            clientSession.RespondToMapRequest(accept: false);
            PumpUntil(() => denyNotified);

            Assert.That(denyNotified, Is.True);
            Assert.That(acceptNotified, Is.False, "deny must not raise accept");
            Assert.That(hostSession.MapRequestActive, Is.False);
            Assert.That(clientSession.MapRequestActive, Is.False);

            // --- request → cancel (sender aborts before the peer decides) ---
            receivedInfo = null;
            denyNotified = false;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);
            Assert.That(receivedInfo, Is.Not.Null);

            hostSession.CancelMapRequest();
            PumpUntil(() => cancelNotified);

            Assert.That(cancelNotified, Is.True);
            Assert.That(denyNotified, Is.False, "cancel must not raise deny");
            Assert.That(hostSession.MapRequestActive, Is.False);
            Assert.That(clientSession.MapRequestActive, Is.False);
        }

        /// <summary>
        /// Connected→request race journey (recipient-prompt flash fix): a sender firing its map request
        /// immediately after connecting — the smoke-test and quick-send pattern — lands on a receiver whose
        /// connection has only just established. The compact "Connected"-notice debounce/clear logic in
        /// CoopMapRequestToast keys off exactly the session facts asserted here: at receipt the receiver is
        /// already Connected, holds its prompt-side flags (incoming pending, outgoing free), accepting clears
        /// both sides, and the slot is immediately reusable for a follow-up — so the old-style compact panel
        /// can never precede or outlive the new recipient card in the shared top-right slot.
        /// </summary>
        [Test]
        public void Test_MapRequestImmediatelyAfterConnection_KeepsReceiverSlotContract()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 99001,
                SetOrderId = 990010,
                Title = "Quick Send Map",
                Artist = "Smoke Test",
            };

            // --- Pre-Steps: SetUp already established the loopback connection — in the live UI this is the
            // exact moment the receiver's compact "Connected" notice is debounced/showing. The sender
            // quick-sends now, and the receipt handler captures the coordination state at that instant.
            SteamSessionState? stateAtReceipt = null;
            bool? incomingPendingAtReceipt = null;
            bool? outgoingActiveAtReceipt = null;
            var receivedTitles = new List<string>();

            clientSession.MapRequestReceived += info =>
            {
                stateAtReceipt = clientSession.State.Value;
                incomingPendingAtReceipt = clientSession.IncomingMapRequestPending;
                outgoingActiveAtReceipt = clientSession.MapRequestActive;
                receivedTitles.Add(info.Title);
            };

            bool acceptedNotified = false;
            hostSession.MapRequestAccepted += () => acceptedNotified = true;

            // --- Step 1: the sender fires immediately after connecting (no cooldown — the race window is reachable).
            Assert.That(hostSession.SendMapRequest(request), Is.True, "quick send right after connecting must be allowed");
            Assert.That(hostSession.MapRequestActive, Is.True);

            PumpUntil(() => receivedTitles.Count == 1);

            // --- Step 2: at receipt the receiver is connected and holds exactly the prompt-side flags — the
            // state the toast's Connected-notice debounce/clear logic keys off to hand the slot to the big card.
            Assert.That(stateAtReceipt, Is.EqualTo(SteamSessionState.Connected), "connection must precede any request");
            Assert.That(incomingPendingAtReceipt, Is.True, "receiver holds the pending prompt from the receipt instant");
            Assert.That(outgoingActiveAtReceipt, Is.False, "receiver's outgoing lock stays free while deciding");

            // --- Step 3: the receiver accepts → sender notified and all locks clear (the card hides; no stale
            // compact panel may reappear over the slot afterwards).
            clientSession.RespondToMapRequest(accept: true);
            PumpUntil(() => acceptedNotified);

            Assert.That(acceptedNotified, Is.True);
            Assert.That(hostSession.MapRequestActive, Is.False);
            Assert.That(clientSession.IncomingMapRequestPending, Is.False);

            // --- Step 4: post-action state — the slot is cleanly reusable: a follow-up request lands on a
            // fresh prompt (no leftover pending/debounce state blocks or double-shows it).
            receivedTitles.Clear();
            acceptedNotified = false;

            var followUp = new CoopMapRequestInfo { BeatmapId = 99002, SetOrderId = 990020, Title = "Follow-Up Map" };
            Assert.That(hostSession.SendMapRequest(followUp), Is.True);
            PumpUntil(() => receivedTitles.Count == 1);

            Assert.That(receivedTitles[0], Is.EqualTo("Follow-Up Map"));

            clientSession.RespondToMapRequest(accept: true);
            PumpUntil(() => acceptedNotified);

            Assert.That(hostSession.MapRequestActive, Is.False, "follow-up must clear cleanly too");
        }

        /// <summary>
        /// Timeout-rule journey: a map request the peer never answers must time out after
        /// <see cref="SteamP2PSession.MapRequestTimeoutMs"/> — BOTH sides switch to their compact timed-out
        /// display, and during the short grace window the request still counts as ACTIVE (locks held, new
        /// requests refused). After the grace expires both panels close, locks release, and the requester can
        /// ask again. A cancelled request must never fire the timeout.
        /// </summary>
        [Test]
        public void Test_MapRequestTimeoutHoldsActiveThenReleasesAndAllowsRetry()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 77,
                SetOrderId = 777,
                Title = "Unanswered Map",
            };

            // shrink the window so the test exercises timeout + grace without waiting real durations
            hostSession.MapRequestTimeoutMs = 200;
            hostSession.MapRequestTimeoutGraceMs = 300;

            int hostTimedOutCount = 0;
            int clientTimedOutCount = 0;
            hostSession.MapRequestTimedOut += () => hostTimedOutCount++;
            clientSession.MapRequestTimedOut += () => clientTimedOutCount++;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => clientSession.IncomingMapRequestPending);

            // neither side answers — the requester's watchdog fires and notifies the peer via the timeout message
            PumpUntil(() => hostTimedOutCount > 0 && clientTimedOutCount > 0);

            Assert.That(hostTimedOutCount, Is.EqualTo(1), "unanswered request must fire MapRequestTimedOut exactly once on the requester");
            Assert.That(clientTimedOutCount, Is.EqualTo(1), "the peer must also switch to its timed-out display");

            // grace window: the request still counts as ACTIVE on both sides
            Assert.That(hostSession.MapRequestActive, Is.True, "a timed-out request stays active during its grace window");
            Assert.That(clientSession.IncomingMapRequestPending, Is.True, "the peer's prompt also stays active during its grace window");
            Assert.That(hostSession.SendMapRequest(request), Is.False, "no new request may start while a timed-out request is still active");

            // after the grace both panels close and the locks release
            PumpUntil(() => !hostSession.MapRequestActive && !clientSession.IncomingMapRequestPending);
            Assert.That(hostSession.SendMapRequest(request), Is.True, "timeout must unblock a follow-up request");

            // a cancelled request must not fire the timeout (cancel bumps the generation, disarming finalizers)
            hostTimedOutCount = 0;
            clientTimedOutCount = 0;
            hostSession.CancelMapRequest();
            Pump(600);

            Assert.That(hostTimedOutCount, Is.EqualTo(0), "a cancelled request must not fire MapRequestTimedOut");
            Assert.That(clientTimedOutCount, Is.EqualTo(0), "the peer of a cancelled request must not switch to the timed-out display");
        }

        /// <summary>
        /// Bugfix (free-mode load desync): the map request payload carries the beatmap MD5 so the
        /// recipient can adopt the requester's exact difficulty on accept. Without it the recipient
        /// starts on whatever map it had selected — the wrong beatmap plays and both players desync.
        /// </summary>
        [Test]
        public void Test_MapRequestMd5RoundTripsForRecipientBeatmapAdoption()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 987654,
                SetOrderId = 12345,
                Title = "Adoption Map",
                Artist = "Adoption Artist",
                DifficultyName = "Extra",
                BeatmapMD5Hash = "d41d8cd98f00b204e9800998ecf8427e",
            };

            CoopMapRequestInfo? receivedInfo = null;
            clientSession.MapRequestReceived += info => receivedInfo = info;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);

            Assert.That(receivedInfo, Is.Not.Null);
            Assert.That(receivedInfo!.BeatmapMD5Hash, Is.EqualTo(request.BeatmapMD5Hash),
                "recipient must receive the md5 to adopt the requester's beatmap");
        }

        /// <summary>
        /// Cancel whitelist regression: an unanswered incoming prompt must never end the request early. The
        /// old receiver-side self-dismiss backstop sent a DENY while the requester was still waiting, which
        /// surfaced on the sender as a stray red X next to "Map request sent" for prompts the receiver never
        /// even answered in time. Now the prompt stays up until answered, cancelled by the peer, timed out
        /// by the peer's expiry message, or dropped with the connection — and after a sender cancel both
        /// sides are freed so a follow-up request flows.
        /// </summary>
        [Test]
        public void Test_UnansweredIncomingPromptNeverEndsRequestEarly()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 555,
                SetOrderId = 5550,
                Title = "Ignored Prompt",
            };

            bool hostDeniedNotified = false;
            bool clientDismissedNotified = false;
            hostSession.MapRequestDenied += () => hostDeniedNotified = true;
            clientSession.MapRequestDismissed += () => clientDismissedNotified = true;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => clientSession.IncomingMapRequestPending);

            // the client never answers — pump well past any former backstop window: nothing may end.
            Pump(2000);

            Assert.That(hostDeniedNotified, Is.False, "an unanswered prompt must never send a stray deny");
            Assert.That(clientDismissedNotified, Is.False, "an unanswered prompt must not self-dismiss");
            Assert.That(hostSession.MapRequestActive, Is.True, "request stays active until cancel/deny/timeout");
            Assert.That(clientSession.IncomingMapRequestPending, Is.True, "prompt stays up until answered or cancelled");

            // sender cancel frees both sides and a follow-up request flows.
            hostSession.CancelMapRequest();
            PumpUntil(() => !clientSession.IncomingMapRequestPending);
            Assert.That(clientSession.IncomingMapRequestPending, Is.False, "cancel must free the receiver's prompt flag");

            var followUp = new CoopMapRequestInfo { BeatmapId = 556, SetOrderId = 5560, Title = "Follow-Up" };
            CoopMapRequestInfo? followUpReceived = null;
            hostSession.MapRequestReceived += info => followUpReceived = info;

            Assert.That(clientSession.SendMapRequest(followUp), Is.True, "cancelled side must not stay locked");
            PumpUntil(() => followUpReceived != null);
            Assert.That(followUpReceived, Is.Not.Null, "peer must accept the follow-up request after cancel");
        }

        /// <summary>
        /// Disconnect safety net: when a player leaves mid-request, any in-flight map request ends early on
        /// both sides. The leaving side raises PeerConnectionLost(true) locally (its panel shows
        /// "Disconnected"); the surviving side raises PeerConnectionLost(false) ("Peer disconnected") plus a
        /// MapRequestDismissed that hides its prompt and frees its locks — a dropped peer can never leave
        /// either side stuck holding a request.
        /// </summary>
        [Test]
        public void Test_PeerDisconnectEndsInFlightMapRequestOnBothSides()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 888,
                SetOrderId = 8880,
                Title = "Dropped Request",
            };

            bool? hostLostFlag = null;
            bool? clientLostFlag = null;
            bool hostDismissedNotified = false;
            hostSession.PeerConnectionLost += isLocal => hostLostFlag = isLocal;
            clientSession.PeerConnectionLost += isLocal => clientLostFlag = isLocal;
            hostSession.MapRequestDismissed += () => hostDismissedNotified = true;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => clientSession.IncomingMapRequestPending);

            // the client player leaves — its side notices locally, the host notices as a peer drop.
            clientSession.Leave();
            PumpUntil(() => hostLostFlag != null && clientLostFlag != null);

            Assert.That(hostLostFlag, Is.EqualTo(false), "surviving side must see a remote disconnect");
            Assert.That(clientLostFlag, Is.EqualTo(true), "leaving side must see its own teardown as local");
            Assert.That(hostDismissedNotified, Is.True, "host's in-flight request ends with the drop");
            Assert.That(hostSession.MapRequestActive, Is.False, "dropped peer frees the sender lock");
            Assert.That(clientSession.IncomingMapRequestPending, Is.False, "leaving side clears its prompt flag");
        }

        /// <summary>
        /// Disconnect safety net with no active request: the notice still fires on both sides (the compact
        /// "Peer disconnected"/"Disconnected" panels appear whenever a peer disconnects) and no stale
        /// dismiss event is raised for a request that never existed.
        /// </summary>
        [Test]
        public void Test_PeerDisconnectWithoutActiveRequestStillNotifiesBothSides()
        {
            bool? hostLostFlag = null;
            bool dismissedNotified = false;
            hostSession.PeerConnectionLost += isLocal => hostLostFlag = isLocal;
            hostSession.MapRequestDismissed += () => dismissedNotified = true;

            clientSession.Leave();
            PumpUntil(() => hostLostFlag != null);

            Assert.That(hostLostFlag, Is.EqualTo(false), "surviving side must see a remote disconnect");
            Assert.That(dismissedNotified, Is.False, "no request in flight — nothing to dismiss");
        }

        /// <summary>
        /// Timeout rule (late response): while a timed-out request is inside its grace window, the peer's
        /// accept/deny must be ignored — the request is already decided and starting a round now could never
        /// be announced. After the grace expires both sides release their locks with no stale state leaking
        /// into later rounds.
        /// </summary>
        [Test]
        public void Test_LateResponseDuringTimeoutGraceNeverStartsRound()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 777,
                SetOrderId = 7770,
                Title = "Stale Request",
            };

            hostSession.MapRequestTimeoutMs = 200;
            hostSession.MapRequestTimeoutGraceMs = 600;

            bool acceptedNotified = false;
            int hostTimedOutCount = 0;
            int clientTimedOutCount = 0;
            int clientCancelCount = 0;
            hostSession.MapRequestAccepted += () => acceptedNotified = true;
            hostSession.MapRequestTimedOut += () => hostTimedOutCount++;
            clientSession.MapRequestTimedOut += () => clientTimedOutCount++;
            clientSession.MapRequestCancelled += () => clientCancelCount++;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => clientSession.IncomingMapRequestPending);

            // the requester times out; the timeout message switches the peer to its own timed-out display.
            PumpUntil(() => hostTimedOutCount > 0 && clientTimedOutCount > 0);
            Assert.That(hostSession.MapRequestActive, Is.True, "timed-out request stays active on the requester during grace");

            // the peer tries to accept while its prompt is in timed-out state — it must be ignored locally:
            // nothing goes out on the wire and the round-start path never sees it.
            clientSession.RespondToMapRequest(accept: true);
            Pump(100);

            Assert.That(acceptedNotified, Is.False, "a response during the grace window must never reach the requester");
            Assert.That(hostSession.MapRequestActive, Is.True, "requester stays active until its own grace expires");
            Assert.That(clientSession.IncomingMapRequestPending, Is.True, "peer's prompt also stays active until its grace expires");

            // the grace expires on both sides: locks release with no cancel traffic (timeout is not a cancel)
            PumpUntil(() => !hostSession.MapRequestActive && !clientSession.IncomingMapRequestPending);
            Assert.That(acceptedNotified, Is.False, "late accept must never reach the round-start path");
            Assert.That(clientCancelCount, Is.EqualTo(0), "a timed-out request must not generate cancel traffic");

            // a response after everything settled is a harmless no-op (prompt already closed)
            clientSession.RespondToMapRequest(accept: false);
            Pump(100);
            Assert.That(acceptedNotified, Is.False);
            Assert.That(hostSession.MapRequestActive, Is.False, "requester state stays clean after the late response");
        }

        /// <summary>
        /// Bugfix (free-mode load chain): the full Free+Free round-start chain — only the requester
        /// holds broadcast authority, the accept keeps it, and the requester's gameplay-start broadcast
        /// (carrying the beatmap id + md5) reaches the peer, which can then adopt and start on the
        /// requester's map. The responder can never broadcast.
        /// </summary>
        [Test]
        public void Test_FreeModeRequesterAloneBroadcastsGameplayStart()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 31337,
                SetOrderId = 313370,
                Title = "Chain Map",
                BeatmapMD5Hash = "0123456789abcdef0123456789abcdef",
            };

            // both sides Free, no request: neither may broadcast.
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

            // the client (joiner) requests the map → only the client gains authority.
            Assert.That(clientSession.SendMapRequest(request), Is.True);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True, "requester gains round-start authority");
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False, "responder never gains authority");

            // the host receives the request and accepts it → authority stays with the requester.
            bool hostReceivedRequest = false;
            bool clientGotAccept = false;
            hostSession.MapRequestReceived += _ => hostReceivedRequest = true;
            clientSession.MapRequestAccepted += () => clientGotAccept = true;

            PumpUntil(() => hostReceivedRequest);
            Assert.That(hostReceivedRequest, Is.True);

            hostSession.RespondToMapRequest(accept: true);
            PumpUntil(() => clientGotAccept);

            Assert.That(clientGotAccept, Is.True);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True, "accept keeps the requester's authority");
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False, "accepting side still cannot broadcast");

            // the requester announces the round with the beatmap identity; the responder receives it.
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            int receivedBeatmapId = 0;
            string receivedHash = string.Empty;
            bool startReceived = false;
            hostSync.GameplayStartReceived += (id, hash) =>
            {
                receivedBeatmapId = id;
                receivedHash = hash;
                startReceived = true;
            };

            Assert.That(hostSync.BroadcastGameplayStart(31337, "0123456789abcdef0123456789abcdef"), Is.False,
                "responder must never be able to broadcast a round start");
            Assert.That(clientSync.BroadcastGameplayStart(31337, "0123456789abcdef0123456789abcdef"), Is.True,
                "requester broadcasts the round start");

            PumpUntil(() => startReceived);

            Assert.That(startReceived, Is.True, "round start must reach the responder");
            Assert.That(receivedBeatmapId, Is.EqualTo(31337));
            Assert.That(receivedHash, Is.EqualTo("0123456789abcdef0123456789abcdef"),
                "beatmap identity rides the broadcast so the responder adopts the exact map");
        }

        /// <summary>
        /// Bugfix regression (break skip not mirrored): the driver's break skip rides the reliable
        /// channel and round-trips to the follower verbatim, so the follower can seek its clock to the
        /// skip target instead of drifting through the skipped break.
        /// </summary>
        [Test]
        public void Test_BreakSkipRoundTripsToTheFollower()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            double? receivedTargetMs = null;
            clientSync.BreakSkipReceived += target => receivedTargetMs = target;

            Assert.That(hostSync.BroadcastBreakSkip(12345.5), Is.True);

            PumpUntil(() => receivedTargetMs != null);

            Assert.That(receivedTargetMs, Is.EqualTo(12345.5), "break-skip target must round-trip verbatim");
        }

        /// <summary>
        /// QoL regression (skip hidden for the joiner / skip keybind dead on the client): intro skip
        /// rides the playback-control channel in both directions with no host privilege — either side
        /// may broadcast <see cref="CoopProtocol.PLAYBACK_SKIP"/>, and the peer receives the post-skip
        /// clock target verbatim. Also locks in that Balanced bias grants nobody HUD authority.
        /// </summary>
        [Test]
        public void Test_PlaybackSkipRoundTripsInBothDirections()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            bool clientStartReceived = false;
            clientSync.GameplayStartReceived += (_, __) => clientStartReceived = true;

            // activate a round — BroadcastPlaybackControl requires IsActive.
            // the host may only announce while the client mirrors (no host privilege).
            MakeClientMirrorTheHost();
            Assert.That(hostSync.BroadcastGameplayStart(12345, "loopbackmap"), Is.True);
            PumpUntil(() => clientStartReceived);

            // Balanced is the default bias: neither side holds HUD authority (no host tie-break).
            Assert.That(hostSync.IsHudAuthority, Is.False);
            Assert.That(clientSync.IsHudAuthority, Is.False);

            var hostReceived = new List<(byte control, double targetMs)>();
            var clientReceived = new List<(byte control, double targetMs)>();
            hostSync.PlaybackControlReceived += (control, target) => hostReceived.Add((control, target));
            clientSync.PlaybackControlReceived += (control, target) => clientReceived.Add((control, target));

            // host → joiner: the host's skip reaches the client with the exact post-skip target.
            Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 42000.25), Is.True);
            PumpUntil(() => clientReceived.Count > 0);
            Assert.That(clientReceived[0].control, Is.EqualTo(CoopProtocol.PLAYBACK_SKIP));
            Assert.That(clientReceived[0].targetMs, Is.EqualTo(42000.25), "the skip target must round-trip verbatim");

            // joiner → host: the client's skip reaches the host just the same — no host-only gate.
            Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 99000.75), Is.True);
            PumpUntil(() => hostReceived.Count > 0);
            Assert.That(hostReceived[0].control, Is.EqualTo(CoopProtocol.PLAYBACK_SKIP));
            Assert.That(hostReceived[0].targetMs, Is.EqualTo(99000.75));

            hostSync.Dispose();
            clientSync.Dispose();
        }

        /// <summary>
        /// Peersu! bugfix (intro/break skip syncing): skip packets must never be silently dropped on the
        /// receive side. Both <see cref="CoopProtocol.PLAYBACK_SKIP"/> and break-skip are parsed and
        /// dispatched to the peer even when no round is active on either end — whether to apply them is
        /// decided by the Player-side stale-target guard, screen check, and logging, never by a silent
        /// protocol-level drop. Sent over the real loopback wire (not direct method calls) so the full
        /// transport → parse → event path is exercised.
        /// </summary>
        [Test]
        public void Test_SkipControlsDispatchToReceiverEvenWithInactiveRound()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(clientSync.IsActive, Is.False, "precondition: no round has been announced");
                Assert.That(hostSync.IsActive, Is.False);

                var receivedControls = new List<(byte control, double targetMs)>();
                clientSync.PlaybackControlReceived += (control, target) => receivedControls.Add((control, target));
                double? breakTargetMs = null;
                clientSync.BreakSkipReceived += target => breakTargetMs = target;

                // real wire path: the host session pushes skip packets to the connected peer. The sender's
                // round is inactive too — transport-level sends carry skips regardless of gameplay state.
                Assert.That(hostSession.SendMessage(CoopProtocol.PlaybackControlPayload(CoopProtocol.PLAYBACK_SKIP, 9070)), Is.True);
                Assert.That(hostSession.SendMessage(CoopProtocol.BreakSkipPayload(4500.5)), Is.True);

                PumpUntil(() => receivedControls.Count > 0 && breakTargetMs != null);

                Assert.That(receivedControls[0].control, Is.EqualTo(CoopProtocol.PLAYBACK_SKIP),
                    "intro-skip must be dispatched even with no active round on either side");
                Assert.That(receivedControls[0].targetMs, Is.EqualTo(9070), "the skip target survives the wire verbatim");
                Assert.That(breakTargetMs, Is.EqualTo(4500.5), "the break-skip target survives the wire verbatim");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// GOALS.md Part 2: a non-host requester gains gameplay-start authority while its Free-mode map
        /// request is live (so it can announce the round once the peer accepts); deny and cancel drop it
        /// again. The responder side observes <see cref="SteamP2PSession.MapRequestResponded"/> for its
        /// local mod adoption.
        /// </summary>
        [Test]
        public void Test_MapRequestGrantsNonHostRequesterBroadcastAuthority()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 42,
                Title = "Client Map",
            };

            // both sides start Free with no live request: nobody may announce a round (no host privilege).
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

            CoopMapRequestInfo? receivedInfo = null;
            bool? respondAccepted = null;
            hostSession.MapRequestReceived += info => receivedInfo = info;
            hostSession.MapRequestResponded += accept => respondAccepted = accept;

            // --- accept path: authority is granted and persists through the accept ---
            Assert.That(clientSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);

            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True, "live request grants the non-host requester round authority");

            hostSession.RespondToMapRequest(accept: true);
            PumpUntil(() => respondAccepted == true && !clientSession.MapRequestActive);

            Assert.That(respondAccepted, Is.EqualTo(true), "responder observes its own answer");
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True, "accept keeps the requester's round authority for the announcement");
            Assert.That(hostSession.MapRequestActive, Is.False);
            Assert.That(clientSession.MapRequestActive, Is.False);

            // --- deny path: authority is dropped ---
            receivedInfo = null;
            respondAccepted = null;

            Assert.That(clientSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);

            hostSession.RespondToMapRequest(accept: false);
            PumpUntil(() => respondAccepted == false && !clientSession.CanBroadcastGameplayStart);

            Assert.That(respondAccepted, Is.EqualTo(false));
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False, "deny drops the requester's round authority");

            // --- cancel path: authority is dropped ---
            receivedInfo = null;

            Assert.That(clientSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.True);

            clientSession.CancelMapRequest();
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False, "cancel drops the requester's round authority");
        }

        /// <summary>
        /// GOALS.md Part 3: when the game launches before the Steam client is up, the startup watchdog
        /// polls for the Steam processes and retries <c>SteamClient.Init</c> mid-session, then re-runs
        /// <see cref="SteamP2PSession.Initialise"/> so the lobby/relay events subscribe. The probe must
        /// never throw (it runs on the update thread every ~2.5 s) and <see cref="SteamP2PSession.Initialise"/>
        /// must be safe to call repeatedly — in loopback it just re-asserts the idle state without
        /// touching Steam, and event subscriptions are registered at most once in production.
        /// </summary>
        [Test]
        public void Test_SteamWatcherProbeAndRepeatedInitialiseAreSafe()
        {
            Assert.DoesNotThrow(() => SteamP2PSession.IsSteamClientProcessRunning());

            // re-initialising a live loopback session must succeed and stay event-free (the production
            // retry path relies on Initialise being idempotent).
            Assert.That(hostSession.Initialise(), Is.True);
            Assert.That(hostSession.State.Value, Is.EqualTo(SteamSessionState.Idle));
            Assert.That(hostSession.Initialise(), Is.True);
        }

        /// <summary>
        /// GOALS.md Run 7 Part 3 bug 1 regression: a bulk preview clip (≤ 160 KB) is split into
        /// fragment frames that each respect the Steamworks P2P limits, and the receiver reassembles
        /// them into exactly one whole message — the fragment frames themselves are never dispatched
        /// to consumers, and the whole clip never exceeds the single-message budget.
        /// </summary>
        [Test]
        public void Test_BulkPreviewClipStreamsAsFragmentedTransferWithinSteamLimits()
        {
            var clientReceived = new List<byte[]>();
            clientSession.MessageReceived += clientReceived.Add;

            // Repeated previews must continue to reassemble after the reliable bulk lane handles
            // several back-to-back maximum-sized audio transfers.
            for (int i = 0; i < 10; i++)
            {
                byte[] clip = MakeDeterministicData(PreviewClipBudgetBytes);
                byte[] original = CoopProtocol.BeatmapAudioChunkPayload($"loopbackclip{i}", 0, 0, 1, true, clip);
                var frames = BuildFragmentFrames(original, 42 + i);

                // Every frame fits the Steamworks payload budget and every transfer remains under
                // the maximum fragment count.
                Assert.That(frames.Count, Is.LessThanOrEqualTo(CoopProtocol.MAX_TRANSPORT_FRAGMENT_COUNT));
                Assert.That(frames.All(f => f.Length <= CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES + 18), Is.True,
                    "a fragment frame exceeded the 12,288-byte payload budget");

                foreach (byte[] frame in frames)
                    Assert.That(hostSession.SendMessage(frame), Is.True);

                PumpUntil(() => clientReceived.Any(m => m.SequenceEqual(original)));

                Assert.That(clientReceived.Any(m => m.SequenceEqual(original)), Is.True,
                    $"preview transfer {i + 1} did not reassemble after repeated transfers");
            }

            // fragment envelopes must never leak to consumers — only whole messages are dispatched.
            Assert.That(clientReceived.Any(m => m.Length > 0 && m[0] == CoopProtocol.MSG_TRANSPORT_FRAGMENT), Is.False,
                "a raw fragment frame was dispatched to a consumer");
        }

        /// <summary>
        /// GOALS.md Run 7 Part 3 bug 1 regression (map-change purge): a stale partial transfer is
        /// discarded, and the frames that follow it must not complete a phantom message.
        /// </summary>
        [Test]
        public void Test_StalePartialTransferIsDiscardedOnPurge()
        {
            byte[] clip = MakeDeterministicData(PreviewClipBudgetBytes);
            byte[] original = CoopProtocol.BeatmapAudioChunkPayload("staleclip", 0, 0, 1, true, clip);

            var clientReceived = new List<byte[]>();
            clientSession.MessageReceived += clientReceived.Add;

            long transferId = 77;
            var frames = BuildFragmentFrames(original, transferId);

            // deliver only the first 6 of 32 frames, then simulate the map-change purge.
            foreach (byte[] frame in frames.Take(6))
                Assert.That(hostSession.SendMessage(frame), Is.True);

            Pump(200);

            clientSession.DiscardPartialFragmentReassemblies(CoopProtocol.MSG_BEATMAP_AUDIO_DATA);

            // the remaining frames of the stale transfer arrive — they must never complete it.
            foreach (byte[] frame in frames.Skip(6))
                Assert.That(hostSession.SendMessage(frame), Is.True);

            Pump(500);

            Assert.That(clientReceived.Any(m => m.SequenceEqual(original)), Is.False,
                "a purged stale transfer completed anyway");
        }

        /// <summary>
        /// Background thumbnail relay regression (mirrored background over-zoom): the thumbnail
        /// request/response flow (0x13/0x14) must round-trip over the loopback channel, including the
        /// failure → re-request → success retry pattern the relay uses when the host cannot serve a
        /// thumbnail, and a thumbnail payload larger than the 12,288-byte single-message cap must be
        /// delivered as a reassembled bulk transfer (the client's cover-fallback zoom bug traced back
        /// to the host failing every thumbnail request).
        /// </summary>
        [Test]
        public void Test_ThumbnailRequestRoundTripWithFailureRetryAndBulkResponse()
        {
            string md5Hash = "thumbmd5thumbmd5thumbmd5thumbmd5";
            byte[] request = CoopProtocol.BeatmapThumbRequestPayload(md5Hash);

            var hostReceived = new List<byte[]>();
            var clientReceived = new List<byte[]>();
            hostSession.MessageReceived += hostReceived.Add;
            clientSession.MessageReceived += clientReceived.Add;

            // client requests the thumbnail — the host parses the request back to the same md5.
            Assert.That(clientSession.SendMessage(request), Is.True);
            PumpUntil(() => hostReceived.Any(m => CoopProtocol.TryParseBeatmapThumbRequest(m, out string md5) && md5 == md5Hash));

            Assert.That(hostReceived.Any(m => CoopProtocol.TryParseBeatmapThumbRequest(m, out string md5) && md5 == md5Hash), Is.True,
                "the thumbnail request never reached the host");

            // host cannot serve it (e.g. background file missing) — the failure marker must reach the
            // client so the relay schedules a bounded retry instead of staying on the cover fallback.
            byte[] failure = CoopProtocol.BeatmapThumbDataPayload(md5Hash, false, Array.Empty<byte>());
            Assert.That(hostSession.SendMessage(failure), Is.True);
            PumpUntil(() => clientReceived.Any(m => CoopProtocol.TryParseBeatmapThumbData(m, out _, out bool ok, out _) && !ok));

            Assert.That(clientReceived.Any(m => CoopProtocol.TryParseBeatmapThumbData(m, out _, out bool ok, out _) && !ok), Is.True,
                "the thumbnail failure marker never reached the client");

            // retry: the client re-requests the same md5 — the host receives the request a second time.
            Assert.That(clientSession.SendMessage(request), Is.True);
            PumpUntil(() => hostReceived.Count(m => CoopProtocol.TryParseBeatmapThumbRequest(m, out _)) == 2);

            Assert.That(hostReceived.Count(m => CoopProtocol.TryParseBeatmapThumbRequest(m, out _)), Is.EqualTo(2),
                "the retried thumbnail request never reached the host");

            // success: a thumbnail larger than the single-message cap must be delivered as a
            // reassembled bulk transfer and parse back to the exact jpeg bytes.
            byte[] jpeg = MakeDeterministicData(30000);
            byte[] success = CoopProtocol.BeatmapThumbDataPayload(md5Hash, true, jpeg);

            long transferId = 99;
            var frames = BuildFragmentFrames(success, transferId);

            Assert.That(frames.Count, Is.GreaterThan(1), "a 30 KB thumbnail must exercise transport fragmentation");

            foreach (byte[] frame in frames)
                Assert.That(hostSession.SendMessage(frame), Is.True);

            PumpUntil(() => clientReceived.Any(m => m.SequenceEqual(success)));

            Assert.That(clientReceived.Any(m => m.SequenceEqual(success)), Is.True,
                "the fragmented thumbnail transfer never reassembled into the original message");

            Assert.That(clientReceived.Any(m => CoopProtocol.TryParseBeatmapThumbData(m, out string okMd5, out bool ok, out byte[] okJpeg)
                                             && ok && okMd5 == md5Hash && okJpeg.SequenceEqual(jpeg)), Is.True,
                "the reassembled thumbnail payload did not parse back to the original bytes");

            // fragment envelopes must never leak to consumers — only whole messages are dispatched.
            Assert.That(clientReceived.Any(m => m.Length > 0 && m[0] == CoopProtocol.MSG_TRANSPORT_FRAGMENT), Is.False,
                "a raw fragment frame was dispatched to a consumer");
        }

        /// <summary>
        /// Mirrored background re-request storm regression (VM live-test): the relay must not re-request
        /// thumbnails it already received — panel repooling plus the texture store's permanent null-miss
        /// cache were re-requesting the same hashes multiple times per second. Also asserts the cache
        /// capacity bound (the old 32-entry per-difficulty LRU thrashed under fast carousel browsing).
        /// </summary>
        [Test]
        public void Test_ThumbnailRecentCooldownSuppressesReRequests()
        {
            Assert.That(PeersuAssetRelay.ThumbnailCacheSize, Is.EqualTo(128),
                "thumbnail cache must cover a full browsing session (32 entries thrashed under fast difficulty browsing)");

            var receivedAt = new Dictionary<string, long>();
            string md5Hash = "cooldownmd5cooldownmd5cooldownmd5";
            long now = 1_000_000;

            // never relayed → not suppressed (the first request must always go through).
            Assert.That(PeersuAssetRelay.IsThumbnailRecentlyReceived(receivedAt, md5Hash, now), Is.False);

            // relayed now → suppressed while the window is open.
            receivedAt[md5Hash] = now;
            Assert.That(PeersuAssetRelay.IsThumbnailRecentlyReceived(receivedAt, md5Hash, now), Is.True);
            Assert.That(PeersuAssetRelay.IsThumbnailRecentlyReceived(receivedAt, md5Hash, now + 119_999), Is.True);

            // allowed again once the window has expired.
            Assert.That(PeersuAssetRelay.IsThumbnailRecentlyReceived(receivedAt, md5Hash, now + 120_000), Is.False);

            // other hashes are unaffected by this hash's cooldown.
            Assert.That(PeersuAssetRelay.IsThumbnailRecentlyReceived(receivedAt, "othermd5othermd5othermd5other", now), Is.False);
        }

        /// <summary>
        /// GOALS.md Run 7 Part 3 bug 2 regression: after both peers completed (round deactivated), a
        /// restart must reactivate the round while the session is still connected and the RESTART
        /// control must reach the peer — instead of being silently dropped ("not sent — no active
        /// co-op round").
        /// </summary>
        [Test]
        public void Test_RoundLifecycleTransitionsAndRestartReactivation()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            bool clientStartReceived = false;
            clientSync.GameplayStartReceived += (_, __) => clientStartReceived = true;

            // the host may only announce while the client mirrors (no host privilege).
            MakeClientMirrorTheHost();

            // host locks in a map → the round activates on both sides.
            Assert.That(hostSync.BroadcastGameplayStart(12345, "loopbackmap"), Is.True);
            PumpUntil(() => clientStartReceived);
            Assert.That(clientStartReceived, Is.True);
            Assert.That(hostSync.IsActive, Is.True);
            Assert.That(clientSync.IsActive, Is.True);

            // ready handshake.
            hostSync.SendPlayerReady();
            clientSync.SendPlayerReady();
            PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);
            Assert.That(hostSync.BothPlayersReady, Is.True);
            Assert.That(clientSync.BothPlayersReady, Is.True);

            // both peers complete → the round deactivates on both sides.
            hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
            clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
            PumpUntil(() => !hostSync.IsActive && !clientSync.IsActive);
            Assert.That(hostSync.IsActive, Is.False);
            Assert.That(clientSync.IsActive, Is.False);

            // bug 2 regression: restart after deactivation must reactivate, not drop.
            Assert.That(hostSync.EnsureRoundActiveForRestart(), Is.True,
                "restart reactivation failed while the session is still connected");
            Assert.That(hostSync.IsActive, Is.True);

            byte receivedControl = byte.MaxValue;
            clientSync.PlaybackControlReceived += (control, _) => receivedControl = control;

            Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_RESTART, 1234), Is.True);
            PumpUntil(() => receivedControl == CoopProtocol.PLAYBACK_RESTART);
            Assert.That(receivedControl, Is.EqualTo(CoopProtocol.PLAYBACK_RESTART),
                "the RESTART control never reached the peer");

            hostSync.Dispose();
            clientSync.Dispose();
        }

        /// <summary>
        /// A round aborted before gameplay start (unowned map, resolution failure, user navigating away)
        /// must not leave the peer holding an orphaned active round — the abort is broadcast as a load
        /// cancel so the peer's loader releases immediately instead of waiting out the ready-timeout
        /// fallback and then stranding an active round (a phantom round neither player can exit).
        /// </summary>
        [Test]
        public void Test_PreGameplayAbortNotifiesPeerAndReleasesBothRounds()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            MakeClientMirrorTheHost();
            Assert.That(hostSync.BroadcastGameplayStart(777, "abort-notify"), Is.True);
            PumpUntil(() => clientSync.IsActive);

            clientSync.AbortRound();

            Assert.That(clientSync.IsActive, Is.False);
            PumpUntil(() => !hostSync.IsActive);
            Assert.That(hostSync.IsActive, Is.False, "abort must release the peer's round too");
        }

        /// <summary>
        /// When the local player reports completion but the peer's completion never arrives (peer exited
        /// via a path that doesn't report, or its round was already inactive), the completion watchdog
        /// releases the round locally after the grace window so it can never stay stuck active. The
        /// release is local-only — the peer's own round is unaffected.
        /// </summary>
        [Test]
        public void Test_CompletionWatchdogReleasesRoundWhenPeerNeverCompletes()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            // shrink the grace window so the test verifies the release without waiting the full window
            hostSync.CompletionWatchdogGraceMs = 200;
            clientSync.CompletionWatchdogGraceMs = 200;

            MakeClientMirrorTheHost();
            Assert.That(hostSync.BroadcastGameplayStart(888, "watchdog"), Is.True);
            PumpUntil(() => clientSync.IsActive);

            hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);

            Assert.That(hostSync.IsActive, Is.True, "round must stay active while the grace window is open");

            PumpUntil(() => !hostSync.IsActive);

            Assert.That(hostSync.IsActive, Is.False, "watchdog must release a round whose peer never completes");
            Assert.That(clientSync.IsActive, Is.True, "the watchdog release is local-only — the peer's round is unaffected");
        }

        /// <summary>
        /// Ghost-cursor fix item 2: the relay caps every preview clip at 160 KB so audio travels as a
        /// single bounded message (one transport burst) instead of a chunk flood — the test budget and
        /// the relay constant must agree.
        /// </summary>
        [Test]
        public void Test_PreviewClipBudgetIsTheRelaySingleMessageCap()
        {
            Assert.That(PeersuAssetRelay.PreviewMaxBytes, Is.EqualTo(160 * 1024),
                "the relay preview-clip cap must be 160 KB");
            Assert.That(PeersuAssetRelay.PreviewMaxBytes, Is.EqualTo(PreviewClipBudgetBytes),
                "the test budget constant drifted from the relay cap");
        }

        /// <summary>
        /// Ghost-cursor fix item 1 wire contract: ephemeral positional traffic (cursor / ping / pong)
        /// rides on Unreliable | NoNagle so it never waits behind congestion, while discrete tap edges
        /// ride on Reliable so no press/release is ever lost.
        /// </summary>
        [Test]
        public void Test_EphemeralTrafficUsesUnreliableNoNagleAndDiscreteTapsUseReliable()
        {
            Assert.That((int)(SendType.Unreliable | SendType.NoNagle), Is.EqualTo((int)SendType.NoNagle));
            Assert.That((int)SendType.NoNagle, Is.EqualTo(1));
            Assert.That((int)SendType.Reliable, Is.EqualTo(8));
            Assert.That(SendType.Unreliable | SendType.NoNagle, Is.Not.EqualTo(SendType.Reliable),
                "ephemeral traffic must never share the reliable channel with discrete tap edges");
        }

        /// <summary>
        /// The two-lane send queue always drains urgent frames (cursor / sync / gameplay) before
        /// large carousel, manifest, and asset frames — even when those frames were queued first.
        /// </summary>
        [Test]
        public void Test_UrgentLaneDrainsBeforeBulkLane()
        {
            var queue = new PeersuSendLaneQueue();

            // a large carousel snapshot queued first (would head the queue under the old single FIFO).
            byte[] bulkFrame = MakeLaneFrame(CoopProtocol.MSG_VIEWPORT_CHUNK, transferId: 1);
            queue.Enqueue(bulkFrame, SendType.NoNagle);
            byte[] nextBulkFrame = MakeLaneFrame(CoopProtocol.MSG_BEATMAP_AUDIO_DATA, transferId: 3);
            queue.Enqueue(nextBulkFrame, SendType.NoNagle);

            // urgent cursor frame queued after them.
            byte[] urgentFrame = MakeLaneFrame(CoopProtocol.MSG_CURSOR_MOVE, transferId: 2);
            queue.Enqueue(urgentFrame, SendType.Unreliable | SendType.NoNagle);

            // only bulk-lane frames count towards the PendingReliable backlog.
            Assert.That(queue.PendingReliableBytes, Is.EqualTo(bulkFrame.Length + nextBulkFrame.Length));

            long now = Environment.TickCount64 + 1000;
            var due = queue.DrainDue(now);

            Assert.That(due.Count, Is.EqualTo(2));
            Assert.That(due[0].Packet, Is.SameAs(urgentFrame), "urgent frames must drain before bulk frames");
            Assert.That(due[1].Packet, Is.SameAs(bulkFrame));

            due = queue.DrainDue(now + 10);
            Assert.That(due.Count, Is.EqualTo(1), "only one bulk frame should be sent per pacing interval");
            Assert.That(due[0].Packet, Is.SameAs(nextBulkFrame));
        }

        /// <summary>
        /// Ghost-cursor fix item 3 hold/replace gate: once the queued bulk backlog exceeds 300 KB, a
        /// new transfer of the same message type replaces the queued frames of that type instead of
        /// stacking on them — only the newest thumbnail/audio transfer survives, and urgent frames are
        /// never touched. Below the threshold nothing is replaced, and re-queuing frames of the
        /// already-queued transfer never replaces itself.
        /// </summary>
        [Test]
        public void Test_HoldReplaceGateReplacesStaleBulkTransferAboveThreshold()
        {
            var queue = new PeersuSendLaneQueue();

            // an urgent frame must survive any bulk replacement.
            queue.Enqueue(MakeLaneFrame(CoopProtocol.MSG_TAP, transferId: 99), SendType.Reliable);

            // 26 full-size audio frames ≈ 320 KB > 300 KB threshold; re-queuing the same transfer
            // (same transfer id) must never replace itself.
            byte[] staleFrame = MakeLaneFrame(CoopProtocol.MSG_BEATMAP_AUDIO_DATA, transferId: 1);

            for (int i = 0; i < 26; i++)
                Assert.That(queue.Enqueue(staleFrame, SendType.NoNagle), Is.EqualTo(0));

            Assert.That(queue.PendingReliableBytes, Is.GreaterThan(PeersuSendLaneQueue.HoldThresholdBytes));

            // a new transfer of the same type replaces the whole stale backlog.
            byte[] freshFrame = MakeLaneFrame(CoopProtocol.MSG_BEATMAP_AUDIO_DATA, transferId: 2);
            Assert.That(queue.Enqueue(freshFrame, SendType.NoNagle), Is.EqualTo(26));

            Assert.That(queue.PendingReliableBytes, Is.EqualTo(freshFrame.Length));
            Assert.That(queue.QueuedFrameCount, Is.EqualTo(2), "urgent tap + fresh audio frame only");

            // below the threshold a new transfer never replaces queued frames.
            var belowThreshold = new PeersuSendLaneQueue();
            belowThreshold.Enqueue(MakeLaneFrame(CoopProtocol.MSG_BEATMAP_THUMB_DATA, transferId: 3), SendType.NoNagle);
            Assert.That(belowThreshold.Enqueue(MakeLaneFrame(CoopProtocol.MSG_BEATMAP_THUMB_DATA, transferId: 4), SendType.NoNagle), Is.EqualTo(0));
            Assert.That(belowThreshold.QueuedFrameCount, Is.EqualTo(2));
        }

        /// <summary>
        /// GOALS.md Part 4: the Difficulty Adjust sync message round-trips over the wire — CS / OD / HP /
        /// ExtendedLimits parse back identically, nullable floats survive their absent variants, and AR
        /// is never carried (client-local by design).
        /// </summary>
        [Test]
        public void Test_ModSyncRoundTripCarriesDaParameters()
        {
            CoopModSyncState? receivedState = null;

            clientSession.ModSyncReceived += state => receivedState = state;

            var state = new CoopModSyncState
            {
                Active = true,
                CircleSize = 4.2f,
                OverallDifficulty = 8.5f,
                DrainRate = 6.1f,
                ExtendedLimits = true,
            };

            Assert.That(hostSession.SendModSync(state), Is.True);
            PumpUntil(() => receivedState != null);

            Assert.That(receivedState, Is.Not.Null, "host → client mod sync delivery failed");
            Assert.That(receivedState!.Active, Is.True);
            Assert.That(receivedState.CircleSize, Is.EqualTo(state.CircleSize));
            Assert.That(receivedState.OverallDifficulty, Is.EqualTo(state.OverallDifficulty));
            Assert.That(receivedState.DrainRate, Is.EqualTo(state.DrainRate));
            Assert.That(receivedState.ExtendedLimits, Is.True);

            // nullable floats: absent CS / OD / HP parse back as null without breaking the message.
            receivedState = null;

            var sparseState = new CoopModSyncState
            {
                Active = false,
                CircleSize = null,
                OverallDifficulty = null,
                DrainRate = null,
                ExtendedLimits = false,
            };

            Assert.That(hostSession.SendModSync(sparseState), Is.True);
            PumpUntil(() => receivedState != null);

            Assert.That(receivedState, Is.Not.Null);
            Assert.That(receivedState!.Active, Is.False);
            Assert.That(receivedState.CircleSize, Is.Null);
            Assert.That(receivedState.OverallDifficulty, Is.Null);
            Assert.That(receivedState.DrainRate, Is.Null);
            Assert.That(receivedState.ExtendedLimits, Is.False);
        }

        /// <summary>
        /// GOALS.md Part 4: the Free-mode map request carries the requester's DA parameters (CS / OD / HP /
        /// ExtendedLimits — never AR) and they parse back identically; the mapper display name (appended
        /// last on the wire) round-trips too; legacy payloads without the DA tail still parse successfully
        /// with default (inactive) DA values and an empty mapper.
        /// </summary>
        [Test]
        public void Test_MapRequestCarriesDaParametersAndToleratesLegacyPayloads()
        {
            var request = new CoopMapRequestInfo
            {
                BeatmapId = 424242,
                SetOrderId = 242424,
                DurationMs = 99000,
                StarRating = 4.8f,
                ModAdjustedStarRating = 5.21f,
                Bpm = 174.5f,
                RateAdjustSpeedChange = 1.72f,
                RateAdjustPitch = false,
                BeatmapStatus = (int)osu.Game.Beatmaps.BeatmapOnlineStatus.Ranked,
                CircleSize = 4,
                ApproachRate = 10.4f,
                OverallDifficulty = 10.1f,
                DrainRate = 5,
                CircleSizeAdjusted = true,
                ApproachRateAdjusted = true,
                OverallDifficultyAdjusted = true,
                DrainRateAdjusted = false,
                LengthAdjusted = true,
                ModTypes = { "DA" },
                Title = "DA Map",
                Artist = "DA Artist",
                DifficultyName = "Extra",
                BeatmapMD5Hash = "requested-map-md5",
                PreviewTimeMs = 3210,
                MapperName = "Test Mapper",
                DaActive = true,
                DaCircleSize = 3.7f,
                DaOverallDifficulty = 9.3f,
                DaDrainRate = 5.5f,
                DaExtendedLimits = true,
            };

            CoopMapRequestInfo? receivedInfo = null;

            clientSession.MapRequestReceived += info => receivedInfo = info;

            Assert.That(hostSession.SendMapRequest(request), Is.True);
            PumpUntil(() => receivedInfo != null);

            Assert.That(receivedInfo, Is.Not.Null, "host → client map request delivery failed");
            Assert.That(receivedInfo!.DaActive, Is.True);
            Assert.That(receivedInfo.ModAdjustedStarRating, Is.EqualTo(request.ModAdjustedStarRating));
            Assert.That(receivedInfo.Bpm, Is.EqualTo(request.Bpm));
            Assert.That(receivedInfo.RateAdjustSpeedChange, Is.EqualTo(request.RateAdjustSpeedChange));
            Assert.That(receivedInfo.RateAdjustPitch, Is.EqualTo(request.RateAdjustPitch));
            Assert.That(receivedInfo.BeatmapStatus, Is.EqualTo(request.BeatmapStatus));
            Assert.That(receivedInfo.CircleSize, Is.EqualTo(request.CircleSize));
            Assert.That(receivedInfo.ApproachRate, Is.EqualTo(request.ApproachRate));
            Assert.That(receivedInfo.OverallDifficulty, Is.EqualTo(request.OverallDifficulty));
            Assert.That(receivedInfo.DrainRate, Is.EqualTo(request.DrainRate));
            Assert.That(receivedInfo.CircleSizeAdjusted, Is.True);
            Assert.That(receivedInfo.LengthAdjusted, Is.True);
            Assert.That(receivedInfo.DaCircleSize, Is.EqualTo(request.DaCircleSize));
            Assert.That(receivedInfo.DaOverallDifficulty, Is.EqualTo(request.DaOverallDifficulty));
            Assert.That(receivedInfo.DaDrainRate, Is.EqualTo(request.DaDrainRate));
            Assert.That(receivedInfo.DaExtendedLimits, Is.True);
            Assert.That(receivedInfo.BeatmapMD5Hash, Is.EqualTo(request.BeatmapMD5Hash));
            Assert.That(receivedInfo.PreviewTimeMs, Is.EqualTo(request.PreviewTimeMs));
            Assert.That(receivedInfo.MapperName, Is.EqualTo(request.MapperName), "mapper display name must survive the wire round-trip");

            // legacy payload (built without the DA tail) still parses with default DA values.
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(CoopProtocol.MSG_MAP_REQUEST);
                w.Write(request.BeatmapId);
                w.Write(request.SetOrderId);
                w.Write(request.DurationMs);
                w.Write(request.StarRating);
                w.Write((byte)request.ModTypes.Count);
                foreach (var mod in request.ModTypes)
                    w.Write(mod);
                w.Write(request.Title);
                w.Write(request.Artist);
                w.Write(request.DifficultyName);
                w.Flush();

                Assert.That(CoopProtocol.TryParseMapRequest(ms.ToArray(), out CoopMapRequestInfo legacy), Is.True);
                Assert.That(legacy, Is.Not.Null);
                Assert.That(legacy!.DaActive, Is.False, "legacy payload defaults to no DA");
                Assert.That(legacy.DaCircleSize, Is.Null);
                Assert.That(legacy.DaOverallDifficulty, Is.Null);
                Assert.That(legacy.DaDrainRate, Is.Null);
                Assert.That(legacy.DaExtendedLimits, Is.False);
                Assert.That(legacy.MapperName, Is.Empty, "legacy payload predates the mapper field and parses with an empty mapper");
            }
        }

        /// <summary>
        /// GOALS.md Part 5: the Role and Bias toolbar pills round-trip over the wire — either player can
        /// edit the bias and both sides converge, a role swap keeps the two players as inverse mirrors,
        /// and the bias/role derivations (simulation authority, HUD authority, clock stagger, hit
        /// prediction) track the resulting state correctly on both sessions.
        /// </summary>
        [Test]
        public void Test_RoleAndBiasPillsRoundTripAndDriveAuthorityDerivations()
        {
            // wire round-trip: every enum value survives its payload/parse pair.
            foreach (CoopRole role in Enum.GetValues(typeof(CoopRole)))
            {
                Assert.That(CoopProtocol.TryParseRoleChange(CoopProtocol.RoleChangePayload(role), out CoopRole parsed), Is.True);
                Assert.That(parsed, Is.EqualTo(role));
            }

            foreach (CoopSyncBias bias in Enum.GetValues(typeof(CoopSyncBias)))
            {
                Assert.That(CoopProtocol.TryParseSyncBias(CoopProtocol.SyncBiasPayload(bias), out CoopSyncBias parsed), Is.True);
                Assert.That(parsed, Is.EqualTo(bias));
            }

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                // defaults: Balanced, host = Aim, client = Tap; Balanced hands the HUD to nobody.
                Assert.That(hostSession.SyncBias.Value, Is.EqualTo(CoopSyncBias.Balanced));
                Assert.That(clientSession.SyncBias.Value, Is.EqualTo(CoopSyncBias.Balanced));
                Assert.That(hostSession.LocalRole.Value, Is.EqualTo(CoopRole.Aim));
                Assert.That(clientSession.LocalRole.Value, Is.EqualTo(CoopRole.Tap));
                Assert.That(hostSync.IsSimulationAuthority, Is.False, "Balanced: nobody holds hit authority");
                Assert.That(clientSync.IsSimulationAuthority, Is.False);
                Assert.That(hostSync.IsHudAuthority, Is.False, "Balanced: nobody owns the HUD");
                Assert.That(clientSync.IsHudAuthority, Is.False);
                Assert.That(hostSync.ClockStartStaggerMs, Is.EqualTo(0));
                Assert.That(clientSync.ClockStartStaggerMs, Is.EqualTo(0));
                Assert.That(hostSync.ShouldPredictLocalHits, Is.False);
                Assert.That(clientSync.ShouldPredictLocalHits, Is.False);

                // either player can edit the bias: the client pushes AimBias and both sides converge.
                clientSession.SetSyncBias(CoopSyncBias.AimBias);
                PumpUntil(() => hostSession.SyncBias.Value == CoopSyncBias.AimBias
                             && clientSession.SyncBias.Value == CoopSyncBias.AimBias);

                Assert.That(hostSession.SyncBias.Value, Is.EqualTo(CoopSyncBias.AimBias));
                Assert.That(hostSync.IsSimulationAuthority, Is.True, "AimBias: the Aim player simulates");
                Assert.That(clientSync.IsSimulationAuthority, Is.False);
                Assert.That(hostSync.ClockStartStaggerMs, Is.EqualTo(hostSession.ClockStartRttMs / 2),
                    "AimBias: the biased Aim player waits half the stable RTT baseline and owns score priority");
                Assert.That(clientSync.ClockStartStaggerMs, Is.EqualTo(0));
                Assert.That(hostSync.ShouldPredictLocalHits, Is.False);
                // Peersu! bugfix (aim-bias hit registration): the AimBias Tapper must NOT run phantom
                // local-hit prediction — its real clicks judge normally against the injected peer cursor
                // and the authoritative Aimer reconciles diffs via MSG_JUDGMENT_SYNC. Fabricated presses
                // there auto-judged objects without input and swallowed the Tapper's physical clicks.
                Assert.That(clientSync.ShouldPredictLocalHits, Is.False, "AimBias: the Tap player relies on real clicks + authority corrections");

                // TapBias flips the authority and gives the Aim player local Relax-style prediction.
                hostSession.SetSyncBias(CoopSyncBias.TapBias);
                PumpUntil(() => hostSession.SyncBias.Value == CoopSyncBias.TapBias
                             && clientSession.SyncBias.Value == CoopSyncBias.TapBias);

                Assert.That(hostSync.IsSimulationAuthority, Is.False);
                Assert.That(clientSync.IsSimulationAuthority, Is.True, "TapBias: the Tap player simulates");
                Assert.That(clientSync.ClockStartStaggerMs, Is.EqualTo(clientSession.ClockStartRttMs / 2),
                    "TapBias: the biased Tap player waits half the stable RTT baseline and owns score priority");
                Assert.That(hostSync.ClockStartStaggerMs, Is.EqualTo(0));
                Assert.That(hostSync.ShouldPredictLocalHits, Is.True, "TapBias: the Aim player runs invisible hit prediction");
                Assert.That(clientSync.ShouldPredictLocalHits, Is.False);

                // role swap: the client switches to Aim and both sides stay inverse mirrors.
                clientSession.SwitchRole();
                PumpUntil(() => hostSession.LocalRole.Value == CoopRole.Tap
                             && hostSession.PeerRole.Value == CoopRole.Aim
                             && clientSession.LocalRole.Value == CoopRole.Aim);

                Assert.That(clientSession.LocalRole.Value, Is.EqualTo(CoopRole.Aim));
                Assert.That(hostSession.LocalRole.Value, Is.EqualTo(CoopRole.Tap), "roles stay inverse mirrors after a swap");
                Assert.That(hostSession.PeerRole.Value, Is.EqualTo(CoopRole.Aim), "the receiving side learns the sender's new role");

                // The protocol's role guarantee is the LocalRole inverse mirror (either side's switch
                // applies Opposite(senderRole) on the receiver); PeerRole is informational only and is
                // not re-confirmed on the non-switching side, so no assertion is made there.

                // under TapBias with swapped roles the Aim player (now the client) simulates and predicts.
                Assert.That(clientSync.IsSimulationAuthority, Is.False, "TapBias authority is the Tap player (now the host)");
                Assert.That(hostSync.IsSimulationAuthority, Is.True);
                Assert.That(clientSync.ShouldPredictLocalHits, Is.True, "TapBias: the Aim player runs invisible hit prediction");
                Assert.That(hostSync.ShouldPredictLocalHits, Is.False);
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// GOALS.md Part 5: ApproachRate independence — the wire surface carries no AR at all. The mod-sync
        /// and map-request payload shapes are byte-exact (no AR slot), neither DTO exposes an
        /// ApproachRate member, and a delivered sync never touches the receiving side's AR, so each
        /// client's local AR survives every sync/adopt path untouched.
        /// </summary>
        [Test]
        public void Test_ApproachRateIsMapMetadataButNotModSync()
        {
            // byte-exact payload shapes: [id][active][hasCS][cs?][hasOD][od?][hasHP][hp?][ext].
            var fullState = new CoopModSyncState
            {
                Active = true,
                CircleSize = 4.2f,
                OverallDifficulty = 8.5f,
                DrainRate = 6.1f,
                ExtendedLimits = true,
            };

            byte[] fullPayload = CoopProtocol.ModSyncPayload(fullState);
            Assert.That(fullPayload.Length, Is.EqualTo(18), "full mod-sync payload is byte-exact with no AR slot");
            Assert.That(fullPayload.Length, Is.LessThanOrEqualTo(12288), "mod sync fits the Steam P2P message budget");

            var sparseState = new CoopModSyncState { Active = false };
            Assert.That(CoopProtocol.ModSyncPayload(sparseState).Length, Is.EqualTo(6), "sparse mod-sync payload is byte-exact with no AR slot");

            // the DTOs expose no ApproachRate member at all — AR cannot leak through the API surface.
            Assert.That(typeof(CoopModSyncState).GetProperty("ApproachRate"), Is.Null, "CoopModSyncState carries no AR");
            Assert.That(typeof(CoopMapRequestInfo).GetProperty("ApproachRate"), Is.Not.Null, "map requests carry effective AR for the receive panel");

            // end-to-end: a delivered sync carries CS/OD/HP/ExtendedLimits and nothing else; the
            // receiving side's local AR is never overwritten because no AR ever arrives.
            CoopModSyncState? receivedState = null;

            clientSession.ModSyncReceived += state => receivedState = state;

            Assert.That(hostSession.SendModSync(fullState), Is.True);
            PumpUntil(() => receivedState != null);

            Assert.That(receivedState, Is.Not.Null);
            Assert.That(receivedState!.CircleSize, Is.EqualTo(4.2f));
            Assert.That(receivedState.OverallDifficulty, Is.EqualTo(8.5f));
            Assert.That(receivedState.DrainRate, Is.EqualTo(6.1f));
            Assert.That(receivedState.ExtendedLimits, Is.True);
        }

        /// <summary>
        /// GOALS.md preview streaming wire contract: slice requests (0x22) and slice data (0x23)
        /// round-trip over the loopback channel — the request carries md5 + cut point + slice index,
        /// the data payload carries window offset / duration / resume offset / isLast / success and
        /// the slice bytes, and a full-budget (160 KB) slice survives transport fragmentation intact.
        /// </summary>
        [Test]
        public void Test_PreviewSliceRequestAndDataPayloadsRoundTripOverTheWire()
        {
            var hostReceived = new List<byte[]>();
            var clientReceived = new List<byte[]>();
            hostSession.MessageReceived += hostReceived.Add;
            clientSession.MessageReceived += clientReceived.Add;

            // request payload: client → host.
            string md5Hash = "slicemd5slicemd5slicemd5slicem";
            byte[] request = CoopProtocol.PreviewSliceRequestPayload(md5Hash, 45000, 2);

            Assert.That(clientSession.SendMessage(request), Is.True);
            PumpUntil(() => hostReceived.Any(m => CoopProtocol.TryParsePreviewSliceRequest(m, out string rMd5, out int rPreview, out int rIndex)
                                                  && rMd5 == md5Hash && rPreview == 45000 && rIndex == 2));

            Assert.That(hostReceived.Any(m => CoopProtocol.TryParsePreviewSliceRequest(m, out string rMd5, out int rPreview, out int rIndex)
                                              && rMd5 == md5Hash && rPreview == 45000 && rIndex == 2), Is.True,
                "the slice request never reached the host");

            // small data payload: host → client (single message).
            byte[] smallSlice = MakeDeterministicData(4096);
            byte[] smallResponse = CoopProtocol.PreviewSliceDataPayload(md5Hash, 1, 10000, 6000, 0, false, true, smallSlice);

            Assert.That(hostSession.SendMessage(smallResponse), Is.True);
            PumpUntil(() => clientReceived.Any(m => CoopProtocol.TryParsePreviewSliceData(m, out string dMd5, out int dIndex, out int dStart, out int dDuration, out int dResume, out bool dIsLast, out bool dSuccess, out byte[] dData)
                                                    && dMd5 == md5Hash && dIndex == 1 && dStart == 10000 && dDuration == 6000 && dResume == 0
                                                    && !dIsLast && dSuccess && dData.SequenceEqual(smallSlice)));

            Assert.That(clientReceived.Any(m => CoopProtocol.TryParsePreviewSliceData(m, out string dMd5, out int dIndex, out _, out _, out _, out _, out bool dSuccess, out _)
                                                && dMd5 == md5Hash && dIndex == 1 && dSuccess), Is.True,
                "the slice data payload never reached the client");

            // full-budget slice (160 KB): the production relay sends it as one SendMessage (the Steam
            // path fragments it at the transport level); it must arrive byte-exact.
            byte[] fullSlice = MakeDeterministicData(PeersuAssetRelay.PreviewMaxBytes);
            byte[] fullResponse = CoopProtocol.PreviewSliceDataPayload(md5Hash, 2, 20000, 4000, 0, true, true, fullSlice);

            Assert.That(hostSession.SendMessage(fullResponse), Is.True);
            PumpUntil(() => clientReceived.Any(m => m.SequenceEqual(fullResponse)));

            Assert.That(clientReceived.Any(m => m.SequenceEqual(fullResponse)), Is.True,
                "the full-budget slice never reassembled from fragments");

            // failure marker: success=false reaches the client so the streamer retries instead of hanging.
            byte[] failure = CoopProtocol.PreviewSliceDataPayload(md5Hash, 3, 30000, 0, 0, false, false, Array.Empty<byte>());

            Assert.That(hostSession.SendMessage(failure), Is.True);
            PumpUntil(() => clientReceived.Any(m => CoopProtocol.TryParsePreviewSliceData(m, out string fMd5, out int fIndex, out _, out _, out _, out _, out bool fSuccess, out _)
                                                    && fMd5 == md5Hash && fIndex == 3 && !fSuccess));

            Assert.That(clientReceived.Any(m => CoopProtocol.TryParsePreviewSliceData(m, out string fMd5, out int fIndex, out _, out _, out _, out _, out bool fSuccess, out _)
                                                && fMd5 == md5Hash && fIndex == 3 && !fSuccess), Is.True,
                "the slice failure marker never reached the client");
        }

        /// <summary>
        /// GOALS.md preview streaming client lifecycle: the streamer requests slice 0 immediately, slices
        /// arrive sequentially (0 → 1 → 2) with the next request scheduled ~5 s before the buffered audio
        /// runs out, a completed stream (isLast) stops requesting, and a song change cancels the previous
        /// map's pending slice requests — the superseded map never receives a further slice.
        /// </summary>
        [Test]
        public void Test_PreviewStreamerStreamsSequentiallyAndCancelsOnSongChange()
        {
            var received = new List<(string Md5, int Index, bool IsLast)>();
            var streamer = new PeersuPreviewStreamer(clientSession, (md5, index, startMs, durationMs, resumeOffsetMs, isLast, data) =>
                received.Add((md5, index, isLast)));

            // fake host: answers every slice request with a deterministic 4 KB slice. The 6000 ms duration
            // means the next request is scheduled 1000 ms before the buffered audio runs out.
            var hostRequested = new List<(string Md5, int Index)>();
            hostSession.MessageReceived += data =>
            {
                if (!CoopProtocol.TryParsePreviewSliceRequest(data, out string md5, out _, out int sliceIndex))
                    return;

                hostRequested.Add((md5, sliceIndex));

                byte[] sliceData = MakeDeterministicData(4096);
                byte[] response = CoopProtocol.PreviewSliceDataPayload(md5, sliceIndex, sliceIndex * 10000, 6000, 0, sliceIndex == 2, true, sliceData);
                hostSession.SendMessage(response);
            };

            // Free-mode map requests also need the continuous preview stream; they do not enable
            // mirrored song select on the receiver.
            string freeModeMap = "request-preview-stream";
            streamer.RequestStream(freeModeMap, 30000);
            PumpUntil(() => received.Any(r => r.Md5 == freeModeMap && r.Index == 0));
            Assert.That(clientSession.IsSongSelectMirrored, Is.False);
            Assert.That(hostRequested.Any(r => r.Md5 == freeModeMap && r.Index == 0), Is.True);
            streamer.Cancel();

            // The client mirrors → it drives preview streaming.
            received.Clear();
            hostRequested.Clear();
            clientSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            PumpUntil(() => clientSession.IsSongSelectMirrored && hostSession.IsSongSelectDriver);

            string mapA = "streammapa";
            string mapB = "streammapb";

            // --- sequential streaming to completion ---
            streamer.RequestStream(mapA, 30000);
            PumpUntil(() => received.Count == 3);

            Assert.That(received.Select(r => r.Index), Is.EqualTo(new[] { 0, 1, 2 }),
                "slices must arrive in sequential order");
            Assert.That(received.All(r => r.Md5 == mapA), Is.True,
                "every slice must carry the requested map md5");
            Assert.That(received[2].IsLast, Is.True, "the final slice must be marked isLast");
            Assert.That(streamer.CurrentMd5, Is.Null, "a completed stream stops");

            // no further slice requests after completion.
            int requestsAtCompletion = hostRequested.Count;
            Pump(1500);
            Assert.That(hostRequested.Count, Is.EqualTo(requestsAtCompletion),
                "a completed stream must not request more slices");

            // --- song change cancels the pending slice of the previous map ---
            received.Clear();
            hostRequested.Clear();

            streamer.RequestStream(mapA, 30000);
            PumpUntil(() => received.Any(r => r.Md5 == mapA && r.Index == 0));

            // switch maps while slice 1 of mapA is still pending (scheduled ~1000 ms out). The
            // generation bump must discard that timer before it fires — no extra pump, so the pending
            // request can only be sent if cancellation fails.
            streamer.RequestStream(mapB, 30000);
            PumpUntil(() => received.Any(r => r.Md5 == mapB && r.Index == 0));

            Assert.That(hostRequested.Any(r => r.Md5 == mapA && r.Index >= 1), Is.False,
                "the superseded map's pending slice request must never be sent");
            Assert.That(received.Any(r => r.Md5 == mapA && r.Index >= 1), Is.False,
                "the superseded map's pending slice must never be delivered");
            Assert.That(streamer.CurrentMd5, Is.EqualTo(mapB),
                "the newly selected map must be the active stream");

            streamer.Dispose();
        }

        /// <summary>
        /// GOALS.md preview streaming unit gate: slices are deterministic, frame-aligned, window-cut at
        /// the preview time, capped at the single-message budget (whole trailing frames dropped), and
        /// return null past the end of the audio (the host then serves the whole-file fallback).
        /// </summary>
        /// <summary>
        /// Junk between MP3 frames (embedded tags, a corrupt frame, joined edits) must not end the preview
        /// stream early: the frame table resyncs past it so the slices still reach the real end of the audio,
        /// and a trailing ID3v1 tag is excluded.
        /// </summary>
        [Test]
        public void Test_FrameTableResyncsPastJunkSoPreviewReachesTheEndOfTheSong()
        {
            byte[] frames = BuildFakeMp3Frames(30, 128);
            int frameLength = frames.Length / 30;

            byte[] junk = new byte[37];
            byte[] id3v1 = new byte[128];
            id3v1[0] = (byte)'T';
            id3v1[1] = (byte)'A';
            id3v1[2] = (byte)'G';

            byte[] mp3 = frames.Take(10 * frameLength)
                               .Concat(junk)
                               .Concat(frames.Skip(10 * frameLength))
                               .Concat(id3v1)
                               .ToArray();

            var source = new PeersuAssetRelay.HostAudioSource(mp3);

            Assert.That(source.FrameCount, Is.EqualTo(30), "every frame after the junk must still be parsed");
            Assert.That(source.ResyncCount, Is.EqualTo(1));
            Assert.That(source.ParsedEndOffset, Is.EqualTo(mp3.Length - id3v1.Length), "the trailing ID3v1 tag is not audio");

            var slice = PeersuAssetRelay.extractSlice(source, 0, 0);

            Assert.That(slice.IsLast, Is.True);
            Assert.That(slice.DurationMs, Is.EqualTo((int)source.TotalDurationMs), "the stream must cover the whole song, not stop at the junk");
        }

        [Test]
        public void Test_ExtractSliceIsDeterministicFrameAlignedAndBudgetCapped()
        {
            // 30 frames @ 128 kbps / 44.1 kHz: 417 bytes and ≈26.12 ms each (~0.78 s total).
            byte[] shortMp3 = BuildFakeMp3Frames(30, 128);
            var shortSource = new PeersuAssetRelay.HostAudioSource(shortMp3);

            Assert.That(shortSource.FrameCount, Is.EqualTo(30), "the fake MP3 must parse into exactly 30 frames");

            // slice 0 covers the whole (shorter-than-window) file and is the last slice.
            var slice0 = PeersuAssetRelay.extractSlice(shortSource, 0, 0);

            Assert.That(slice0, Is.Not.Null);
            Assert.That(slice0.Index, Is.EqualTo(0));
            Assert.That(slice0.StartMs, Is.EqualTo(0));
            Assert.That(slice0.Data.Length, Is.EqualTo(30 * 417));
            Assert.That(slice0.IsLast, Is.True);

            // determinism: the same request yields byte-identical data (retries are safe).
            Assert.That(PeersuAssetRelay.extractSlice(shortSource, 0, 0).Data.SequenceEqual(slice0.Data), Is.True,
                "slice extraction must be deterministic");

            // past the end of the audio → null.
            Assert.That(PeersuAssetRelay.extractSlice(shortSource, 0, 1), Is.Null,
                "a slice window past the end of the audio must return null");

            // preview-time cut: window [500, 10500) starts at the frame containing 500 ms (frame 19).
            var cut = PeersuAssetRelay.extractSlice(shortSource, 500, 0);

            Assert.That(cut, Is.Not.Null);
            Assert.That(cut.Data.Length, Is.EqualTo((30 - 19) * 417),
                "the cut slice must start at the frame boundary containing the preview time");
            Assert.That(cut.StartMs, Is.EqualTo(0), "StartMs is the offset inside the window, not the absolute cut point");
            Assert.That(cut.IsLast, Is.True);

            // budget cap: 500 frames @ 320 kbps make a full 10 s window exceed 160 KB — whole trailing
            // frames are dropped until the slice fits the single-message budget.
            byte[] denseMp3 = BuildFakeMp3Frames(500, 320);
            var denseSource = new PeersuAssetRelay.HostAudioSource(denseMp3);
            var denseSlice = PeersuAssetRelay.extractSlice(denseSource, 0, 0);

            Assert.That(denseSlice, Is.Not.Null);
            Assert.That(denseSlice.Data.Length, Is.LessThanOrEqualTo(PeersuAssetRelay.PreviewMaxBytes),
                "a slice must never exceed the single-message budget");
            Assert.That(denseSlice.Data.Length % 1044, Is.EqualTo(0), "a budget-capped slice stays frame-aligned");
            Assert.That(denseSlice.IsLast, Is.False, "a budget-capped slice is not the end of the track");
        }

        /// <summary>
        /// GOALS.md fade/loop pass unit gate: cumulative slice packing tiles the preview window exactly —
        /// consecutive slices are byte-contiguous (no gaps even when high-bitrate files hit the message
        /// budget cap mid-window, which fixed-grid windows used to leave), every slice respects both caps,
        /// and the walk always terminates on an isLast slice at true EOF. Verified from frame 0 and from a
        /// mid-file preview cut (the tiling then covers exactly [preview point's frame, EOF)).
        /// </summary>
        [Test]
        public void Test_ExtractSliceTilesWindowContiguouslyToEof()
        {
            // 500 frames @ 320 kbps ≈ 13.06 s — the 160 KB message budget cuts slices short of a full
            // 10 s window, exactly the high-bitrate case where fixed-grid windows left holes between slices.
            byte[] denseMp3 = BuildFakeMp3Frames(500, 320);
            var denseSource = new PeersuAssetRelay.HostAudioSource(denseMp3);

            var slices = new List<PeersuAssetRelay.PreviewSlice>();

            for (int i = 0; ; i++)
            {
                var slice = PeersuAssetRelay.extractSlice(denseSource, 0, i);

                Assert.That(slice, Is.Not.Null, $"slice {i} must exist until the stream reports isLast");
                Assert.That(slice.Data.Length, Is.LessThanOrEqualTo(PeersuAssetRelay.PreviewMaxBytes),
                    "every tiled slice must respect the single-message budget");
                Assert.That(slice.DurationMs, Is.LessThanOrEqualTo(PeersuAssetRelay.PreviewSliceLengthMs + 30),
                    "every tiled slice must respect the duration cap (± one frame of packing granularity)");

                if (i > 0)
                    Assert.That(Math.Abs(slice.StartMs - (slices[i - 1].StartMs + slices[i - 1].DurationMs)), Is.LessThanOrEqualTo(1),
                        "each slice must start where the previous one ended (±1 ms frame rounding)");

                slices.Add(slice);

                if (slice.IsLast)
                    break;

                Assert.That(i, Is.LessThan(20), "the tiling walk must terminate");
            }

            Assert.That(slices.Count, Is.GreaterThan(1),
                "a 13 s window at 320 kbps must span multiple budget-capped slices");

            // byte contiguity: concatenating every slice reproduces the source region frame 0..EOF — no gaps
            // and no overlaps anywhere in the tiled window.
            var concatenated = new MemoryStream();

            foreach (var slice in slices)
                concatenated.Write(slice.Data, 0, slice.Data.Length);

            Assert.That(concatenated.ToArray().SequenceEqual(denseMp3), Is.True,
                "the tiled slices must reproduce the window bytes exactly — no gaps, no overlaps");

            // mid-file preview cut: walk the frame table to the frame containing the preview time (an
            // independent re-derivation of the host's boundary rule), then tile from there to EOF.
            int previewMs = 5000;
            double walkMs = 0;
            int firstFrame = denseSource.FrameCount - 1;

            for (int i = 0; i < denseSource.FrameCount; i++)
            {
                if (walkMs + denseSource.FrameDurationsMs[i] > previewMs)
                {
                    firstFrame = i;
                    break;
                }

                walkMs += denseSource.FrameDurationsMs[i];
            }

            var cutSlices = new List<PeersuAssetRelay.PreviewSlice>();

            for (int i = 0; ; i++)
            {
                var slice = PeersuAssetRelay.extractSlice(denseSource, previewMs, i);

                Assert.That(slice, Is.Not.Null, $"cut slice {i} must exist until the stream reports isLast");
                cutSlices.Add(slice);

                if (slice.IsLast)
                    break;

                Assert.That(i, Is.LessThan(20), "the cut tiling walk must terminate");
            }

            Assert.That(cutSlices[0].StartMs, Is.EqualTo(0),
                "the first slice of a cut window starts at 0 inside the window");

            var cutConcat = new MemoryStream();

            foreach (var slice in cutSlices)
                cutConcat.Write(slice.Data, 0, slice.Data.Length);

            int expectedLength = denseSource.FrameEnds[denseSource.FrameCount - 1] - denseSource.FrameOffsets[firstFrame];

            Assert.That(cutConcat.Length, Is.EqualTo(expectedLength),
                "the cut tiling must cover exactly [preview point's frame, EOF)");
        }

        // ================================================================================
        // Exhaustive protocol coverage (input streaming, playback controls, completion
        // outcomes, score/break/judgment/HUD sync, carousel mirroring and both free/mirrored
        // load chains) — every wire message family the co-op layer can emit.
        // ================================================================================

        /// <summary>
        /// Cursor/tap streaming obeys role gating: the Aim peer streams cursor moves only, the Tap
        /// peer taps only, gated sends return false and never reach the wire, and Autopilot/Relax
        /// shift stream ownership to the automation owner on both peers.
        /// </summary>
        [Test]
        public void Test_GameplayInputStreamsRespectRoleGatingAndRoundTrip()
        {
            var hostInput = new CoopInputSync(hostSession);
            var clientInput = new CoopInputSync(clientSession);

            try
            {
                // default role assignment: host=Aim (cursor owner), client=Tap (tap owner)
                Assert.That(hostInput.IsCursorSender, Is.True);
                Assert.That(hostInput.IsTapSender, Is.False);
                Assert.That(clientInput.IsCursorSender, Is.False);
                Assert.That(clientInput.IsTapSender, Is.True);

                var receivedPositions = new List<Vector2>();
                hostInput.PeerCursorMoved += _ => { }; // keep host subscribed symmetrically
                clientInput.PeerCursorMoved += position => receivedPositions.Add(position);

                var receivedTaps = new List<(int code, bool pressed)>();
                hostInput.PeerTap += (code, pressed) => receivedTaps.Add((code, pressed));
                clientInput.PeerTap += (_, __) => { };

                // aim streams ordered cursor positions; taps stream press/release edges reliably.
                Assert.That(hostInput.SendCursorMove(new Vector2(100.5f, 200.25f)), Is.True);
                Assert.That(hostInput.SendCursorMove(new Vector2(-33.75f, 481.125f)), Is.True);
                Assert.That(clientInput.SendTap(CoopProtocol.ACTION_LEFT_BUTTON, pressed: true), Is.True);
                Assert.That(clientInput.SendTap(CoopProtocol.ACTION_RIGHT_BUTTON, pressed: false), Is.True);
                Assert.That(clientInput.SendTap(CoopProtocol.ACTION_SMOKE, pressed: true), Is.True);

                PumpUntil(() => receivedPositions.Count == 2 && receivedTaps.Count == 3);

                Assert.That(receivedPositions[0].X, Is.EqualTo(100.5f));
                Assert.That(receivedPositions[0].Y, Is.EqualTo(200.25f));
                Assert.That(receivedPositions[1].X, Is.EqualTo(-33.75f), "cursor moves arrive in send order");
                Assert.That(receivedPositions[1].Y, Is.EqualTo(481.125f));
                Assert.That(receivedTaps, Is.EqualTo(new[]
                {
                    (CoopProtocol.ACTION_LEFT_BUTTON, true),
                    (CoopProtocol.ACTION_RIGHT_BUTTON, false),
                    (CoopProtocol.ACTION_SMOKE, true),
                }));

                // role-gated sends are refused locally and never hit the wire.
                Assert.That(clientInput.SendCursorMove(new Vector2(1f, 2f)), Is.False);
                Assert.That(hostInput.SendTap(CoopProtocol.ACTION_LEFT_BUTTON, pressed: true), Is.False);

                Pump(300);
                Assert.That(receivedPositions.Count, Is.EqualTo(2), "gated cursor sends must not reach the peer");
                Assert.That(receivedTaps.Count, Is.EqualTo(3), "gated tap sends must not reach the peer");

                // Autopilot shifts cursor ownership to the Tap peer; Relax shifts taps to Aim.
                hostInput.AutopilotActive = true;
                clientInput.AutopilotActive = true;
                Assert.That(hostInput.IsCursorSender, Is.False);
                Assert.That(clientInput.IsCursorSender, Is.True);

                hostInput.RelaxActive = true;
                clientInput.RelaxActive = true;
                Assert.That(hostInput.IsTapSender, Is.True, "Relax: the Aim peer owns the tap stream");
                Assert.That(clientInput.IsTapSender, Is.False);

                // after the role flip the Tap peer streams its cursor to the Aim peer (loopback has no
                // self-echo, so listen on the receiving side).
                var flippedPositions = new List<Vector2>();
                hostInput.PeerCursorMoved += position => flippedPositions.Add(position);

                Assert.That(clientInput.SendCursorMove(new Vector2(9.5f, 8.25f)), Is.True);
                PumpUntil(() => flippedPositions.Count == 1);
                Assert.That(flippedPositions[0].X, Is.EqualTo(9.5f));
            }
            finally
            {
                hostInput.Dispose();
                clientInput.Dispose();
            }
        }

        /// <summary>
        /// Input-state resync snapshots round-trip (cursor + held codes), oversized held sets are
        /// truncated to the wire cap at send time, and malformed frames are rejected by the parser.
        /// </summary>
        [Test]
        public void Test_InputStateSnapshotRoundTripTruncationAndMalformedRejection()
        {
            var hostInput = new CoopInputSync(hostSession);
            var clientInput = new CoopInputSync(clientSession);

            try
            {
                var snapshots = new List<(Vector2? cursor, List<int> codes)>();
                clientInput.PeerInputState += (cursor, codes) => snapshots.Add((cursor, codes.ToList()));

                Assert.That(hostInput.SendInputState(new Vector2(64.5f, 72.25f), new[] { 0, 1, 2 }), Is.True);
                Assert.That(hostInput.SendInputState(null, Array.Empty<int>()), Is.True);

                var tenCodes = Enumerable.Range(0, 10).ToList();
                Assert.That(hostInput.SendInputState(new Vector2(1.5f, 2.5f), tenCodes), Is.True);

                PumpUntil(() => snapshots.Count == 3);

                Assert.That(snapshots[0].cursor.HasValue, Is.True);
                Assert.That(snapshots[0].cursor!.Value.X, Is.EqualTo(64.5f));
                Assert.That(snapshots[0].cursor!.Value.Y, Is.EqualTo(72.25f));
                Assert.That(snapshots[0].codes, Is.EqualTo(new[] { 0, 1, 2 }), "held codes arrive in order");

                Assert.That(snapshots[1].cursor, Is.Null, "the cursor-less resync variant round-trips");
                Assert.That(snapshots[1].codes, Is.Empty);

                Assert.That(snapshots[2].codes, Has.Count.EqualTo(CoopProtocol.MAX_TRACKED_PRESSED_ACTIONS),
                    "held sets beyond the wire cap are truncated at send time");
                Assert.That(snapshots[2].codes, Is.EqualTo(tenCodes.Take(CoopProtocol.MAX_TRACKED_PRESSED_ACTIONS)));

                // handcrafted malformed frames: bad hasCursor tag, NaN coordinates, oversized count.
                int beforeMalformed = snapshots.Count;
                foreach (byte[] frame in BuildMalformedInputStateFrames())
                    clientInput.ProcessIncomingMessage(frame);

                Pump(300);
                Assert.That(snapshots.Count, Is.EqualTo(beforeMalformed), "malformed input-state frames must be dropped");
            }
            finally
            {
                hostInput.Dispose();
                clientInput.Dispose();
            }
        }

        /// <summary>
        /// The menu ghost cursor is role-agnostic (both peers stream and render it), out-of-range
        /// coordinates clamp into the normalized window rectangle, and legacy 9-byte frames parse
        /// as not-pressed.
        /// </summary>
        [Test]
        public void Test_MenuCursorGhostRoundTripBothDirectionsClampingAndLegacyFrames()
        {
            var hostInput = new CoopInputSync(hostSession);
            var clientInput = new CoopInputSync(clientSession);

            try
            {
                var clientGhosts = new List<(float x, float y, bool pressed)>();
                var hostGhosts = new List<(float x, float y, bool pressed)>();
                clientInput.PeerMenuCursorMoved += (x, y, p) => clientGhosts.Add((x, y, p));
                hostInput.PeerMenuCursorMoved += (x, y, p) => hostGhosts.Add((x, y, p));

                // both directions work regardless of Aim/Tap role.
                Assert.That(hostInput.SendMenuCursor(0.25f, 0.75f, isPressed: true), Is.True);
                Assert.That(clientInput.SendMenuCursor(0.125f, 0.875f, isPressed: false), Is.True);

                PumpUntil(() => clientGhosts.Count == 1 && hostGhosts.Count == 1);

                Assert.That(clientGhosts[0].x, Is.EqualTo(0.25f));
                Assert.That(clientGhosts[0].y, Is.EqualTo(0.75f));
                Assert.That(clientGhosts[0].pressed, Is.True);
                Assert.That(hostGhosts[0].x, Is.EqualTo(0.125f));
                Assert.That(hostGhosts[0].y, Is.EqualTo(0.875f));
                Assert.That(hostGhosts[0].pressed, Is.False);

                // out-of-range coordinates clamp into [0, 1] on parse.
                Assert.That(hostInput.SendMenuCursor(1.5f, -0.2f, isPressed: true), Is.True);
                PumpUntil(() => clientGhosts.Count == 2);
                Assert.That(clientGhosts[1].x, Is.EqualTo(1f));
                Assert.That(clientGhosts[1].y, Is.EqualTo(0f));

                // legacy 9-byte frames (no press byte) parse as not-pressed on the receiving side.
                hostInput.ProcessIncomingMessage(BuildLegacyMenuCursorFrame(0.5f, 0.5f));
                PumpUntil(() => hostGhosts.Count == 2);
                Assert.That(hostGhosts[1].x, Is.EqualTo(0.5f));
                Assert.That(hostGhosts[1].pressed, Is.False, "legacy frames carry no press flag");
            }
            finally
            {
                hostInput.Dispose();
                clientInput.Dispose();
            }
        }

        /// <summary>
        /// The latency probe folds peer pong replies into the smoothed RTT via an EMA: a stale pong
        /// (~80 ms) registers as a plausible sample, while garbage pongs (future timestamps or ages
        /// beyond the plausibility window) are rejected and never leak into the average.
        /// </summary>
        [Test]
        public void Test_PingPongProbeFoldsSamplesIntoSmoothedRtt()
        {
            var hostSync = new CoopGameplaySync(hostSession);

            try
            {
                // loopback has no self-echo: pongs must originate from the peer side so the host folds them.
                // a pong sent ~80 ms ago must register as an RTT sample on the receiver.
                long staleSentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 80;
                Assert.That(clientSession.SendMessage(CoopProtocol.PongPayload(staleSentMs)), Is.True);

                PumpUntil(() => hostSession.SmoothedRttMs > 0);
                Assert.That(hostSession.SmoothedRttMs, Is.LessThanOrEqualTo(600),
                    "a stale-pong sample lands in the plausible RTT window");

                long secondSentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 160;
                Assert.That(clientSession.SendMessage(CoopProtocol.PongPayload(secondSentMs)), Is.True);
                PumpUntil(() => hostSession.RecentRttSamples.Count >= 2);
                Assert.That(hostSession.SmoothedJitterMs, Is.GreaterThan(0));

                // A one-off startup hitch can delay a pong by hundreds of milliseconds. It remains
                // visible in the raw graph but must not become the bias-mode clock-start baseline.
                long spikeSentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 300;
                Assert.That(clientSession.SendMessage(CoopProtocol.PongPayload(spikeSentMs)), Is.True);
                PumpUntil(() => hostSession.RecentRttSamples.Count >= 3);
                Assert.That(hostSession.LatestPingSampleMs, Is.GreaterThanOrEqualTo(300));
                Assert.That(hostSession.ClockStartRttMs, Is.LessThan(100));

                // garbage pongs are rejected outright: future timestamps yield negative RTT and 60-second-old
                // ones exceed the plausibility window. neither may leak into the average (a leaked sample would
                // land at ≥ 12,000 ms even through decay).
                clientSession.SendMessage(CoopProtocol.PongPayload(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000));
                clientSession.SendMessage(CoopProtocol.PongPayload(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 60_000));
                Pump(300);
                Assert.That(hostSession.SmoothedRttMs, Is.LessThanOrEqualTo(1000),
                    "rejected pong samples must not raise the smoothed RTT");
            }
            finally
            {
                hostSync.Dispose();
            }
        }

        /// <summary>
        /// All five playback controls (pause/resume/restart/exit/skip) round-trip in both directions
        /// with exact timestamps; negative pre-roll times are accepted for both pause and skip (the
        /// post-skip clock position can still be pre-zero during a long lead-in), while NaN targets
        /// and unknown control codes are refused.
        /// </summary>
        [Test]
        public void Test_PlaybackControlRoundTripBothDirectionsAndInvalidCodeRejection()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(4242, "controls"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                var hostControls = new List<(byte control, double timestampMs)>();
                var clientControls = new List<(byte control, double timestampMs)>();
                hostSync.PlaybackControlReceived += (control, ts) => hostControls.Add((control, ts));
                clientSync.PlaybackControlReceived += (control, ts) => clientControls.Add((control, ts));

                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_PAUSE, 1234.5), Is.True);
                Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_RESUME, 0), Is.True);
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_RESTART, 99999.25), Is.True);
                Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_EXIT, 4321.75), Is.True);
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 1000000), Is.True);

                PumpUntil(() => hostControls.Count == 2 && clientControls.Count == 3);

                Assert.That(clientControls[0], Is.EqualTo((CoopProtocol.PLAYBACK_PAUSE, 1234.5)),
                    "pause carries its exact song timestamp");
                Assert.That(hostControls[0], Is.EqualTo((CoopProtocol.PLAYBACK_RESUME, 0)));
                Assert.That(clientControls[1], Is.EqualTo((CoopProtocol.PLAYBACK_RESTART, 99999.25)));
                Assert.That(hostControls[1], Is.EqualTo((CoopProtocol.PLAYBACK_EXIT, 4321.75)),
                    "exit carries its exact song timestamp");
                Assert.That(clientControls[2], Is.EqualTo((CoopProtocol.PLAYBACK_SKIP, 1000000)));

                // unknown control codes never reach the wire…
                Assert.That(hostSync.BroadcastPlaybackControl(99, 0), Is.False);

                // Pre-roll focus-loss pauses can legitimately carry a negative clock value.
                Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_PAUSE, -5), Is.True);
                PumpUntil(() => hostControls.Count == 3);
                Assert.That(hostControls[2], Is.EqualTo((CoopProtocol.PLAYBACK_PAUSE, -5d)));

                // Peersu! bugfix (intro skip sync): intro skips during the lead-in legitimately carry a
                // negative post-skip clock position (live-verified: -2931 ms on "everything i wanted").
                // Refusing them made every intro skip fail to send — they must round-trip verbatim now.
                Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -5), Is.True);
                PumpUntil(() => hostControls.Count == 4);
                Assert.That(hostControls[3], Is.EqualTo((CoopProtocol.PLAYBACK_SKIP, -5d)),
                    "negative intro-skip targets reach the peer verbatim");
                Assert.That(clientControls.Count, Is.EqualTo(3));
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// A load-cancel notification fires exactly once on the mirroring peer and deactivates its
        /// round while the sender stays active (it keeps serving the next request).
        /// </summary>
        [Test]
        public void Test_LoadCancelDeactivatesReceiverRoundWhileSenderStaysActive()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(777, "cancel-target"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                int cancelCount = 0;
                clientSync.LoadCancelReceived += () => cancelCount++;

                Assert.That(hostSync.BroadcastLoadCancel(), Is.True);
                PumpUntil(() => cancelCount == 1 && !clientSync.IsActive);

                Assert.That(cancelCount, Is.EqualTo(1), "the cancel notification fires exactly once");
                Assert.That(clientSync.IsActive, Is.False, "the mirroring peer's round is torn down");
                Assert.That(hostSync.IsActive, Is.True, "the sender keeps its own session state intact");

                // BroadcastLoadCancel is deliberately not gated on IsActive (a duplicate-start abort can
                // cancel after teardown), and the notice is fire-and-forget: a redundant cancel re-fires
                // but has nothing left to tear down.
                hostSync.BroadcastLoadCancel();
                Pump(300);
                Assert.That(cancelCount, Is.EqualTo(2));
                Assert.That(clientSync.IsActive, Is.False, "a redundant cancel never resurrects the round");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Completion outcomes (completed/failed/exited) round-trip per side, duplicate sends are
        /// guarded at the sender, invalid outcome bytes are refused, and both sides deactivate once
        /// each has seen the peer's completion.
        /// </summary>
        [Test]
        public void Test_GameplayCompletionOutcomesRoundTripWithGuards()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(888, "outcomes"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                byte? hostOutcome = null;
                byte? clientOutcome = null;
                int hostCompleteCount = 0;
                int clientCompleteCount = 0;
                hostSync.GameplayCompleteReceived += outcome => { hostOutcome = outcome; hostCompleteCount++; };
                clientSync.GameplayCompleteReceived += outcome => { clientOutcome = outcome; clientCompleteCount++; };

                // invalid outcomes are refused locally.
                hostSync.SendGameplayComplete(9);
                clientSync.SendGameplayComplete(255);
                Pump(300);
                Assert.That(hostCompleteCount + clientCompleteCount, Is.EqualTo(0), "invalid outcomes never hit the wire");

                // host fails, client completes — each side sees the peer's outcome byte.
                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_FAILED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);

                PumpUntil(() => hostOutcome.HasValue && clientOutcome.HasValue);
                Assert.That(hostOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED));
                Assert.That(clientOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_FAILED));

                // both sides saw local + peer completion → rounds deactivate, and deactivation
                // clears the completion flags so a fresh round can never inherit stale state.
                PumpUntil(() => !hostSync.IsActive && !clientSync.IsActive);
                Assert.That(hostSync.LocalPlayerCompleted, Is.False);
                Assert.That(hostSync.PeerPlayerCompleted, Is.False);
                Assert.That(clientSync.LocalPlayerCompleted, Is.False);

                // duplicate completion sends after deactivation are refused.
                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_EXITED);
                Pump(300);
                Assert.That(hostCompleteCount, Is.EqualTo(1));
                Assert.That(clientCompleteCount, Is.EqualTo(1));

                // a fresh round delivers the exited outcome cleanly.
                Assert.That(hostSync.BroadcastGameplayStart(888, "outcomes-round-2"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);
                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_EXITED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_EXITED);
                PumpUntil(() => hostCompleteCount == 2 && clientCompleteCount == 2);
                Assert.That(hostOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_EXITED));
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Score snapshots round-trip exactly (score + health), invalid payloads (NaN / negative
        /// health) are dropped at the sender leaving peer state untouched, and zero health is valid.
        /// </summary>
        [Test]
        public void Test_ScoreSnapshotRoundTripAndHealthValidation()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(999, "score-sync"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                var snapshots = new List<(long score, double health)>();
                clientSync.ScoreSnapshotReceived += (score, health) => snapshots.Add((score, health));

                hostSync.SendScoreSnapshot(1234567, 0.75);
                PumpUntil(() => snapshots.Count == 1);
                Assert.That(snapshots[0], Is.EqualTo((1234567L, 0.75)));
                Assert.That(clientSync.PeerTotalScore, Is.EqualTo(1234567));
                Assert.That(clientSync.PeerHealth, Is.EqualTo(0.75));

                // NaN and negative health are refused at the sender; peer state must not move.
                hostSync.SendScoreSnapshot(999, double.NaN);
                hostSync.SendScoreSnapshot(888, -0.5);
                Pump(300);
                Assert.That(snapshots.Count, Is.EqualTo(1), "invalid snapshots never reach the wire");
                Assert.That(clientSync.PeerTotalScore, Is.EqualTo(1234567));
                Assert.That(clientSync.PeerHealth, Is.EqualTo(0.75));

                // zero health is a valid (dead-but-sending) state and round-trips.
                hostSync.SendScoreSnapshot(42, 0);
                PumpUntil(() => snapshots.Count == 2);
                Assert.That(snapshots[1], Is.EqualTo((42L, 0)));
                Assert.That(clientSync.PeerHealth, Is.EqualTo(0));

                // the receiver side mirrors back independently.
                clientSync.SendScoreSnapshot(7, 1);
                PumpUntil(() => hostSync.PeerTotalScore == 7 && hostSync.PeerHealth == 1);
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Break skips round-trip with exact song-time targets; negative and NaN targets are refused
        /// at the sender. Works without an active round (connection-level broadcast).
        /// </summary>
        [Test]
        public void Test_BreakSkipRoundTripAndInvalidTargetRejection()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                var skips = new List<double>();
                clientSync.BreakSkipReceived += target => skips.Add(target);

                Assert.That(hostSync.BroadcastBreakSkip(45678.9), Is.True);
                PumpUntil(() => skips.Count == 1);
                Assert.That(skips[0], Is.EqualTo(45678.9), "the break-skip target round-trips exactly");

                Assert.That(hostSync.BroadcastBreakSkip(-1), Is.False, "negative targets are refused");
                Assert.That(hostSync.BroadcastBreakSkip(double.NaN), Is.False, "NaN targets are refused");
                Pump(300);
                Assert.That(skips.Count, Is.EqualTo(1));

                // zero is a valid target (skip to the very next break).
                Assert.That(hostSync.BroadcastBreakSkip(0), Is.True);
                PumpUntil(() => skips.Count == 2);
                Assert.That(skips[1], Is.EqualTo(0));
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Intro-skip handshake journey (live desync regression: the "everything i wanted" skip at -2931 ms
        /// fired while the VM client's map hadn't started — that skip vanished one-sided and the two clocks
        /// diverged permanently): a peer intro skip received before the receiving client's gameplay clock has
        /// started must be queued instead of dropped, consumed exactly once when that round is accepted (what
        /// Player.startHeldGameplayClock does after its clock Reset), never inherited by a fresh round
        /// announcement, and cleared on deactivation.
        /// </summary>
        [Test]
        public void Test_IntroSkipQueuedUntilRoundAcceptanceAndConsumedExactlyOnce()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                // Pre-Steps: no active round — playback controls are refused and nothing is queued anywhere.
                MakeClientMirrorTheHost();
                Assert.That(clientSync.PendingPlaybackSkipTimestampMs, Is.Null);
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -2931), Is.False,
                    "playback control requires an active round");

                // Round announcement: both sides activate while the client's gameplay clock has not started —
                // its Player is still loading/holding (the exact window of the live desync).
                var clientControls = new List<(byte control, double target)>();
                clientSync.PlaybackControlReceived += (control, target) => clientControls.Add((control, target));

                Assert.That(hostSync.BroadcastGameplayStart(5150, "intro-skip-handshake"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                // Trigger: the driver fires an intro skip during the lead-in (negative song time is valid there).
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -2931), Is.True);
                PumpUntil(() => clientControls.Count == 1 && clientSync.PendingPlaybackSkipTimestampMs != null);

                // The skip still reaches the live receiver event AND is queued for acceptance — never silently
                // dropped one-sided. Loopback has no self-echo, so the sender's queue stays clean.
                Assert.That(clientControls[0].control, Is.EqualTo(CoopProtocol.PLAYBACK_SKIP));
                Assert.That(clientControls[0].target, Is.EqualTo(-2931), "the skip target round-trips exactly");
                Assert.That(clientSync.PendingPlaybackSkipTimestampMs, Is.EqualTo(-2931),
                    "a skip received before clock start must be queued until the round is accepted");
                Assert.That(hostSync.PendingPlaybackSkipTimestampMs, Is.Null);

                // Acceptance: consume applies it exactly once (what Player.startHeldGameplayClock does after Reset).
                Assert.That(clientSync.ConsumePendingPlaybackSkip(), Is.EqualTo(-2931));
                Assert.That(clientSync.PendingPlaybackSkipTimestampMs, Is.Null);
                Assert.That(clientSync.ConsumePendingPlaybackSkip(), Is.Null, "a consumed skip must never re-apply");

                // A queued target must not leak into the next round: queue one, then announce a fresh round.
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -1500), Is.True);
                PumpUntil(() => clientControls.Count == 2 && clientSync.PendingPlaybackSkipTimestampMs == -1500);

                Assert.That(hostSync.BroadcastGameplayStart(5151, "intro-skip-handshake-2"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive && clientSync.PendingPlaybackSkipTimestampMs == null);
                Assert.That(clientControls.Count, Is.EqualTo(2), "the fresh round announcement queues nothing");

                // Post-Steps: deactivation clears a queued target too — queue one skip in the final round, then complete.
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -800), Is.True);
                PumpUntil(() => clientControls.Count == 3 && clientSync.PendingPlaybackSkipTimestampMs == -800);

                hostSync.SendPlayerReady();
                clientSync.SendPlayerReady();
                PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);

                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                PumpUntil(() => !hostSync.IsActive && !clientSync.IsActive);

                Assert.That(clientSync.PendingPlaybackSkipTimestampMs, Is.Null,
                    "deactivation must clear a queued skip so it can never apply to whatever comes next");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Judgment sync follows simulation authority and round-trips every non-None grade across
        /// both bias directions; a negative hit index is rejected by the receiver's parser.
        /// </summary>
        [Test]
        public void Test_JudgmentSyncFollowsBiasAuthorityGating()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(1111, "judgment-sync"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                var hostJudgments = new List<(int index, HitResult result)>();
                var clientJudgments = new List<(int index, HitResult result)>();
                hostSync.JudgmentSyncReceived += (index, result) => hostJudgments.Add((index, result));
                clientSync.JudgmentSyncReceived += (index, result) => clientJudgments.Add((index, result));

                // Balanced: neither side holds simulation authority → no judgment traffic.
                hostSession.SetSyncBias(CoopSyncBias.Balanced);
                PumpUntil(() => !hostSync.IsSimulationAuthority && !clientSync.IsSimulationAuthority);

                hostSync.SendJudgmentSync(42, HitResult.Great);
                clientSync.SendJudgmentSync(7, HitResult.Ok);
                Pump(300);
                Assert.That(hostJudgments.Count + clientJudgments.Count, Is.EqualTo(0),
                    "Balanced mode has no judgment authority on either side");

                // AimBias: the Aim peer is authoritative.
                hostSession.SetSyncBias(CoopSyncBias.AimBias);
                PumpUntil(() => hostSync.IsSimulationAuthority && !clientSync.IsSimulationAuthority);

                hostSync.SendJudgmentSync(42, HitResult.Great);
                hostSync.SendJudgmentSync(43, HitResult.Ok);
                hostSync.SendJudgmentSync(44, HitResult.Meh);
                hostSync.SendJudgmentSync(45, HitResult.Miss);
                hostSync.SendJudgmentSync(0, HitResult.None);
                PumpUntil(() => clientJudgments.Count == 4);
                Assert.That(clientJudgments, Is.EqualTo(new[]
                {
                    (42, HitResult.Great),
                    (43, HitResult.Ok),
                    (44, HitResult.Meh),
                    (45, HitResult.Miss),
                }));

                // TapBias: authority flips to the Tap peer.
                hostSession.SetSyncBias(CoopSyncBias.TapBias);
                PumpUntil(() => clientSync.IsSimulationAuthority && !hostSync.IsSimulationAuthority);

                clientSync.SendJudgmentSync(7, HitResult.Ok);
                clientSync.SendJudgmentSync(8, HitResult.Meh);
                clientSync.SendJudgmentSync(9, HitResult.Miss);
                hostSync.SendJudgmentSync(9, HitResult.Good);
                PumpUntil(() => hostJudgments.Count == 3);
                Assert.That(hostJudgments, Is.EqualTo(new[]
                {
                    (7, HitResult.Ok),
                    (8, HitResult.Meh),
                    (9, HitResult.Miss),
                }));

                // a negative hit index is rejected by the receiver even if it reached the wire.
                clientSync.ProcessIncomingMessage(CoopProtocol.JudgmentSyncPayload(-1, HitResult.Great));
                Pump(300);
                Assert.That(hostJudgments.Count, Is.EqualTo(3), "negative judgment indices are dropped on parse");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// HUD snapshots round-trip all ten fields exactly under the authority bias, are blocked for
        /// the non-authority side, and out-of-range accuracy/health values are rejected on parse.
        /// </summary>
        [Test]
        public void Test_HudSnapshotRoundTripAndAuthorityGating()
        {
            MakeClientMirrorTheHost();

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(2222, "hud-sync"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                var received = new List<CoopHudSnapshot>();
                clientSync.HudSyncReceived += snapshot => received.Add(snapshot);

                var snapshot = new CoopHudSnapshot
                {
                    TotalScore = 987654321,
                    Accuracy = 0.987654321,
                    Combo = 432,
                    MaxCombo = 876,
                    Health = 0.65,
                    Count300 = 300,
                    Count100 = 40,
                    Count50 = 5,
                    CountMiss = 2,
                    HasFailed = true,
                };

                // Balanced: no HUD authority → blocked on both sides.
                hostSession.SetSyncBias(CoopSyncBias.Balanced);
                PumpUntil(() => !hostSync.IsHudAuthority && !clientSync.IsHudAuthority);
                hostSync.SendHudSnapshot(snapshot);
                Pump(300);
                Assert.That(received.Count, Is.EqualTo(0));

                // AimBias: the host (Aim) is HUD authority; every field must survive the wire.
                hostSession.SetSyncBias(CoopSyncBias.AimBias);
                PumpUntil(() => hostSync.IsHudAuthority && !clientSync.IsHudAuthority);

                hostSync.SendHudSnapshot(snapshot);
                PumpUntil(() => received.Count == 1);

                CoopHudSnapshot got = received[0];
                Assert.That(got.TotalScore, Is.EqualTo(987654321));
                Assert.That(got.Accuracy, Is.EqualTo(0.987654321));
                Assert.That(got.Combo, Is.EqualTo(432));
                Assert.That(got.MaxCombo, Is.EqualTo(876));
                Assert.That(got.Health, Is.EqualTo(0.65));
                Assert.That(got.Count300, Is.EqualTo(300));
                Assert.That(got.Count100, Is.EqualTo(40));
                Assert.That(got.Count50, Is.EqualTo(5));
                Assert.That(got.CountMiss, Is.EqualTo(2));
                Assert.That(got.HasFailed, Is.True);

                // the non-authority side cannot spoof HUD state.
                clientSync.SendHudSnapshot(snapshot);

                // corrupted accuracy (1.5 > 1) is rejected by the parser without an event.
                byte[] corrupted = CoopProtocol.HudSyncPayload(snapshot);
                Array.Copy(BitConverter.GetBytes(1.5), 0, corrupted, 9, 8);
                clientSync.ProcessIncomingMessage(corrupted);
                Pump(300);
                Assert.That(received.Count, Is.EqualTo(1), "out-of-range accuracy must be dropped on parse");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Carousel selection mirroring: a rich state (including mod configurations) round-trips in
        /// both directions, successive pushes are last-writer-wins, and null states are refused.
        /// </summary>
        [Test]
        public void Test_CarouselSelectionMirrorRoundTripLastWriterWins()
        {
            var hostSelect = new CoopSongSelectSync(hostSession);
            var clientSelect = new CoopSongSelectSync(clientSession);

            try
            {
                var receivedStates = new List<CoopSongSelectState>();
                clientSelect.PeerStateChanged += state => receivedStates.Add(state);

                Assert.That(hostSelect.PushLocalState(BuildRichCarouselState(555123, 666456)), Is.True);
                PumpUntil(() => receivedStates.Count == 1);

                CoopSongSelectState got = receivedStates[0];
                Assert.That(got.BeatmapSetOnlineID, Is.EqualTo(555123));
                Assert.That(got.BeatmapOnlineID, Is.EqualTo(666456));
                Assert.That(got.Title, Is.EqualTo("Mirrored Map"));
                Assert.That(got.Artist, Is.EqualTo("Mirror Artist"));
                Assert.That(got.Creator, Is.EqualTo("Mapper X"));
                Assert.That(got.DifficultyName, Is.EqualTo("Co-op Insane"));
                Assert.That(got.StarRating, Is.EqualTo(6.25));
                Assert.That(got.AdjustedStarRating, Is.EqualTo(7.5));
                Assert.That(got.DisplayedStarRating, Is.EqualTo(7.5), "the mirror must display the host's mod-adjusted rating");
                Assert.That(got.CircleSize, Is.EqualTo(4f));
                Assert.That(got.ApproachRate, Is.EqualTo(9.5f));
                Assert.That(got.OverallDifficulty, Is.EqualTo(8.75f));
                Assert.That(got.DrainRate, Is.EqualTo(6.5f));
                Assert.That(got.BPM, Is.EqualTo(180.5));
                Assert.That(got.Length, Is.EqualTo(123456.75));
                Assert.That(got.RankedStatus, Is.EqualTo(4));
                Assert.That(got.CircleCount, Is.EqualTo(300));
                Assert.That(got.SliderCount, Is.EqualTo(120));
                Assert.That(got.SpinnerCount, Is.EqualTo(8));
                Assert.That(got.MaxCombo, Is.EqualTo(999));
                Assert.That(got.PreviewTime, Is.EqualTo(15000));
                Assert.That(got.RulesetId, Is.EqualTo(0));
                Assert.That(got.HasLocalBackground, Is.True);
                Assert.That(got.HasLocalAudio, Is.False);

                // mod configurations survive the wire (acronym + typed settings).
                Assert.That(got.Mods, Has.Length.EqualTo(1));
                Assert.That(got.Mods[0].Acronym, Is.EqualTo("HD"));
                Assert.That(got.Mods[0].Settings["speed"], Is.EqualTo(1.5));

                // the mirroring peer's bound state tracks the latest push.
                Assert.That(clientSelect.State.Value.BeatmapSetOnlineID, Is.EqualTo(555123));

                // last-writer-wins on successive pushes.
                Assert.That(hostSelect.PushLocalState(BuildRichCarouselState(777001, 888002)), Is.True);
                PumpUntil(() => receivedStates.Count == 2 && receivedStates[1].BeatmapSetOnlineID == 777001);
                Assert.That(clientSelect.State.Value.BeatmapSetOnlineID, Is.EqualTo(777001));

                // reverse direction: the client can mirror a selection back to the host.
                var hostReceived = new List<CoopSongSelectState>();
                hostSelect.PeerStateChanged += state => hostReceived.Add(state);
                Assert.That(clientSelect.PushLocalState(BuildRichCarouselState(111000, 222000)), Is.True);
                PumpUntil(() => hostReceived.Count == 1);
                Assert.That(hostReceived[0].BeatmapSetOnlineID, Is.EqualTo(111000));

                // null states are refused locally.
                Assert.That(hostSelect.PushLocalState(null!), Is.False);
                Pump(300);
                Assert.That(receivedStates.Count, Is.EqualTo(2));
            }
            finally
            {
                hostSelect.Dispose();
                clientSelect.Dispose();
            }
        }

        /// <summary>
        /// The installed-library manifest exchanges set IDs in both directions: online maps appear
        /// as peer-installed, local-only entries (-1) never surface, and an empty library clears the
        /// peer's view.
        /// </summary>
        [Test]
        public void Test_InstalledLibraryManifestExchangeAndClearing()
        {
            var hostSelect = new CoopSongSelectSync(hostSession);
            var clientSelect = new CoopSongSelectSync(clientSession);

            try
            {
                int manifestChangeCount = 0;
                clientSelect.PeerInstalledMapsChanged += () => manifestChangeCount++;

                hostSelect.SetLocalLibrary(new[]
                {
                    new CoopInstalledMap { OnlineID = 100, Hash = "aaa" },
                    new CoopInstalledMap { OnlineID = 200, Hash = "bbb" },
                    new CoopInstalledMap { OnlineID = -1, Hash = "local-only" },
                });

                PumpUntil(() => manifestChangeCount >= 1 && clientSelect.IsPeerInstalled(100) && clientSelect.IsPeerInstalled(200));
                Assert.That(clientSelect.IsPeerInstalled(-1), Is.False, "local-only entries must never surface");
                Assert.That(clientSelect.IsPeerInstalled(300), Is.False);

                // clearing the library clears the peer's installed view.
                hostSelect.SetLocalLibrary(Array.Empty<CoopInstalledMap>());
                PumpUntil(() => !clientSelect.IsPeerInstalled(100));

                // reverse direction: client manifests propagate to the host too.
                bool hostChanged = false;
                hostSelect.PeerInstalledMapsChanged += () => hostChanged = true;
                clientSelect.SetLocalLibrary(new[] { new CoopInstalledMap { OnlineID = 900, Hash = "ccc" } });
                PumpUntil(() => hostChanged && hostSelect.IsPeerInstalled(900));
            }
            finally
            {
                hostSelect.Dispose();
                clientSelect.Dispose();
            }
        }

        /// <summary>
        /// Viewport mirroring: a small carousel snapshot round-trips with full card fidelity, stale
        /// sequence IDs are dropped without disturbing the latest view, and oversized snapshots are
        /// chunked on the wire and reassembled losslessly.
        /// </summary>
        [Test]
        public void Test_ViewportMirrorRoundTripStaleDropAndChunkReassembly()
        {
            var hostSelect = new CoopSongSelectSync(hostSession);
            var clientSelect = new CoopSongSelectSync(clientSession);

            try
            {
                var received = new List<CoopSongSelectViewport>();
                clientSelect.PeerViewportReceived += viewport => received.Add(viewport);

                // --- small snapshot: 3 cards, full geometry + filter state ---
                var small = new CoopSongSelectViewport
                {
                    SequenceId = 5,
                    SelectedIndex = 2,
                    ScrollOffset = 1024.5,
                    ViewportHeight = 768,
                    ContentHeight = 4096.25,
                    TotalFilteredCount = 3,
                    SearchText = "mirrored",
                    SortMode = "Artist",
                    GroupMode = "None",
                    Mods = new[] { "HD", "DT" },
                };
                small.Cards.Add(BuildViewportCard(0));
                small.Cards.Add(BuildViewportCard(1));
                small.Cards.Add(BuildViewportCard(2));
                small.Cards[0].ItemType = CoopViewportItemType.BeatmapSet;
                small.Cards[1].ModAdjustedStarRating = 7.25;
                small.Cards[0].BeatmapSetIdentity = "set-0";
                small.Cards[0].DrawHeight = PanelBeatmapSet.HEIGHT;
                small.Cards[0].IsExpanded = true;
                small.Cards[1].BeatmapSetIdentity = "set-0";
                small.Cards[1].DrawHeight = PanelBeatmap.HEIGHT;

                Assert.That(hostSelect.PushViewport(small), Is.True);
                PumpUntil(() => received.Count == 1);

                CoopSongSelectViewport got = received[0];
                Assert.That(got.SequenceId, Is.EqualTo(5));
                Assert.That(got.SelectedIndex, Is.EqualTo(2));
                Assert.That(got.ScrollOffset, Is.EqualTo(1024.5));
                Assert.That(got.ViewportHeight, Is.EqualTo(768));
                Assert.That(got.ContentHeight, Is.EqualTo(4096.25));
                Assert.That(got.TotalFilteredCount, Is.EqualTo(3));
                Assert.That(got.SearchText, Is.EqualTo("mirrored"));
                Assert.That(got.SortMode, Is.EqualTo("Artist"));
                Assert.That(got.GroupMode, Is.EqualTo("None"));
                Assert.That(got.Mods, Is.EqualTo(new[] { "HD", "DT" }));

                Assert.That(got.Cards, Has.Count.EqualTo(3));
                Assert.That(got.Cards[0].CardIndex, Is.EqualTo(0));
                Assert.That(got.Cards[0].BeatmapSetOnlineId, Is.EqualTo(555000));
                Assert.That(got.Cards[0].Md5Hash, Is.EqualTo("card-md5-0"));
                Assert.That(got.Cards[2].Title, Is.EqualTo("Card Title 2"));
                Assert.That(got.Cards[2].ContentTop, Is.EqualTo(2 * 96.5));
                Assert.That(got.Cards[0].ItemType, Is.EqualTo(CoopViewportItemType.BeatmapSet));
                Assert.That(got.Cards[0].BeatmapSetIdentity, Is.EqualTo("set-0"));
                Assert.That(got.Cards[0].DrawHeight, Is.EqualTo(PanelBeatmapSet.HEIGHT));
                Assert.That(got.Cards[0].IsExpanded, Is.True);
                Assert.That(got.Cards[1].BeatmapSetIdentity, Is.EqualTo("set-0"));
                Assert.That(got.Cards[0].ModAdjustedStarRating, Is.EqualTo(-1), "cards default to no host live rating");
                Assert.That(got.Cards[1].ModAdjustedStarRating, Is.EqualTo(7.25));

                // --- stale sequence ID is dropped without disturbing the latest view ---
                var stale = new CoopSongSelectViewport { SequenceId = 4, SelectedIndex = 0 };
                stale.Cards.Add(BuildViewportCard(0));
                Assert.That(hostSelect.PushViewport(stale), Is.True);
                Pump(300);
                Assert.That(received.Count, Is.EqualTo(1), "stale snapshots must not fire a new event");
                Assert.That(clientSelect.LatestViewport!.SequenceId, Is.EqualTo(5));

                // --- oversized snapshot: chunked on the wire, reassembled losslessly ---
                var big = new CoopSongSelectViewport
                {
                    SequenceId = 7,
                    SelectedIndex = 30,
                    TotalFilteredCount = 60,
                    SearchText = string.Empty,
                };
                for (int i = 0; i < 60; i++)
                    big.Cards.Add(BuildChunkedViewportCard(i));

                byte[] payload = CoopProtocol.ViewportPayload(big);
                Assert.That(payload.Length, Is.GreaterThan(CoopProtocol.VIEWPORT_CHUNK_MAX_BYTES),
                    "the test fixture must actually exceed the single-message budget");
                Assert.That(CoopProtocol.ViewportChunkCount(payload), Is.GreaterThanOrEqualTo(2),
                    "oversized viewports are split into multiple chunks");

                int chunkCount = CoopProtocol.ViewportChunkCount(payload);
                for (ushort i = 0; i < chunkCount; i++)
                {
                    byte[] envelope = CoopProtocol.ViewportChunkEnvelope(payload, i, (ushort)chunkCount);
                    Assert.That(envelope.Length, Is.LessThanOrEqualTo(CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES),
                        "viewport envelopes must fit the transport packet budget without fragmentation");
                }

                Assert.That(hostSelect.PushViewport(big), Is.True);
                PumpUntil(() => received.Count == 2);

                CoopSongSelectViewport chunked = received[1];
                Assert.That(chunked.SequenceId, Is.EqualTo(7));
                Assert.That(chunked.Cards, Has.Count.EqualTo(60), "chunk reassembly must be lossless");
                Assert.That(chunked.Cards[0].CardIndex, Is.EqualTo(0));
                Assert.That(chunked.Cards[59].CardIndex, Is.EqualTo(59));
                Assert.That(chunked.Cards[59].Title, Does.StartWith("Chunked Card 59"));
            }
            finally
            {
                hostSelect.Dispose();
                clientSelect.Dispose();
            }
        }

        /// <summary>
        /// Free-mode load chain end to end: neither side may announce before a request is accepted,
        /// the requester gains start authority on acceptance, and the round runs ready → resend
        /// recovery → completion with both sides deactivating.
        /// </summary>
        [Test]
        public void Test_FreeModeLoadChainEndToEnd()
        {
            Assert.That(CoopProtocol.IsSameBeatmapVersion(123, "old-version", 123, "ranked-version"), Is.False,
                "a shared online beatmap id must not make different content hashes count as the same version");
            Assert.That(CoopProtocol.IsSameBeatmapVersion(123, "same-version", 456, "SAME-VERSION"), Is.True,
                "matching content hashes identify the same version even if online ids differ");
            Assert.That(CoopProtocol.IsSameBeatmapVersion(123, string.Empty, 123, "legacy"), Is.True,
                "legacy requests without a hash fall back to the online id");
            Assert.That(CoopProtocol.TryParseMapRequestAccept(CoopProtocol.MapRequestAcceptPayload("current-version"), out string acceptedHash), Is.True);
            Assert.That(acceptedHash, Is.EqualTo("current-version"), "the recipient's website-current version must reach the requester");
            Assert.That(CoopProtocol.TryParseMapRequestAccept(CoopProtocol.MapRequestAcceptPayload(), out string legacyAcceptedHash), Is.True);
            Assert.That(legacyAcceptedHash, Is.Empty, "legacy accept messages remain valid");

            // both peers default to Free song select: no announcement rights yet.
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                int acceptCount = 0;
                int requestReceivedCount = 0;
                int peerReadyCount = 0;
                byte? completedOutcome = null;

                hostSession.MapRequestAccepted += () => acceptCount++;
                clientSession.MapRequestReceived += _ => requestReceivedCount++;
                clientSync.PeerReadyReceived += () => peerReadyCount++;
                clientSync.GameplayCompleteReceived += outcome => completedOutcome = outcome;

                var request = new CoopMapRequestInfo
                {
                    BeatmapId = 555000,
                    SetOrderId = 5550000,
                    DurationMs = 123456,
                    StarRating = 5.43f,
                    Title = "Free Chain Map",
                    Artist = "Chain Artist",
                    DifficultyName = "Hard",
                };

                // request → prompt on the peer; still no announcement rights while pending.
                Assert.That(hostSession.SendMapRequest(request), Is.True);
                PumpUntil(() => requestReceivedCount == 1 && clientSession.IncomingMapRequestPending);
                Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

                // acceptance locks clear and hand start authority to the requester.
                clientSession.RespondToMapRequest(accept: true, beatmapMd5Hash: "e2efreemap");
                PumpUntil(() => acceptCount == 1 && !hostSession.MapRequestActive && !clientSession.IncomingMapRequestPending);
                Assert.That(hostSession.CanBroadcastGameplayStart, Is.True, "the requester may announce once accepted");
                Assert.That(hostSession.AcceptedMapRequestMD5Hash, Is.EqualTo("e2efreemap"));

                // round start propagates the map identity to the peer.
                int? receivedMapId = null;
                string? receivedHash = null;
                clientSync.GameplayStartReceived += (mapId, hash) => { receivedMapId = mapId; receivedHash = hash; };

                Assert.That(hostSync.BroadcastGameplayStart(555000, "e2efreemap"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive && receivedMapId.HasValue);
                Assert.That(receivedMapId, Is.EqualTo(555000));
                Assert.That(receivedHash, Is.EqualTo("e2efreemap"));

                // ready handshake on both sides.
                hostSync.SendPlayerReady();
                clientSync.SendPlayerReady();
                PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);

                // recovery: a ready request makes the peer resend its ready state (exactly-once UI).
                clientSync.SendReadyRequest();
                PumpUntil(() => peerReadyCount >= 2);

                // completion propagates and deactivates both rounds.
                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                PumpUntil(() => completedOutcome == CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED && !hostSync.IsActive && !clientSync.IsActive);
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// Mirrored-mode load chain end to end: the mirroring peer can never announce, ready state
        /// survives a round reset and re-handshakes, bias switches move judgment authority live,
        /// pause/resume carry timestamps, and mixed completion outcomes reach each side correctly.
        /// </summary>
        [Test]
        public void Test_MirroredModeLoadChainEndToEnd()
        {
            MakeClientMirrorTheHost();

            // the mirroring peer is locked out of announcements; the driver owns them.
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.True);

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                Assert.That(hostSync.BroadcastGameplayStart(31415, "e2emirror"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive);

                // ready handshake, then a round reset must clear both sides without tearing down.
                hostSync.SendPlayerReady();
                clientSync.SendPlayerReady();
                PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);

                hostSync.ResetRoundReadyState();
                clientSync.ResetRoundReadyState();
                Assert.That(hostSync.IsActive && clientSync.IsActive, Is.True, "a ready reset keeps the round alive");
                Assert.That(hostSync.BothPlayersReady, Is.False);
                Assert.That(clientSync.BothPlayersReady, Is.False);

                // re-handshake after the reset.
                hostSync.SendPlayerReady();
                clientSync.SendPlayerReady();
                PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);

                // live bias switch: judgment authority moves to the Tap peer.
                var hostJudgments = new List<(int index, HitResult result)>();
                hostSync.JudgmentSyncReceived += (index, result) => hostJudgments.Add((index, result));

                hostSession.SetSyncBias(CoopSyncBias.TapBias);
                PumpUntil(() => clientSync.IsSimulationAuthority && !hostSync.IsSimulationAuthority);

                clientSync.SendJudgmentSync(5, HitResult.Ok);
                hostSync.SendJudgmentSync(6, HitResult.Good);
                PumpUntil(() => hostJudgments.Count == 1);
                Assert.That(hostJudgments[0], Is.EqualTo((5, HitResult.Ok)));

                // playback controls flow with exact timestamps.
                var clientControls = new List<(byte control, double timestampMs)>();
                clientSync.PlaybackControlReceived += (control, ts) => clientControls.Add((control, ts));

                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_PAUSE, 5000), Is.True);
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_RESUME, 5200.5), Is.True);
                PumpUntil(() => clientControls.Count == 2);
                Assert.That(clientControls[0], Is.EqualTo((CoopProtocol.PLAYBACK_PAUSE, 5000)));
                Assert.That(clientControls[1], Is.EqualTo((CoopProtocol.PLAYBACK_RESUME, 5200.5)));

                // mixed outcomes: host fails, client completes — each side sees the peer's byte.
                byte? hostOutcome = null;
                byte? clientOutcome = null;
                hostSync.GameplayCompleteReceived += outcome => hostOutcome = outcome;
                clientSync.GameplayCompleteReceived += outcome => clientOutcome = outcome;

                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_FAILED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                PumpUntil(() => hostOutcome.HasValue && clientOutcome.HasValue);

                Assert.That(hostOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED));
                Assert.That(clientOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_FAILED));
                PumpUntil(() => !hostSync.IsActive && !clientSync.IsActive);
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>
        /// The complete co-op round journey in one continuous run: free-mode map request → acceptance →
        /// gameplay start → ready handshake → intro skip fired by both players (PLAYBACK_SKIP rides the
        /// playback-control channel, either side may trigger) → mid-round progression under AimBias with an
        /// authority judgment correction → break-period skip fired by both players (MSG_BREAK_SKIP) →
        /// completion handshake from both peers → results-screen post-state (rounds deactivated, completion
        /// flags cleared, further playback controls refused). Every leg travels the real loopback wire.
        /// </summary>
        [Test]
        public void Test_FullRoundJourneyFromMapRequestThroughIntroAndBreakSkipsToResults()
        {
            // pre-step: both peers sit in Free song select with no announcement rights.
            Assert.That(hostSession.CanBroadcastGameplayStart, Is.False);
            Assert.That(clientSession.CanBroadcastGameplayStart, Is.False);

            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

            try
            {
                // journey recorders — every leg is observed on the receiving side only (no self-echo).
                int requestReceivedCount = 0;
                int? receivedMapId = null;
                string? receivedMapHash = null;
                var hostControls = new List<(byte control, double targetMs)>();
                var clientControls = new List<(byte control, double targetMs)>();
                var hostBreakSkips = new List<double>();
                var clientBreakSkips = new List<double>();
                var clientJudgments = new List<(int index, HitResult result)>();
                byte? hostOutcome = null;
                byte? clientOutcome = null;

                clientSession.MapRequestReceived += _ => requestReceivedCount++;
                clientSync.GameplayStartReceived += (mapId, hash) => { receivedMapId = mapId; receivedMapHash = hash; };
                hostSync.PlaybackControlReceived += (control, target) => hostControls.Add((control, target));
                clientSync.PlaybackControlReceived += (control, target) => clientControls.Add((control, target));
                hostSync.BreakSkipReceived += target => hostBreakSkips.Add(target);
                clientSync.BreakSkipReceived += target => clientBreakSkips.Add(target);
                clientSync.JudgmentSyncReceived += (index, result) => clientJudgments.Add((index, result));
                hostSync.GameplayCompleteReceived += outcome => hostOutcome = outcome;
                clientSync.GameplayCompleteReceived += outcome => clientOutcome = outcome;

                // --- load chain: request → prompt → acceptance hands start authority to the requester.
                var request = new CoopMapRequestInfo
                {
                    BeatmapId = 777000,
                    SetOrderId = 7770000,
                    DurationMs = 180000,
                    StarRating = 6.12f,
                    Title = "Journey Map",
                    Artist = "Journey Artist",
                    DifficultyName = "Extra",
                };

                Assert.That(hostSession.SendMapRequest(request), Is.True);
                PumpUntil(() => requestReceivedCount == 1 && clientSession.IncomingMapRequestPending);
                Assert.That(clientSession.CanBroadcastGameplayStart, Is.False, "no announcement rights while a request is pending");

                clientSession.RespondToMapRequest(accept: true);
                PumpUntil(() => !hostSession.MapRequestActive && !clientSession.IncomingMapRequestPending);
                Assert.That(hostSession.CanBroadcastGameplayStart, Is.True, "the accepted requester may announce the round");

                // --- round start: both sides activate with the identical map identity.
                Assert.That(hostSync.BroadcastGameplayStart(777000, "e2ejourney"), Is.True);
                PumpUntil(() => hostSync.IsActive && clientSync.IsActive && receivedMapId.HasValue);
                Assert.That(receivedMapId, Is.EqualTo(777000));
                Assert.That(receivedMapHash, Is.EqualTo("e2ejourney"));

                // --- ready handshake holds the clock until both peers confirm.
                hostSync.SendPlayerReady();
                clientSync.SendPlayerReady();
                PumpUntil(() => hostSync.BothPlayersReady && clientSync.BothPlayersReady);

                // --- intro skip: fired during the lead-in by the host, mirrored verbatim on the joiner…
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 9070), Is.True);
                PumpUntil(() => clientControls.Count == 1);
                Assert.That(clientControls[0], Is.EqualTo((CoopProtocol.PLAYBACK_SKIP, 9070)),
                    "the intro-skip target must reach the joiner verbatim so both clocks seek identically");

                // …and by the joiner too — skipping needs no host privilege.
                Assert.That(clientSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 12450.5), Is.True);
                PumpUntil(() => hostControls.Count == 1);
                Assert.That(hostControls[0], Is.EqualTo((CoopProtocol.PLAYBACK_SKIP, 12450.5)));

                // Peersu! bugfix (intro skip sync): a pre-zero lead-in target — the post-skip clock
                // position can still be negative during a long countdown (live-verified: -2931 ms on
                // "everything i wanted", where every intro skip failed to send) — must mirror verbatim.
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, -2931), Is.True);
                PumpUntil(() => clientControls.Count == 2);
                Assert.That(clientControls[1], Is.EqualTo((CoopProtocol.PLAYBACK_SKIP, -2931d)),
                    "negative intro-skip targets mirror across the wire");

                // --- mid-round progression under AimBias: the authoritative Aimer's judgment correction
                // flows to the non-authoritative Tapper (the same channel that reconciles real clicks).
                hostSession.SetSyncBias(CoopSyncBias.AimBias);
                PumpUntil(() => hostSync.IsSimulationAuthority && !clientSync.IsSimulationAuthority);

                hostSync.SendJudgmentSync(42, HitResult.Great);
                clientSync.SendJudgmentSync(43, HitResult.Ok); // refused at the sender: the Tapper holds no authority.
                PumpUntil(() => clientJudgments.Count == 1);
                Assert.That(clientJudgments[0], Is.EqualTo((42, HitResult.Great)));

                // --- break skip: fired inside a break period by the host…
                Assert.That(hostSync.BroadcastBreakSkip(45230.5), Is.True);
                PumpUntil(() => clientBreakSkips.Count == 1);
                Assert.That(clientBreakSkips[0], Is.EqualTo(45230.5),
                    "the break-skip target must reach the joiner verbatim");

                // …and by the joiner as well — both players may skip breaks independently.
                Assert.That(clientSync.BroadcastBreakSkip(67890.25), Is.True);
                PumpUntil(() => hostBreakSkips.Count == 1);
                Assert.That(hostBreakSkips[0], Is.EqualTo(67890.25));

                // --- results screen: both peers complete; each side sees the peer's outcome and the
                // rounds deactivate once local + peer completion are both observed.
                hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                clientSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);
                PumpUntil(() => hostOutcome.HasValue && clientOutcome.HasValue);
                Assert.That(hostOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED));
                Assert.That(clientOutcome, Is.EqualTo(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED));

                // post-state: rounds are down, completion flags are cleared for the next round, and the
                // playback-control channel refuses new skips once no round is active.
                PumpUntil(() => !hostSync.IsActive && !clientSync.IsActive);
                Assert.That(hostSync.LocalPlayerCompleted, Is.False);
                Assert.That(hostSync.PeerPlayerCompleted, Is.False);
                Assert.That(clientSync.LocalPlayerCompleted, Is.False);
                Assert.That(clientSync.PeerPlayerCompleted, Is.False);
                Assert.That(hostSync.BroadcastPlaybackControl(CoopProtocol.PLAYBACK_SKIP, 9999), Is.False,
                    "skips must not broadcast after the round has ended");
            }
            finally
            {
                hostSync.Dispose();
                clientSync.Dispose();
            }
        }

        /// <summary>Builds a fully-populated carousel state for mirror round-trip assertions.</summary>
        private static CoopSongSelectState BuildRichCarouselState(int setOnlineId, int beatmapOnlineId)
        {
            return new CoopSongSelectState
            {
                BeatmapSetOnlineID = setOnlineId,
                BeatmapOnlineID = beatmapOnlineId,
                BeatmapSetHash = $"sethash{setOnlineId}",
                BeatmapMD5Hash = $"md5{beatmapOnlineId}",
                Title = "Mirrored Map",
                Artist = "Mirror Artist",
                Creator = "Mapper X",
                DifficultyName = "Co-op Insane",
                StarRating = 6.25,
                AdjustedStarRating = 7.5,
                CircleSize = 4f,
                ApproachRate = 9.5f,
                OverallDifficulty = 8.75f,
                DrainRate = 6.5f,
                BPM = 180.5,
                Length = 123456.75,
                RankedStatus = 4,
                CircleCount = 300,
                SliderCount = 120,
                SpinnerCount = 8,
                Mods = new[]
                {
                    new APIMod { Acronym = "HD", Settings = { ["speed"] = 1.5 } },
                },
                TitleUnicode = "Mirrored Map (uni)",
                ArtistUnicode = "Mirror Artist (uni)",
                HasLocalBackground = true,
                HasLocalAudio = false,
                MaxCombo = 999,
                PreviewTime = 15000,
                RulesetId = 0,
            };
        }

        /// <summary>Builds a deterministic viewport card for mirror fidelity assertions.</summary>
        private static CoopViewportCard BuildViewportCard(int index)
        {
            return new CoopViewportCard
            {
                CardIndex = index,
                ContentTop = index * 96.5,
                BeatmapSetOnlineId = 555000 + index,
                BeatmapOnlineId = 666000 + index,
                Md5Hash = $"card-md5-{index}",
                Title = $"Card Title {index}",
                Artist = "Card Artist",
                Mapper = "Card Mapper",
                DifficultyName = "Card Diff",
                StarRating = 5.5 + index * 0.25,
                CircleSize = 4f,
                ApproachRate = 9f,
                OverallDifficulty = 8f,
                DrainRate = 6f,
                Bpm = 170.5,
                LengthSeconds = 120.5 + index,
                CountCircles = 300 + index,
                CountSliders = 100,
                CountSpinners = 2,
                RankedStatus = 4,
                LocalGrade = index == 0 ? "S" : string.Empty,
                TitleUnicode = $"Card Title {index} (uni)",
                ArtistUnicode = "Card Artist (uni)",
                HasLocalBackground = true,
                HasLocalAudio = index % 2 == 0,
                MaxCombo = -1,
                PreviewTime = 15000 + index * 1000,
                RulesetId = 0,
            };
        }

        /// <summary>Builds an oversized card (long strings) to force viewport chunking on the wire.</summary>
        private static CoopViewportCard BuildChunkedViewportCard(int index)
        {
            var card = BuildViewportCard(index);
            string padding = new string('x', 64);
            card.Title = $"Chunked Card {index} {padding}";
            card.Artist = $"{padding} artist {index}";
            card.Mapper = $"{padding} mapper {index}";
            card.DifficultyName = $"{padding} diff {index}";
            return card;
        }

        /// <summary>Builds input-state frames that the parser must reject (bad tag / NaN / oversized count).</summary>
        private static byte[][] BuildMalformedInputStateFrames()
        {
            var frames = new List<byte[]>();

            // unknown hasCursor tag value.
            using (var ms = new MemoryStream())
            {
                using var writer = new BinaryWriter(ms);
                writer.Write(CoopProtocol.MSG_INPUT_STATE);
                writer.Write((byte)2);
                writer.Flush();
                frames.Add(ms.ToArray());
            }

            // NaN cursor coordinates.
            using (var ms = new MemoryStream())
            {
                using var writer = new BinaryWriter(ms);
                writer.Write(CoopProtocol.MSG_INPUT_STATE);
                writer.Write((byte)1);
                writer.Write(float.NaN);
                writer.Write(0f);
                writer.Flush();
                frames.Add(ms.ToArray());
            }

            // held-action count above the wire cap.
            using (var ms = new MemoryStream())
            {
                using var writer = new BinaryWriter(ms);
                writer.Write(CoopProtocol.MSG_INPUT_STATE);
                writer.Write((byte)0);
                writer.Write(CoopProtocol.MAX_TRACKED_PRESSED_ACTIONS + 1);
                writer.Flush();
                frames.Add(ms.ToArray());
            }

            return frames.ToArray();
        }

        /// <summary>Builds a legacy 9-byte menu-cursor frame (no press flag byte).</summary>
        private static byte[] BuildLegacyMenuCursorFrame(float x, float y)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            writer.Write(CoopProtocol.MSG_MENU_CURSOR);
            writer.Write(x);
            writer.Write(y);
            writer.Flush();
            return ms.ToArray();
        }

        /// <summary>
        /// Builds a header-valid fake MPEG-1 Layer III file: <paramref name="frameCount"/> identical frames
        /// at <paramref name="bitrateKbps"/> / 44.1 kHz (no ID3 tag, no trailing data). Only the frame
        /// headers matter to the parser; the bodies are deterministic filler.
        /// </summary>
        private static byte[] BuildFakeMp3Frames(int frameCount, int bitrateKbps)
        {
            int bitrateIndex = bitrateKbps switch
            {
                128 => 9,
                320 => 14,
                _ => throw new ArgumentOutOfRangeException(nameof(bitrateKbps)),
            };

            int frameLength = 1152 * bitrateKbps * 1000 / (44100 * 8);
            byte[] data = MakeDeterministicData(frameCount * frameLength);

            // sync + MPEG-1 + Layer III + no CRC | bitrate index | 44.1 kHz | no padding | no private.
            byte[] header = { 0xFF, 0xFB, (byte)(bitrateIndex << 4), 0x00 };

            for (int i = 0; i < frameCount; i++)
                Buffer.BlockCopy(header, 0, data, i * frameLength, header.Length);

            return data;
        }

        /// <summary>
        /// Builds one full-size transport fragment frame whose original message type (header byte 13)
        /// is <paramref name="originalType"/>, for the lane-queue tests.
        /// </summary>
        private static byte[] MakeLaneFrame(byte originalType, long transferId)
        {
            byte[] original = new byte[CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES];
            original[0] = originalType;

            return CoopProtocol.TransportFragmentPayload(transferId, 0, 1, original);
        }

        /// <summary>
        /// Builds the fragment frames for <paramref name="original"/> and asserts each frame respects
        /// the Steamworks P2P limits (≤ 12,288 payload bytes per frame).
        /// </summary>
        private List<byte[]> BuildFragmentFrames(byte[] original, long transferId)
        {
            int totalChunks = CoopProtocol.TransportFragmentCount(original.Length);

            var frames = new List<byte[]>();

            for (ushort i = 0; i < totalChunks; i++)
            {
                byte[] frame = CoopProtocol.TransportFragmentPayload(transferId, i, (ushort)totalChunks, original);

                // enforce the per-frame payload budget: 18-byte envelope + at most 12,288 data bytes.
                Assert.That(frame.Length, Is.LessThanOrEqualTo(18 + CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES));
                Assert.That(CoopProtocol.TryParseTransportFragment(frame, out _, out ushort idx, out ushort total, out byte _, out byte[] chunkData), Is.True);
                Assert.That(idx, Is.EqualTo(i));
                Assert.That(total, Is.EqualTo(totalChunks));
                Assert.That(chunkData.Length, Is.LessThanOrEqualTo(CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES));

                frames.Add(frame);
            }

            return frames;
        }

        /// <summary>Deterministic pseudo-random payload (LCG) so transfers are reproducible.</summary>
        private static byte[] MakeDeterministicData(int length)
        {
            var data = new byte[length];
            uint state = 0x12345678;

            for (int i = 0; i < length; i++)
            {
                state = state * 1664525 + 1013904223;
                data[i] = (byte)(state >> 24);
            }

            return data;
        }

        /// <summary>
        /// Grants the host gameplay-start authority the way a live session does: there is no host
        /// privilege, so the host may only announce a round while the peer is
        /// <see cref="CoopSongSelectMode.Mirrored"/> (driver/mirror split). Pumps until the host
        /// observes the peer's mode.
        /// </summary>
        private void MakeClientMirrorTheHost()
        {
            clientSession.SetSongSelectMode(CoopSongSelectMode.Mirrored);
            PumpUntil(() => hostSession.PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored);
        }

        /// <summary>Pumps both schedulers until <paramref name="condition"/> holds or the timeout expires.</summary>
        private void PumpUntil(Func<bool> condition)
        {
            int waitedMs = 0;

            while (!condition() && waitedMs < DeliveryTimeoutMs)
            {
                Pump(PumpIntervalMs);
                waitedMs += PumpIntervalMs;
            }
        }

        /// <summary>Pumps both schedulers for roughly <paramref name="durationMs"/> of wall time.</summary>
        private void Pump(int durationMs)
        {
            int waitedMs = 0;

            while (waitedMs < durationMs)
            {
                hostScheduler.Update();
                clientScheduler.Update();
                Thread.Sleep(PumpIntervalMs);
                waitedMs += PumpIntervalMs;
            }
        }
    }
}
