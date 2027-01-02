// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.IO;
using System.Text;
using osu.Framework.Bindables;
using osu.Framework.Logging;
using osu.Game.Rulesets.Scoring;
using Steamworks.Data;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Wire protocol for co-op gameplay sync (M8b): the map-start ready handshake, completion
    /// reporting, playback control and score/HUD reconciliation messages.
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Host-initiated gameplay start. Carries the globally-synced beatmap identity so the client
        /// can verify it is starting the same map.
        /// Wire format: <c>[id][int beatmapOnlineId][string beatmapHash]</c>.
        /// </summary>
        public const byte MSG_GAMEPLAY_START = 0x07;

        /// <summary>
        /// Confirms the sender has finished loading its beatmap and its gameplay clock may start.
        /// Wire format: <c>[id]</c> (1 byte exactly).
        /// </summary>
        public const byte MSG_GAMEPLAY_READY = 0x08;

        /// <summary>
        /// Reports that the sender's gameplay run has finished (completed / failed / exited).
        /// Wire format: <c>[id][byte outcome]</c> (2 bytes exactly).
        /// </summary>
        public const byte MSG_GAMEPLAY_COMPLETE = 0x09;

        /// <summary>
        /// Playback control request (pause / resume / restart / exit / skip) with the sender's current
        /// beatmap time so the receiver can align its own clock.
        /// Wire format: <c>[id][byte control][double timestampMs]</c> (10 bytes exactly).
        /// </summary>
        public const byte MSG_PLAYBACK_CONTROL = 0x0A;

        /// <summary>
        /// Throttled score/HUD snapshot used for both-players-see-identical-numbers reconciliation.
        /// Wire format: <c>[id][long totalScore][double health]</c> (17 bytes exactly).
        /// </summary>
        public const byte MSG_SCORE_UPDATE = 0x0B;

        /// <summary>
        /// Recovery request: the sender is still waiting for the peer's ready confirmation. If the peer
        /// has already sent ready it should resend it (the original packet may have been lost in transit).
        /// Wire format: <c>[id]</c> (1 byte exactly).
        /// </summary>
        public const byte MSG_READY_REQUEST = 0x0C;

        /// <summary>
        /// Confirms the sender has entered <see cref="Screens.Play.Player"/> and is ready to start
        /// its gameplay clock immediately (eliminates post-load transition / audio-init drift).
        /// Wire format: <c>[id]</c> (1 byte exactly).
        /// </summary>
        public const byte MSG_GAMEPLAY_CLOCK_READY = 0x25;

        /// <summary>
        /// Break skip: the sender skipped the current beatmap break and both players should jump to the
        /// same target beatmap time so the break is skipped in lockstep.
        /// Wire format: <c>[id][double targetSongTimeMs]</c> (9 bytes exactly).
        /// </summary>
        public const byte MSG_BREAK_SKIP = 0x17;

        /// <summary>Gameplay completion outcomes (see <see cref="MSG_GAMEPLAY_COMPLETE"/>).</summary>
        public const byte GAMEPLAY_OUTCOME_COMPLETED = 0;
        public const byte GAMEPLAY_OUTCOME_FAILED = 1;
        public const byte GAMEPLAY_OUTCOME_EXITED = 2;

        /// <summary>Playback control actions (see <see cref="MSG_PLAYBACK_CONTROL"/>).</summary>
        public const byte PLAYBACK_PAUSE = 0;
        public const byte PLAYBACK_RESUME = 1;
        public const byte PLAYBACK_RESTART = 2;
        public const byte PLAYBACK_EXIT = 3;

        /// <summary>
        /// Peersu! (Run 4 Part 1): the sender cancelled or exited the pre-gameplay loader. The receiver
        /// should immediately exit its own loader, reset round state and show a cancellation notice —
        /// instead of hanging on "Waiting for peer..." until the ready-timeout fallback fires.
        /// </summary>
        public const byte PLAYBACK_CANCEL_LOAD = 4;

        /// <summary>
        /// Peersu! Part 3: the sender skipped a skippable section (e.g. the intro) and carried its
        /// post-skip beatmap time, so the receiver seeks to the exact same point and both players
        /// resume in lockstep (see <see cref="CoopGameplaySync.BroadcastPlaybackControl"/>).
        /// </summary>
        public const byte PLAYBACK_SKIP = 5;

        /// <summary>Maximum accepted beatmap hash length in a gameplay-start message (defensive bound).</summary>
        private const int MAX_GAMEPLAY_HASH_LENGTH = 64;

        public static byte[] GameplayStartPayload(int beatmapOnlineId, string beatmapHash)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_GAMEPLAY_START);
                writer.Write(beatmapOnlineId);
                writer.Write(beatmapHash ?? string.Empty);
            }

            return stream.ToArray();
        }

        public static bool TryParseGameplayStart(byte[] data, out int beatmapOnlineId, out string beatmapHash)
        {
            beatmapOnlineId = 0;
            beatmapHash = string.Empty;

            if (data == null || data.Length < 6 || data[0] != MSG_GAMEPLAY_START)
                return false;

            // defensive bound: the length-prefixed string can never exceed the buffer.
            if (data.Length > 5 + MAX_GAMEPLAY_HASH_LENGTH + 3)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte(); // message id

                beatmapOnlineId = reader.ReadInt32();
                if (beatmapOnlineId < 0)
                    return false;

                beatmapHash = reader.ReadString();
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        public static byte[] GameplayReadyPayload()
        {
            return new[] { MSG_GAMEPLAY_READY };
        }

        public static bool TryParseGameplayReady(byte[] data)
        {
            return data != null && data.Length == 1 && data[0] == MSG_GAMEPLAY_READY;
        }

        public static byte[] ReadyRequestPayload()
        {
            return new[] { MSG_READY_REQUEST };
        }

        public static bool TryParseReadyRequest(byte[] data)
        {
            return data != null && data.Length == 1 && data[0] == MSG_READY_REQUEST;
        }

        public static byte[] GameplayClockReadyPayload()
        {
            return new[] { MSG_GAMEPLAY_CLOCK_READY };
        }

        public static bool TryParseGameplayClockReady(byte[] data)
        {
            return data != null && data.Length == 1 && data[0] == MSG_GAMEPLAY_CLOCK_READY;
        }

        public static byte[] GameplayCompletePayload(byte outcome)
        {
            return new[] { MSG_GAMEPLAY_COMPLETE, outcome };
        }

        public static bool TryParseGameplayComplete(byte[] data, out byte outcome)
        {
            outcome = GAMEPLAY_OUTCOME_EXITED;

            if (data == null || data.Length != 2 || data[0] != MSG_GAMEPLAY_COMPLETE)
                return false;

            if (data[1] > GAMEPLAY_OUTCOME_EXITED)
                return false;

            outcome = data[1];
            return true;
        }

        public static byte[] PlaybackControlPayload(byte control, double timestampMs)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_PLAYBACK_CONTROL);
                writer.Write(control);
                writer.Write(timestampMs);
            }

            return stream.ToArray();
        }

        public static bool TryParsePlaybackControl(byte[] data, out byte control, out double timestampMs)
        {
            control = PLAYBACK_PAUSE;
            timestampMs = 0;

            if (data == null || data.Length != 10 || data[0] != MSG_PLAYBACK_CONTROL)
                return false;

            if (data[1] > PLAYBACK_SKIP)
                return false;

            double timestamp = data.ReadDoubleAt(2);

            // Peersu! bugfix (intro skip sync): only NaN/Infinity are invalid — negative song-times are
            // legitimate for pre-roll pauses and intro skips whose post-skip clock position is still
            // pre-zero. Stale/negative targets are handled receiver-side by the forward-only stale guard.
            if (double.IsNaN(timestamp) || double.IsInfinity(timestamp))
                return false;

            control = data[1];
            timestampMs = timestamp;
            return true;
        }

        public static byte[] ScoreUpdatePayload(long totalScore, double health)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_SCORE_UPDATE);
                writer.Write(totalScore);
                writer.Write(health);
            }

            return stream.ToArray();
        }

        public static bool TryParseScoreUpdate(byte[] data, out long totalScore, out double health)
        {
            totalScore = 0;
            health = 0;

            if (data == null || data.Length != 17 || data[0] != MSG_SCORE_UPDATE)
                return false;

            double rawHealth = data.ReadDoubleAt(9);
            if (double.IsNaN(rawHealth) || double.IsInfinity(rawHealth) || rawHealth < 0)
                return false;

            totalScore = BitConverter.ToInt64(data, 1);
            health = Math.Min(rawHealth, 1);
            return true;
        }

        public static byte[] BreakSkipPayload(double targetSongTimeMs)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_BREAK_SKIP);
                writer.Write(targetSongTimeMs);
            }

            return stream.ToArray();
        }

        public static bool TryParseBreakSkip(byte[] data, out double targetSongTimeMs)
        {
            targetSongTimeMs = 0;

            if (data == null || data.Length != 9 || data[0] != MSG_BREAK_SKIP)
                return false;

            double rawTarget = data.ReadDoubleAt(1);
            if (double.IsNaN(rawTarget) || double.IsInfinity(rawTarget) || rawTarget < 0)
                return false;

            targetSongTimeMs = rawTarget;
            return true;
        }

        private static double ReadDoubleAt(this byte[] data, int offset)
        {
            return BitConverter.ToDouble(data, offset);
        }
    }

    /// <summary>
    /// Co-op gameplay sync service (M8b): coordinates the map-start ready handshake, completion
    /// reporting, playback control and score reconciliation between the two peers.
    /// <para>
    /// Lifecycle: the host calls <see cref="BroadcastGameplayStart"/> when it locks in a map; both
    /// players then send <see cref="SendPlayerReady"/> once their beatmap is loaded. PlayerLoader
    /// holds each side until <see cref="BothPlayersReady"/> becomes true (the biased score-authority
    /// side additionally waits <see cref="ClockStartStaggerMs"/>), after which the gameplay clock
    /// starts locally on both peers. Completion is reported via <see cref="SendGameplayComplete"/>; the
    /// service deactivates once both peers have reported.
    /// </para>
    /// <para>
    /// All events are raised on the update thread ( SteamP2PSession marshals relay messages onto the
    /// game's update scheduler), so handlers may touch game state directly.
    /// </para>
    /// </summary>
    public class CoopGameplaySync : IDisposable
    {
        /// <summary>
        /// Raised when the host announces that gameplay is starting. Arguments: beatmap online id,
        /// beatmap hash. The client uses this to auto-start the globally-synced map.
        /// </summary>
        public event Action<int, string> GameplayStartReceived;

        /// <summary>Raised when the peer confirms its beatmap is loaded and ready.</summary>
        public event Action PeerReadyReceived;

        /// <summary>Raised when the peer confirms it has entered Player and is ready to start its gameplay clock.</summary>
        public event Action PeerClockReadyReceived;

        /// <summary>Raised when the peer reports its run finished. Argument: outcome code.</summary>
        public event Action<byte> GameplayCompleteReceived;

        /// <summary>
        /// Raised when the peer requests a playback change. Arguments: control code, sender's
        /// current beatmap time in milliseconds.
        /// </summary>
        public event Action<byte, double> PlaybackControlReceived;

        /// <summary>
        /// Peersu! (Run 4 Part 1): raised when the peer cancelled/exited the pre-gameplay loader
        /// (<see cref="Screens.Play.PlayerLoader"/>). The round is deactivated locally before this
        /// fires; listeners should exit any loader, return to song select and show a notice.
        /// </summary>
        public event Action LoadCancelReceived;

        /// <summary>
        /// Raised when the authoritative player judges a hit object (AimBias / TapBias / CoBias).
        /// Arguments: hit object index, authoritative judgment result. The local player applies
        /// it only when it differs from its own local prediction (diff-only correction).
        /// </summary>
        public event Action<int, HitResult> JudgmentSyncReceived;

        /// <summary>
        /// Raised locally on the Co-Bias evaluator when it computes a timestamp-evaluated judgment,
        /// so the evaluator applies the exact same diff-only correction to itself as to the peer.
        /// </summary>
        public event Action<int, HitResult> CoBiasJudgmentEvaluated;

        /// <summary>
        /// Raised when a map-clock-timestamped tap edge arrives in Co-Bias.
        /// Arguments: songTimeMs, actionCode, pressed.
        /// </summary>
        public event Action<double, int, bool> TimestampedTapReceived;

        /// <summary>
        /// Raised when an authoritative HUD snapshot arrives (~30Hz + on judgment / fail changes).
        /// The non-authoritative player locks its HUD to the snapshot's values.
        /// </summary>
        public event Action<CoopHudSnapshot> HudSyncReceived;

        /// <summary>Raised on each throttled score/HUD snapshot from the peer.</summary>
        public event Action<long, double> ScoreSnapshotReceived;

        /// <summary>
        /// Raised when the peer skips the current beatmap break. Argument: the target beatmap time in
        /// milliseconds both players should seek to so the break is skipped in lockstep.
        /// </summary>
        public event Action<double> BreakSkipReceived;

        /// <summary>
        /// Raised on any state transition (activation, readiness change, completion, deactivation).
        /// Listeners should re-read <see cref="IsActive"/> / <see cref="BothPlayersReady"/> etc.
        /// </summary>
        public event Action StateChanged;

        /// <summary>Whether a co-op gameplay round is currently in progress (started, not yet finished by both).</summary>
        public bool IsActive { get; private set; }

        /// <summary>
        /// Whether the local gameplay clock is currently paused. Bound by <see cref="osu.Game.Screens.Play.Player"/> to the clock's own
        /// IsPaused, kept as co-op pause-state awareness. The menu-cursor ghost overlay no longer reads it — it is
        /// hidden for the whole co-op round (paused included), since the bridge streams the peer's real cursor in
        /// gamefield space during a round. Defaults to false until Player binds it.
        /// </summary>
        public readonly BindableBool IsPaused = new BindableBool();

        /// <summary>Whether a co-op session (peer connection) is currently active.</summary>
        public bool IsCoopSessionActive => session.IsCoopSessionActive;

        /// <summary>Whether the local player has confirmed readiness.</summary>
        public bool LocalPlayerReady { get; private set; }

        /// <summary>Whether the peer has confirmed readiness.</summary>
        public bool PeerPlayerReady { get; private set; }

        /// <summary>True once both players have confirmed readiness; both gameplay clocks may start.</summary>
        public bool BothPlayersReady => LocalPlayerReady && PeerPlayerReady;

        /// <summary>Whether the local player has entered Player and confirmed it is ready to start its gameplay clock.</summary>
        public bool LocalClockReady { get; private set; }

        /// <summary>Whether the peer has entered Player and confirmed it is ready to start its gameplay clock.</summary>
        public bool PeerClockReady { get; private set; }

        /// <summary>True once both players are inside Player and ready to start their gameplay clocks together.</summary>
        public bool BothClocksReady => LocalClockReady && PeerClockReady;

        /// <summary>Whether the peer's clock-ready packet arrived before this side sent its own clock-ready packet.</summary>
        public bool PeerClockReadyArrivedFirst { get; private set; }

        /// <summary>Whether the local player has reported completion.</summary>
        public bool LocalPlayerCompleted { get; private set; }

        /// <summary>Whether the peer has reported completion.</summary>
        public bool PeerPlayerCompleted { get; private set; }

        /// <summary>
        /// Peersu! (intro-skip handshake): a peer intro skip that arrived before this client's round was
        /// accepted (its gameplay clock not yet started) is queued here instead of being dropped. The fresh
        /// Player consumes it via <see cref="ConsumePendingPlaybackSkip"/> once its clock starts, so an intro
        /// skip fired during the peer's load can never desync one client from the other — live-verified
        /// failure: a skip broadcast while the VM client's map hadn't started was silently dropped
        /// one-sided and the two clocks diverged permanently. Cleared on every round reset / restart /
        /// deactivation so a stale target can never leak into a later round.
        /// </summary>
        private double? pendingPlaybackSkipTimestampMs;

        /// <summary>The song-time (ms) of a queued peer intro skip awaiting round acceptance, if any.</summary>
        public double? PendingPlaybackSkipTimestampMs => pendingPlaybackSkipTimestampMs;

        /// <summary>
        /// Consumes and returns the queued intro-skip target (if any), clearing it. Player calls this once its
        /// gameplay clock starts (round accepted) so a skip received before load is applied exactly once; later
        /// callers get null. Returns null when nothing is queued.
        /// </summary>
        public double? ConsumePendingPlaybackSkip()
        {
            double? target = pendingPlaybackSkipTimestampMs;
            pendingPlaybackSkipTimestampMs = null;
            return target;
        }

        /// <summary>Most recent total score reported by the peer (for HUD reconciliation).</summary>
        public long PeerTotalScore { get; private set; }

        /// <summary>Most recent health value reported by the peer (for HUD reconciliation).</summary>
        public double PeerHealth { get; private set; }

        /// <summary>
        /// The active sync bias mode, mirrored from the session's bindable. Every session starts
        /// from <see cref="CoopSyncBias.Balanced"/> — no host authority.
        /// </summary>
        public CoopSyncBias SyncBias => session.SyncBias.Value;

        /// <summary>
        /// Whether the local player holds hit authority for the current round: the Aimer in
        /// AimBias, the Tapper in TapBias, nobody in Balanced. The authority sends per-object
        /// judgment corrections (MSG_JUDGMENT_SYNC).
        /// </summary>
        public bool IsSimulationAuthority => SyncBias switch
        {
            CoopSyncBias.AimBias => session.LocalRole.Value == CoopRole.Aim,
            CoopSyncBias.TapBias => session.LocalRole.Value == CoopRole.Tap,
            _ => false,
        };

        /// <summary>
        /// Whether the local player is the Co-Bias timestamp evaluator (the Aimer in CoBias, who holds
        /// the exact cursor history and evaluates incoming timestamped taps + 1 ms hold sweeps).
        /// </summary>
        public bool IsCoBiasEvaluator => SyncBias == CoopSyncBias.CoBias
                                         && session.LocalRole.Value == CoopRole.Aim;

        /// <summary>
        /// Whether the local player broadcasts authoritative HUD snapshots (MSG_HUD_SYNC): the
        /// simulation authority in AimBias / TapBias, or the Aimer in CoBias. Nobody in Balanced —
        /// both sides run their own raw simulation (no host privilege).
        /// </summary>
        public bool IsHudAuthority => SyncBias switch
        {
            CoopSyncBias.Balanced => false,
            CoopSyncBias.CoBias => session.LocalRole.Value == CoopRole.Aim,
            _ => IsSimulationAuthority,
        };

        /// <summary>
        /// Whether the peer's ready packet arrived before this side sent its own ready packet for the
        /// current round/restart. Used by <see cref="ClockStartStaggerMs"/> to compensate for the
        /// one-way latency asymmetry of the ready handshake.
        /// </summary>
        public bool PeerReadyArrivedFirst { get; private set; }

        /// <summary>
        /// Milliseconds the biased score-authority player — the Aimer in AimBias, the Tapper in
        /// TapBias — delays leaving PlayerLoader after both players are ready. The unbiased player's
        /// inputs then arrive at the biased player's matching beatmap time after one-way latency.
        /// Uses the recent low-water RTT so a single update-thread stall cannot create a large one-sided
        /// start delay, and compensates for which side completed the ready handshake first (delaying
        /// by full RTT when authority readies second, or 0 ms when authority readies first).
        /// 0 in Balanced or until three RTT samples exist.
        /// </summary>
        public double ClockStartStaggerMs
        {
            get
            {
                bool isAuthority = SyncBias switch
                {
                    CoopSyncBias.AimBias => session.LocalRole.Value == CoopRole.Aim,
                    CoopSyncBias.TapBias => session.LocalRole.Value == CoopRole.Tap,
                    _ => false,
                };

                if (!isAuthority)
                    return 0;

                // Account for ready-handshake asymmetry (L = RTT / 2):
                // - If peer's READY arrived first, this side sends READY second: peer receives it at t0 + L
                //   and starts then, so delay by full RTT (2L) to start at t0 + 2L (+L after peer).
                // - If this side sent READY first, peer sends READY second and starts at t0; this side
                //   receives it at t0 + L already — delay by 0 to keep the exact +L stagger.
                return PeerReadyArrivedFirst ? session.ClockStartRttMs : 0;
            }
        }

        /// <summary>
        /// Milliseconds the biased score-authority player delays starting its gameplay clock inside
        /// <see cref="Screens.Play.Player"/> after both players send <see cref="CoopProtocol.MSG_GAMEPLAY_CLOCK_READY"/>.
        /// Mirrors <see cref="ClockStartStaggerMs"/> using the clock-ready handshake order.
        /// </summary>
        public double ClockReadyStaggerMs
        {
            get
            {
                bool isAuthority = SyncBias switch
                {
                    CoopSyncBias.AimBias => session.LocalRole.Value == CoopRole.Aim,
                    CoopSyncBias.TapBias => session.LocalRole.Value == CoopRole.Tap,
                    _ => false,
                };

                if (!isAuthority)
                    return 0;

                return PeerClockReadyArrivedFirst ? session.ClockStartRttMs : 0;
            }
        }

        /// <summary>
        /// Whether the local non-authoritative player predicts hits locally: only the Aimer in TapBias,
        /// whose own taps are gated off and therefore needs Relax-style cursor prediction for zero-latency
        /// feedback while the Tapper stays authoritative. The AimBias Tapper deliberately does NOT predict:
        /// its real clicks judge normally against the injected peer cursor (instant local feedback), and the
        /// authoritative Aimer reconciles any diff via MSG_JUDGMENT_SYNC. Fabricating presses there instead
        /// both auto-judged objects without input and held LeftButton down long enough for the framework's
        /// Unique-mode key-binding guard to swallow the Tapper's physical clicks (hit-registration bug).
        /// Misses remain deferred until authority confirms them.
        /// </summary>
        public bool ShouldPredictLocalHits => session.IsCoopSessionActive
                                              && SyncBias is CoopSyncBias.TapBias or CoopSyncBias.CoBias
                                              && session.LocalRole.Value == CoopRole.Aim;

        /// <summary>
        /// Latest smoothed round-trip time (ms) reported by the session (EMA of PING / PONG). Used for
        /// the clock-start stagger and miss-deferral fallback timing on the non-authoritative player.
        /// </summary>
        public double SmoothedRttMs => session.SmoothedRttMs;

        /// <summary>Low-water RTT estimate used for the next bias-mode gameplay start.</summary>
        public double ClockStartRttMs => session.ClockStartRttMs;

        /// <summary>The latest raw RTT sample, which may include a short local update-thread stall.</summary>
        public double LatestPingSampleMs => session.LatestPingSampleMs;

        /// <summary>Mean absolute change between consecutive one-way latency samples, in milliseconds.</summary>
        public double SmoothedJitterMs => session.SmoothedJitterMs;

        private readonly SteamP2PSession session;
        private bool disposed;

        /// <summary>
        /// Grace period (ms) after the local player has reported round completion while the peer has not:
        /// if the peer's completion still hasn't arrived, release the round locally so it can never stay
        /// stuck active (the peer exited via a path that doesn't report completion, aborted before gameplay,
        /// or its round was already inactive when it finished). The peer runs the same watchdog, so the
        /// silent side self-heals too. The release is local-only — the peer keeps playing unaffected.
        /// Settable so headless loopback tests can verify the release without waiting the full window.
        /// </summary>
        public double CompletionWatchdogGraceMs { get; set; } = 15000;

        /// <summary>
        /// Bumped whenever the round state is reset or released, so watchdog tasks scheduled for a previous
        /// round can never fire against a new one.
        /// </summary>
        private int completionWatchdogGeneration;

        public CoopGameplaySync(SteamP2PSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));

            session.MessageReceived += ProcessIncomingMessage;
            session.PeerDisconnected += onPeerDisconnected;
        }

        /// <summary>
        /// Host-only: announces the start of a co-op gameplay round for the given beatmap and resets
        /// all readiness/completion state. Returns false when not host, not connected or disposed.
        /// </summary>
        public bool BroadcastGameplayStart(int beatmapOnlineId, string beatmapHash)
        {
            // GOALS.md Part 1: the song-select driver (peer is Mirrored) may announce, or — with neither side
            // mirroring (both Free) — the host retains the legacy round-start authority.
            if (disposed || !session.CanBroadcastGameplayStart)
                return false;

            resetRoundState();

            // Part 4 (Run 2): re-broadcast the host's current role on every round start (reliable) so
            // both peers' switches stay inverse-mirrored even if an earlier role packet was lost.
            session.SendMessage(CoopProtocol.RoleChangePayload(session.LocalRole.Value), SendType.Reliable);

            return session.SendMessage(CoopProtocol.GameplayStartPayload(beatmapOnlineId, beatmapHash));
        }

        /// <summary>
        /// Confirms the local player's beatmap is loaded and its gameplay clock may start. No-op
        /// unless a round is active and readiness has not already been sent.
        /// </summary>
        public void SendPlayerReady()
        {
            if (disposed || !IsActive || LocalPlayerReady)
                return;

            LocalPlayerReady = true;
            StateChanged?.Invoke();

            bool sent = session.SendMessage(CoopProtocol.GameplayReadyPayload());
            Logger.Log($"Peersu!: ready confirmed; ready packet {(sent ? "sent" : "SEND FAILED (no active connection)")}.");
        }

        /// <summary>
        /// Confirms the local player has entered <see cref="Screens.Play.Player"/> and is ready to start
        /// its gameplay clock immediately. Sent reliable + no-nagle so both clocks start in tight lockstep.
        /// </summary>
        public void SendClockReady()
        {
            if (disposed || !IsActive || LocalClockReady)
                return;

            LocalClockReady = true;
            StateChanged?.Invoke();

            bool sent = session.SendMessage(CoopProtocol.GameplayClockReadyPayload(), SendType.Reliable | SendType.NoNagle);
            Logger.Log($"Peersu!: clock-ready confirmed; packet {(sent ? "sent" : "SEND FAILED (no active connection)")}.");
        }

        /// <summary>
        /// Sends a ready-recovery request. The waiting side calls this periodically while it has not
        /// yet received the peer's ready confirmation; the peer, if it has already sent ready, resends it.
        /// This recovers from a lost ready packet instead of falling through to the timeout fallback.
        /// </summary>
        public void SendReadyRequest()
        {
            if (disposed || !IsActive)
                return;

            session.SendMessage(CoopProtocol.ReadyRequestPayload());
        }

        /// <summary>
        /// Reports that the local run finished. No-op unless a round is active and the local player
        /// has not already reported. The service deactivates once both peers have reported.
        /// </summary>
        public void SendGameplayComplete(byte outcome)
        {
            if (disposed || !IsActive || LocalPlayerCompleted || outcome > CoopProtocol.GAMEPLAY_OUTCOME_EXITED)
                return;

            LocalPlayerCompleted = true;

            if (PeerPlayerCompleted)
                deactivate();
            else
            {
                StateChanged?.Invoke();
                scheduleCompletionGraceWatchdog();
            }

            session.SendMessage(CoopProtocol.GameplayCompletePayload(outcome));
        }

        /// <summary>
        /// Resets the round's ready state (both players must re-confirm readiness) while keeping the
        /// round active. Used when gameplay restarts from the pause menu: the fresh player instances
        /// re-run the ready handshake instead of trusting stale readiness from the previous run.
        /// </summary>
        public void ResetRoundReadyState()
        {
            // Peersu! (intro-skip handshake): a restart is a fresh run — drop any queued peer skip so the new
            // player instance's clock start can never re-apply a target from the previous run.
            pendingPlaybackSkipTimestampMs = null;

            if (disposed || !IsActive)
                return;

            if (!LocalPlayerReady && !PeerPlayerReady && !LocalClockReady && !PeerClockReady)
                return;

            // Note: deliberately no StateChanged here — that event drives the completion gating in
            // Player (it would otherwise report a spurious EXITED/FAILED completion mid-round). The
            // fresh handshake is driven by the new ready packets instead.
            LocalPlayerReady = false;
            PeerPlayerReady = false;
            PeerReadyArrivedFirst = false;
            LocalClockReady = false;
            PeerClockReady = false;
            PeerClockReadyArrivedFirst = false;
        }

        /// <summary>
        /// Broadcasts a playback control request (pause / resume / restart / exit / cancel-load / skip). Either
        /// player may send; the peer applies it via <see cref="PlaybackControlReceived"/> — except
        /// <see cref="CoopProtocol.PLAYBACK_CANCEL_LOAD"/>, which is intercepted and raised as <see cref="LoadCancelReceived"/>.
        /// </summary>
        public bool BroadcastPlaybackControl(byte control, double timestampMs)
        {
            bool exitDuringInactiveRound = control == CoopProtocol.PLAYBACK_EXIT && session.IsCoopSessionActive;

            // Peersu! bugfix (intro skip sync): negative song-times are legitimate for PLAYBACK_SKIP —
            // the post-skip clock position can still be pre-zero during a long lead-in/countdown (live-verified:
            // -2931 ms on "everything i wanted"), and refusing them made every intro skip fail to send.
            if (disposed || (!IsActive && !exitDuringInactiveRound) || control > CoopProtocol.PLAYBACK_SKIP
                          || double.IsNaN(timestampMs) || double.IsInfinity(timestampMs))
                return false;

            return session.SendMessage(CoopProtocol.PlaybackControlPayload(control, timestampMs));
        }

        /// <summary>
        /// Peersu! (Run 7 Part 3 bugfix): guarantees an active round before a restart is broadcast.
        /// A retry from the fail overlay or the results screen can arrive after the round has already
        /// been deactivated (both peers reported completion), which used to make
        /// <see cref="BroadcastPlaybackControl"/> refuse the restart and strand the peer on its own
        /// results screen. While the session is still connected, the round is reactivated with fresh
        /// ready/completion state so both sides restart together. Returns whether the round is active
        /// afterwards.
        /// </summary>
        public bool EnsureRoundActiveForRestart()
        {
            if (disposed)
                return false;

            if (!IsActive && session.IsCoopSessionActive)
            {
                Logger.Log("Peersu!: round was already deactivated; reactivating it for the restart.");
                resetRoundState();
            }

            return IsActive;
        }

        /// <summary>
        /// Peersu! (Run 4 Part 1): broadcast that the local player cancelled/exited the pre-gameplay
        /// loader. The peer exits its own loader, resets its round state and shows a cancellation notice
        /// immediately. Deliberately not gated on <see cref="IsActive"/>: the local round may already
        /// have been deactivated (e.g. by a duplicate-start abort) while the peer is still holding.
        /// </summary>
        public bool BroadcastLoadCancel()
        {
            if (disposed)
                return false;

            return session.SendMessage(CoopProtocol.PlaybackControlPayload(CoopProtocol.PLAYBACK_CANCEL_LOAD, 0));
        }

        /// <summary>Sends a throttled score/HUD snapshot. Values are validated before transmission.</summary>
        public void SendScoreSnapshot(long totalScore, double health)
        {
            if (disposed || !IsActive || double.IsNaN(health) || double.IsInfinity(health) || health < 0)
                return;

            session.SendMessage(CoopProtocol.ScoreUpdatePayload(totalScore, health));
        }

        /// <summary>
        /// Broadcasts a break-skip so both peers seek to the same target beatmap time in lockstep. Sent
        /// reliably — a dropped skip would desync the whole round (the peer would never seek), so the
        /// one-way latency saving of no-nagle is not worth it for this rare, high-impact control.
        /// Returns false when disposed, the session is not connected, or the target is invalid.
        /// </summary>
        public bool BroadcastBreakSkip(double targetSongTimeMs)
        {
            if (disposed || !session.IsCoopSessionActive || double.IsNaN(targetSongTimeMs) || double.IsInfinity(targetSongTimeMs) || targetSongTimeMs < 0)
                return false;

            return session.SendMessage(CoopProtocol.BreakSkipPayload(targetSongTimeMs), SendType.Reliable);
        }

        /// <summary>
        /// Sends the authoritative judgment for a hit object to the peer (the diff-only
        /// correction source for AimBias / TapBias). No-op unless the local player holds hit
        /// authority and a round is active. Sent no-nagle.
        /// </summary>
        public void SendJudgmentSync(int hitObjectIndex, HitResult judgment)
        {
            if (disposed || !IsActive || (!IsSimulationAuthority && !IsCoBiasEvaluator) || judgment == HitResult.None)
                return;

            session.SendMessage(CoopProtocol.JudgmentSyncPayload(hitObjectIndex, judgment), SendType.Reliable | SendType.NoNagle);
        }

        /// <summary>
        /// Co-Bias only: sends the timestamp-evaluated judgment to the Tapper and raises
        /// <see cref="CoBiasJudgmentEvaluated"/> locally so both clients apply the exact same diff-only
        /// correction without replaying hitsounds.
        /// </summary>
        public void SendCoBiasJudgment(int hitObjectIndex, HitResult judgment)
        {
            if (disposed || !IsActive || !IsCoBiasEvaluator || judgment == HitResult.None)
                return;

            session.SendMessage(CoopProtocol.JudgmentSyncPayload(hitObjectIndex, judgment), SendType.Reliable | SendType.NoNagle);
            CoBiasJudgmentEvaluated?.Invoke(hitObjectIndex, judgment);
        }

        /// <summary>
        /// Co-Bias only: sends a map-clock-timestamped tap press/release so the Aimer can evaluate
        /// the click timestamp (and every 1 ms while held) against its cursor history.
        /// </summary>
        public void SendTimestampedTap(double songTimeMs, int actionCode, bool pressed)
        {
            if (disposed || !IsActive || SyncBias != CoopSyncBias.CoBias || session.LocalRole.Value != CoopRole.Tap)
                return;

            session.SendMessage(CoopProtocol.TimestampedTapPayload(songTimeMs, actionCode, pressed), SendType.Reliable | SendType.NoNagle);
        }

        /// <summary>
        /// Broadcasts an authoritative HUD snapshot to the peer (~30Hz + on judgment / fail
        /// changes). No-op unless the local player holds HUD authority. Sent no-delay.
        /// </summary>
        public void SendHudSnapshot(CoopHudSnapshot snapshot)
        {
            if (disposed || !IsActive || !IsHudAuthority)
                return;

            session.SendMessage(CoopProtocol.HudSyncPayload(snapshot), SendType.NoDelay);
        }

        /// <summary>
        /// Routes an incoming relay message into the gameplay-sync protocol. Public so tests (and the
        /// session) can feed raw packets directly. Raises the corresponding events on the caller's
        /// thread — callers are responsible for update-thread dispatch.
        /// </summary>
        public void ProcessIncomingMessage(byte[] data)
        {
            if (disposed)
                return;

            if (CoopProtocol.TryParseGameplayStart(data, out int beatmapOnlineId, out string beatmapHash))
            {
                resetRoundState();
                GameplayStartReceived?.Invoke(beatmapOnlineId, beatmapHash);
                return;
            }

            if (CoopProtocol.TryParseGameplayReady(data))
            {
                if (!PeerPlayerReady)
                {
                    PeerReadyArrivedFirst = !LocalPlayerReady;
                    PeerPlayerReady = true;
                    Logger.Log("Peersu!: peer ready confirmation received.");
                    StateChanged?.Invoke();
                }

                PeerReadyReceived?.Invoke();
                return;
            }

            if (CoopProtocol.TryParseGameplayClockReady(data))
            {
                if (!PeerClockReady)
                {
                    PeerClockReadyArrivedFirst = !LocalClockReady;
                    PeerClockReady = true;
                    Logger.Log("Peersu!: peer clock-ready confirmation received.", level: LogLevel.Verbose);
                    StateChanged?.Invoke();
                }

                PeerClockReadyReceived?.Invoke();
                return;
            }

            // Ready recovery: the peer is still waiting for our ready confirmation. If we already
            // sent it (the original packet may have been lost), resend it now.
            if (CoopProtocol.TryParseReadyRequest(data))
            {
                if (LocalPlayerReady && IsActive)
                {
                    session.SendMessage(CoopProtocol.GameplayReadyPayload());
                    Logger.Log("Peersu!: peer requested ready; resent our ready confirmation.");
                }

                return;
            }

            if (CoopProtocol.TryParseGameplayComplete(data, out byte outcome))
            {
                if (!PeerPlayerCompleted)
                {
                    PeerPlayerCompleted = true;

                    if (LocalPlayerCompleted)
                        deactivate();
                    else
                        StateChanged?.Invoke();
                }

                GameplayCompleteReceived?.Invoke(outcome);
                return;
            }

            if (CoopProtocol.TryParsePlaybackControl(data, out byte control, out double timestampMs))
            {
                if (control == CoopProtocol.PLAYBACK_CANCEL_LOAD)
                {
                    // Deactivate first so any screen reacting to the event (e.g. PlayerLoader exiting)
                    // observes an inactive round and does not echo the cancel back to the peer.
                    deactivate();
                    LoadCancelReceived?.Invoke();
                    return;
                }

                // Peersu! (intro-skip handshake): queue every SKIP so it survives until this client's round is
                // accepted and its clock starts. A live Player subscriber still applies it immediately via the
                // event below; when no clock exists yet (peer still loading/holding) the queued copy is consumed
                // by Player.startHeldGameplayClock instead of being lost one-sided (the desync this fixes).
                if (control == CoopProtocol.PLAYBACK_SKIP)
                {
                    pendingPlaybackSkipTimestampMs = timestampMs;
                    Logger.Log($"Peersu!: peer intro skip at {timestampMs:F0} ms queued — applies when this client's round is accepted.");
                }

                PlaybackControlReceived?.Invoke(control, timestampMs);
                return;
            }

            if (CoopProtocol.TryParseBreakSkip(data, out double breakSkipTargetMs))
            {
                BreakSkipReceived?.Invoke(breakSkipTargetMs);
                return;
            }

            if (CoopProtocol.TryParseTimestampedTap(data, out double tapSongTimeMs, out int tapActionCode, out bool tapPressed))
            {
                TimestampedTapReceived?.Invoke(tapSongTimeMs, tapActionCode, tapPressed);
                return;
            }

            if (CoopProtocol.TryParseJudgmentSync(data, out int judgmentObjectIndex, out HitResult judgment))
            {
                JudgmentSyncReceived?.Invoke(judgmentObjectIndex, judgment);
                return;
            }

            if (CoopProtocol.TryParseHudSync(data, out CoopHudSnapshot hudSnapshot))
            {
                HudSyncReceived?.Invoke(hudSnapshot);
                return;
            }

            if (CoopProtocol.TryParseScoreUpdate(data, out long totalScore, out double health))
            {
                PeerTotalScore = totalScore;
                PeerHealth = health;
                ScoreSnapshotReceived?.Invoke(totalScore, health);
            }
        }

        private void onPeerDisconnected()
        {
            if (disposed || !IsActive)
                return;

            deactivate();
        }

        private void resetRoundState()
        {
            completionWatchdogGeneration++;
            IsActive = true;
            LocalPlayerReady = false;
            PeerPlayerReady = false;
            PeerReadyArrivedFirst = false;
            LocalClockReady = false;
            PeerClockReady = false;
            PeerClockReadyArrivedFirst = false;
            LocalPlayerCompleted = false;
            PeerPlayerCompleted = false;
            PeerTotalScore = 0;
            PeerHealth = 0;
            // Peersu! (intro-skip handshake): a fresh round never inherits a queued skip from an earlier one.
            pendingPlaybackSkipTimestampMs = null;
            StateChanged?.Invoke();
        }

        /// <summary>
        /// Peersu!: aborts the round when gameplay never started on this side (the client received a
        /// start but can't enter gameplay — unowned map with no downloadable source, resolution failure,
        /// or the user left song select while the background download was still pending). Notifies the
        /// peer via the load-cancel broadcast so the peer's loader releases immediately instead of
        /// waiting out the ready-timeout fallback and then holding an orphaned active round.
        /// Idempotent; safe to call from any state.
        /// </summary>
        public void AbortRound()
        {
            if (disposed || !IsActive)
                return;

            Logger.Log("Peersu!: round aborted before gameplay start — notifying peer and resetting round state.");
            BroadcastLoadCancel();
            deactivate();
        }

        /// <summary>
        /// Schedules the completion grace watchdog for the current round: if the local player has reported
        /// completion but the peer's completion never arrives within <see cref="CompletionWatchdogGraceMs"/>,
        /// the round is released locally so it can never stay stuck active (which would reject
        /// playback controls). The peer runs the same watchdog, so whichever
        /// side goes silent self-heals; the release never notifies the peer (it may still be mid-map).
        /// </summary>
        private void scheduleCompletionGraceWatchdog()
        {
            int generation = ++completionWatchdogGeneration;

            session.ScheduleDelayed(() =>
            {
                if (disposed || generation != completionWatchdogGeneration)
                    return;

                if (!IsActive || !LocalPlayerCompleted || PeerPlayerCompleted)
                    return;

                Logger.Log("Peersu!: peer completion never arrived after the local round finished — releasing the round locally (watchdog).");
                deactivate();
            }, CompletionWatchdogGraceMs);
        }

        private void deactivate()
        {
            completionWatchdogGeneration++;
            IsActive = false;
            LocalPlayerReady = false;
            PeerPlayerReady = false;
            PeerReadyArrivedFirst = false;
            LocalClockReady = false;
            PeerClockReady = false;
            PeerClockReadyArrivedFirst = false;
            LocalPlayerCompleted = false;
            PeerPlayerCompleted = false;
            PeerTotalScore = 0;
            PeerHealth = 0;
            // Peersu! (intro-skip handshake): the round is over — a queued skip must never apply to whatever comes next.
            pendingPlaybackSkipTimestampMs = null;
            StateChanged?.Invoke();
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;

            session.MessageReceived -= ProcessIncomingMessage;
            session.PeerDisconnected -= onPeerDisconnected;
        }
    }
}
