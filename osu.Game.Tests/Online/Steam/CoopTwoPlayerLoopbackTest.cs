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
    /// <item>round lifecycle transitions including restart-after-deactivation reactivation
    ///       (GOALS.md Run 7 Part 3 bug 2 regression).</item>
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