// Copyright (c) pili.ppy.ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Threading;
using osu.Game.Online.Steam;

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
    ///       self-heal so a round can never stay stuck active (transfer-host button regression),</item>
    /// <item>consecutive host transfers (A → B → A → B): authority/role flips, Transfer-Host button
    ///       gating, and the demoted peer accepting the new host's fresh carousel sequence counter
    ///       (GOALS.md Run 7 Part 3 regression).</item>
    /// </list>
    /// </summary>
    [TestFixture]
    public class CoopTwoPlayerLoopbackTest
    {
        private const int PumpIntervalMs = 5;
        private const int DeliveryTimeoutMs = 10000;

        /// <summary>
        /// Preview clip budget enforced by the relay (GOALS.md Run 7 Part 3 bug 1 fix): a single
        /// ≤ 384 KB message instead of the old 64 KB-chunked flood that overflowed the fragment queue.
        /// </summary>
        private const int PreviewClipBudgetBytes = 384 * 1024;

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
        /// GOALS.md Run 7 Part 3 bug 1 regression: a bulk preview clip (≤ 384 KB) is split into
        /// fragment frames that each respect the Steamworks P2P limits, and the receiver reassembles
        /// them into exactly one whole message — the fragment frames themselves are never dispatched
        /// to consumers, and the whole clip never exceeds the single-message budget.
        /// </summary>
        [Test]
        public void Test_BulkPreviewClipStreamsAsFragmentedTransferWithinSteamLimits()
        {
            byte[] clip = MakeDeterministicData(PreviewClipBudgetBytes);
            byte[] original = CoopProtocol.BeatmapAudioChunkPayload("loopbackclip", 0, 0, 1, true, clip);

            var clientReceived = new List<byte[]>();
            clientSession.MessageReceived += clientReceived.Add;

            long transferId = 42;
            var frames = BuildFragmentFrames(original, transferId);

            // Steamworks P2P limit assertions: paced drain can never overflow because every frame is
            // bounded and the transfer fits well within the per-transfer fragment cap.
            Assert.That(frames.Count, Is.LessThanOrEqualTo(CoopProtocol.MAX_TRANSPORT_FRAGMENT_COUNT));
            Assert.That(frames.All(f => f.Length <= CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES + 18), Is.True,
                "a fragment frame exceeded the 12,288-byte payload budget");

            foreach (byte[] frame in frames)
                Assert.That(hostSession.SendMessage(frame), Is.True);

            PumpUntil(() => clientReceived.Any(m => m.SequenceEqual(original)));

            Assert.That(clientReceived.Any(m => m.SequenceEqual(original)), Is.True,
                "the fragmented bulk transfer never reassembled into the original message");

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
        /// GOALS.md Run 7 Part 3 (host transfer): three consecutive authority swaps (A → B → A → B)
        /// must keep both peers in sync — the <see cref="SteamP2PSession.IsHost"/> flag, the
        /// Transfer-Host button predicate, and the deterministic Aim/Tap roles flip on every swap,
        /// and the demoted peer must immediately accept the newly promoted host's carousel
        /// state/selection/scroll even though the new host restarts its viewport sequence counter
        /// (a stale seed left over from the previous host would otherwise reject every fresh
        /// snapshot and freeze the mirror).
        /// </summary>
        [Test]
        public void Test_ConsecutiveHostTransfersSwapAuthorityAndCarouselState()
        {
            var hostSelectSync = new CoopSongSelectSync(hostSession);
            var clientSelectSync = new CoopSongSelectSync(clientSession);
            var hostGameplaySync = new CoopGameplaySync(hostSession);
            var clientGameplaySync = new CoopGameplaySync(clientSession);

            try
            {
                int hostChangedFires = 0;
                hostSession.HostChanged += () => hostChangedFires++;
                clientSession.HostChanged += () => hostChangedFires++;

                // A → B → A → B: even swaps promote the client session, odd swaps promote the host session.
                for (int swap = 0; swap < 3; swap++)
                {
                    bool clientPromoted = swap % 2 == 0;

                    SteamP2PSession from = clientPromoted ? hostSession : clientSession;
                    SteamP2PSession to = clientPromoted ? clientSession : hostSession;
                    CoopSongSelectSync fromSync = clientPromoted ? hostSelectSync : clientSelectSync;
                    CoopSongSelectSync toSync = clientPromoted ? clientSelectSync : hostSelectSync;
                    CoopGameplaySync fromGameplaySync = clientPromoted ? hostGameplaySync : clientGameplaySync;
                    CoopGameplaySync toGameplaySync = clientPromoted ? clientGameplaySync : hostGameplaySync;

                    // The current host drives the carousel first. The high sequence id becomes the
                    // stale seed that the promoted peer must discard before it can accept the new
                    // host's fresh counter.
                    long staleSequence = 100 + swap * 10;
                    string beforeTitle = $"BeforeSwap{swap}";

                    Assert.That(fromSync.PushLocalState(MakeSelectState(beforeTitle)), Is.True);
                    Assert.That(fromSync.PushViewport(MakeViewport(staleSequence, beforeTitle)), Is.True);

                    PumpUntil(() => toSync.State.Value.Title == beforeTitle
                                   && toSync.LatestViewport?.SequenceId == staleSequence);

                    Assert.That(toSync.LatestViewport?.SequenceId, Is.EqualTo(staleSequence));
                    Assert.That(toSync.LatestViewport?.SearchText, Is.EqualTo(beforeTitle));

                    // Only the current host may hand authority over.
                    Assert.That(to.TransferHost(), Is.False, "a non-host must not be able to transfer host");
                    Assert.That(from.IsHost, Is.True);

                    // The swap itself.
                    Assert.That(from.TransferHost(), Is.True);

                    PumpUntil(() => to.IsHost && !from.IsHost);

                    // 1. Authority/role flags flip cleanly on both sides and the connection survives.
                    Assert.That(to.IsHost, Is.True);
                    Assert.That(from.IsHost, Is.False);
                    Assert.That(to.IsCoopSessionActive, Is.True);
                    Assert.That(from.IsCoopSessionActive, Is.True);
                    Assert.That(to.State.Value, Is.EqualTo(SteamSessionState.Connected));
                    Assert.That(from.State.Value, Is.EqualTo(SteamSessionState.Connected));
                    Assert.That(to.PeerCount.Value, Is.EqualTo(1));
                    Assert.That(from.PeerCount.Value, Is.EqualTo(1));

                    // The Transfer-Host button predicate (CoopTransferHostButton.updateVisibility) is
                    // visible only for the current host. The drawable needs a live game host, but it
                    // re-evaluates exactly these session signals on every HostChanged / IsHostBindable change.
                    Assert.That(TransferHostButtonVisible(to, toGameplaySync), Is.True,
                        $"swap {swap}: the newly promoted host must show the Transfer-Host button");
                    Assert.That(TransferHostButtonVisible(from, fromGameplaySync), Is.False,
                        $"swap {swap}: the demoted peer must not show the Transfer-Host button");

                    // Deterministic roles: the new host takes Aim, the demoted player takes Tap.
                    Assert.That(to.LocalRole.Value, Is.EqualTo(CoopRole.Aim));
                    Assert.That(from.LocalRole.Value, Is.EqualTo(CoopRole.Tap));
                    Assert.That(to.PeerRole.Value, Is.EqualTo(CoopRole.Tap));
                    Assert.That(from.PeerRole.Value, Is.EqualTo(CoopRole.Aim));

                    // HostChanged fired once on each side for this swap.
                    Assert.That(hostChangedFires, Is.EqualTo((swap + 1) * 2),
                        $"swap {swap}: HostChanged must fire on both peers");

                    // The promoted peer discarded the stale viewport seed — otherwise the new host's
                    // fresh counter (starting again at 1) would be rejected by the ordering guard.
                    Assert.That(toSync.LatestViewport, Is.Null, $"swap {swap}: the stale viewport seed must be cleared");
                    Assert.That(fromSync.LatestViewport, Is.Null);

                    // 2. The newly promoted host can immediately drive state updates: a fresh sequence
                    //    counter that a stale seed would have rejected must be accepted without stalling.
                    string afterTitle = $"AfterSwap{swap}-1";

                    Assert.That(toSync.PushLocalState(MakeSelectState(afterTitle)), Is.True);
                    Assert.That(toSync.PushViewport(MakeViewport(1, afterTitle)), Is.True);

                    PumpUntil(() => fromSync.State.Value.Title == afterTitle
                                   && fromSync.LatestViewport?.SequenceId == 1);

                    Assert.That(fromSync.LatestViewport?.SequenceId, Is.EqualTo(1),
                        "the demoted peer must accept the new host's fresh sequence numbering");
                    Assert.That(fromSync.LatestViewport?.ScrollOffset, Is.EqualTo(123.5));
                    Assert.That(fromSync.State.Value.Title, Is.EqualTo(afterTitle));

                    // …and it can keep driving updates immediately afterwards.
                    string afterTitle2 = $"AfterSwap{swap}-2";

                    Assert.That(toSync.PushLocalState(MakeSelectState(afterTitle2)), Is.True);
                    Assert.That(toSync.PushViewport(MakeViewport(2, afterTitle2)), Is.True);

                    PumpUntil(() => fromSync.State.Value.Title == afterTitle2
                                   && fromSync.LatestViewport?.SequenceId == 2);

                    Assert.That(fromSync.LatestViewport?.SequenceId, Is.EqualTo(2));
                    Assert.That(fromSync.State.Value.Title, Is.EqualTo(afterTitle2));
                }

                // Gameplay never started, so the button predicate stays gated purely by host state.
                Assert.That(hostGameplaySync.IsActive, Is.False);
                Assert.That(clientGameplaySync.IsActive, Is.False);
            }
            finally
            {
                hostSelectSync.Dispose();
                clientSelectSync.Dispose();
                hostGameplaySync.Dispose();
                clientGameplaySync.Dispose();
            }
        }

        /// <summary>
        /// A round aborted before gameplay start (unowned map, resolution failure, user navigating away)
        /// must not leave the peer holding an orphaned active round — the abort is broadcast as a load
        /// cancel so the peer's loader releases immediately instead of waiting out the ready-timeout
        /// fallback and then stranding an active round (which hides the transfer-host button).
        /// </summary>
        [Test]
        public void Test_PreGameplayAbortNotifiesPeerAndReleasesBothRounds()
        {
            var hostSync = new CoopGameplaySync(hostSession);
            var clientSync = new CoopGameplaySync(clientSession);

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

            Assert.That(hostSync.BroadcastGameplayStart(888, "watchdog"), Is.True);
            PumpUntil(() => clientSync.IsActive);

            hostSync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);

            Assert.That(hostSync.IsActive, Is.True, "round must stay active while the grace window is open");

            PumpUntil(() => !hostSync.IsActive);

            Assert.That(hostSync.IsActive, Is.False, "watchdog must release a round whose peer never completes");
            Assert.That(clientSync.IsActive, Is.True, "the watchdog release is local-only — the peer's round is unaffected");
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

        /// <summary>Builds a selection-state snapshot tagged with <paramref name="title"/> so the receiver can identify it.</summary>
        private static CoopSongSelectState MakeSelectState(string title) => new CoopSongSelectState
        {
            BeatmapSetOnlineID = 1234,
            BeatmapOnlineID = 5678,
            BeatmapMD5Hash = "loopbackmd5loopbackmd5loopbackmd5",
            Title = title,
            Artist = "peersu!",
            Creator = "loopback",
            DifficultyName = "Another",
            StarRating = 5.5,
            BPM = 180,
            Length = 120,
        };

        /// <summary>Builds a viewport snapshot with the given sequence id and search text so the receiver can identify it.</summary>
        private static CoopSongSelectViewport MakeViewport(long sequenceId, string searchText) => new CoopSongSelectViewport
        {
            SequenceId = sequenceId,
            SelectedIndex = 3,
            ScrollOffset = 123.5,
            ViewportHeight = 400,
            ContentHeight = 2000,
            TotalFilteredCount = 10,
            SearchText = searchText,
            SortMode = "Beatmap",
            GroupMode = "None",
        };

        /// <summary>
        /// Mirrors the visibility predicate of the Transfer-Host toolbar button
        /// (<c>CoopTransferHostButton.updateVisibility</c>): an active co-op session, the local peer is the
        /// host, and no gameplay round is running. The drawable itself needs a live game host, but it
        /// re-evaluates exactly these session signals on every <c>HostChanged</c> / <c>IsHostBindable</c>
        /// change — note <c>IsHostBindable</c> only tracks on the real update thread, so the predicate is
        /// checked against the plain <see cref="SteamP2PSession.IsHost"/> flag here.
        /// </summary>
        private static bool TransferHostButtonVisible(SteamP2PSession session, CoopGameplaySync gameplaySync)
            => session.IsCoopSessionActive && session.IsHost && gameplaySync?.IsActive != true;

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