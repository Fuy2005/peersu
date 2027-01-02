// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Logging;
using osu.Framework.Threading;
using Steamworks;
using Steamworks.Data;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Overall state of the Peersu! peer-to-peer session.
    /// </summary>
    public enum SteamSessionState
    {
        /// <summary>Steam is unavailable (Steam not running, offline mode). No P2P functionality.</summary>
        Unavailable,

        /// <summary>Steam is ready but this player is neither hosting nor joined.</summary>
        Idle,

        /// <summary>Creating or joining a lobby / establishing a relay connection.</summary>
        Connecting,

        /// <summary>This player is hosting: a lobby exists and a relay socket is listening, waiting for the peer.</summary>
        Hosting,

        /// <summary>A relay connection to the peer is established; gameplay/session traffic can flow.</summary>
        Connected,
    }

    /// <summary>
    /// Manages the 2-player Peersu! Steamworks peer-to-peer session:
    /// <list type="bullet">
    /// <item><description>lobby creation/joining via <see cref="SteamMatchmaking"/> (the lobby ID doubles as the shareable room code),</description></item>
    /// <item><description>Steam Datagram Relay networking via <see cref="SteamNetworkingSockets"/> (<see cref="SteamNetworkingSockets.CreateRelaySocket{T}"/> for the host, <see cref="SteamNetworkingSockets.ConnectRelay{T}"/> for the client),</description></item>
    /// <item><description>marshalling of every Steam callback/packet onto the osu!framework update thread.</description></item>
    /// </list>
    /// All public members are safe to call from any thread; state changes are always delivered on the update thread.
    /// </summary>
    public class SteamP2PSession : IDisposable
    {
        /// <summary>
        /// Identifier used for the Steam Datagram Relay socket. Both peers must agree on this value;
        /// it is an arbitrary logical port, not a real network port (no port-forwarding required).
        /// </summary>
        public const int RELAY_PORT = 48000;

        /// <summary>
        /// When true (environment variable <c>PEERSU_LOOPBACK=1</c>, auto-set alongside
        /// <c>--peersu-autotest</c>), the session transports messages over a single-machine loopback TCP
        /// channel (<see cref="PeersuLoopbackChannel"/>) instead of Steam Datagram Relay. This exists because
        /// Steam refuses relay connections whose target identity is the caller's own Steam ID, and the
        /// two-window autotest runs both peers under one account. The public API, bindables and events are
        /// identical to the relay path, so no consumer changes.
        /// </summary>
        public static bool LoopbackEnabled =>
            string.Equals(Environment.GetEnvironmentVariable("PEERSU_LOOPBACK"), "1", StringComparison.Ordinal);

        /// <summary>
        /// The loopback TCP port the session's channel is bound to (host side) — published to the room code
        /// file so the client can connect. <c>0</c> when loopback is disabled or no channel is active.
        /// </summary>
        public int LoopbackPort => loopback?.Port ?? 0;

        /// <summary>Lobby data key under which the host advertises its Steam ID to joining clients.</summary>
        internal const string HOST_STEAM_ID_KEY = "peersu_host_steam_id";

        /// <summary>Lobby data key under which the host advertises the relay port.</summary>
        internal const string RELAY_PORT_KEY = "peersu_relay_port";

        /// <summary>
        /// The single active session instance. Steam instantiates the relay manager types itself (parameterless
        /// constructors required), so they locate the session through this hook. Public because mods that
        /// generate input locally (Autopilot / Relax) gate themselves on the local role via
        /// <see cref="CoopRoleGating"/>, and mods live outside the dependency container.
        /// </summary>
        public static SteamP2PSession Current { get; private set; }

        /// <summary>Current session state. Always updated on the update thread.</summary>
        public readonly Bindable<SteamSessionState> State = new Bindable<SteamSessionState>(SteamSessionState.Unavailable);

        /// <summary>The room code (lobby ID) currently hosted or joined. Empty when idle.</summary>
        public readonly Bindable<string> RoomCode = new Bindable<string>(string.Empty);

        /// <summary>Number of connected remote peers (0 or 1).</summary>
        public readonly Bindable<int> PeerCount = new Bindable<int>(0);

        /// <summary>
        /// This player's current co-op role (Aim drives the cursor, Tap drives clicks). Assigned
        /// deterministically on peer connect (host = Aim, client = Tap); defaults to Aim while idle.
        /// </summary>
        public readonly Bindable<CoopRole> LocalRole = new Bindable<CoopRole>(CoopRole.Aim);

        /// <summary>The peer's current co-op role. Always the inverse of <see cref="LocalRole"/> while connected.</summary>
        public readonly Bindable<CoopRole> PeerRole = new Bindable<CoopRole>(CoopRole.Tap);

        /// <summary>
        /// Whether the Aim/Tap roles have been explicitly chosen or exchanged at least once in this
        /// session (host pill switch, received RoleChange packet). Part 4 (Run 2):
        /// once true, peer connects must not reset the roles back to the deterministic defaults — the
        /// host keeps its chosen role and re-broadcasts it on connect and round start, and the client
        /// keeps mirroring until a fresh broadcast corrects it.
        /// </summary>
        private bool rolesExplicitlySet;

        /// <summary>
        /// The active sync bias mode (GOALS.md Part 5 / Part 1). Per-session only — never persisted —
        /// defaulting to <see cref="CoopSyncBias.Balanced"/> (raw 0 ms offset) so every room starts
        /// fresh. Synced live to the peer and editable by either player via <see cref="SetSyncBias"/>
        /// (pushed reliably through the built-in <see cref="CoopProtocol.MSG_SYNC_BIAS"/> message);
        /// both sides always hold the same value.
        /// </summary>
        public readonly Bindable<CoopSyncBias> SyncBias = new Bindable<CoopSyncBias>(CoopSyncBias.AimBias);

        /// <summary>
        /// This player's per-session song-select mode (GOALS.md Part 1). <see cref="CoopSongSelectMode.Free"/>
        /// (default) = local solo browsing; <see cref="CoopSongSelectMode.Mirrored"/> = the peer drives this
        /// player's carousel / mods / start. Never persisted — a fresh room always starts Free on both sides.
        /// </summary>
        public readonly Bindable<CoopSongSelectMode> LocalSongSelectMode = new Bindable<CoopSongSelectMode>(CoopSongSelectMode.Free);

        /// <summary>
        /// The peer's song-select mode, as reported by the last <see cref="CoopProtocol.MSG_SONG_SELECT_MODE"/>.
        /// Mutual exclusion is enforced in the UI, so at most one side is <see cref="CoopSongSelectMode.Mirrored"/>.
        /// </summary>
        public readonly Bindable<CoopSongSelectMode> PeerSongSelectMode = new Bindable<CoopSongSelectMode>(CoopSongSelectMode.Free);

        /// <summary>
        /// True while this side has an outgoing Free-mode map request (GOALS.md Part 2) awaiting the
        /// peer's answer. Outgoing direction only: incoming prompts live on
        /// <see cref="IncomingMapRequestPending"/> so the two can never deadlock each other.
        /// </summary>
        public bool MapRequestActive => mapRequestActive;

        /// <summary>
        /// Bugfix (free-mode load deadlock): true while a request received FROM the peer is awaiting this
        /// side's answer. Kept separate from the outgoing <see cref="MapRequestActive"/> lock so an
        /// unanswered incoming prompt can never block this side's own outgoing map requests — the old
        /// shared flag meant a prompt the player never answered left every later local start attempt
        /// rejected for the rest of the session. Cleared by answering, by the peer's cancel/timeout
        /// message, or when the connection drops (a dropped peer never leaves a stale prompt behind).
        /// </summary>
        public bool IncomingMapRequestPending => incomingMapRequestPending;

        private bool incomingMapRequestPending;
        private int incomingMapRequestGeneration;

        private bool mapRequestActive;

        /// <summary>
        /// GOALS.md Part 2: true while this side holds an accepted (or unanswered) outgoing Free-mode map
        /// request. Only grants round-start authority inside the both-Free branch of
        /// <see cref="CanBroadcastGameplayStart"/>, so a client requester can pull the peer along once its
        /// request is accepted. Cleared on cancel, deny, and every mode/session reset.
        /// </summary>
        private bool mapRequestStartAuthority;

        /// <summary>Raised on the update thread when the peer requests a map (GOALS.md Part 2); the receiver shows the overlay.</summary>
        public event Action<CoopMapRequestInfo> MapRequestReceived;

        /// <summary>Raised on the update thread when the sender cancels their pending request; the receiver dismisses the overlay.</summary>
        public event Action MapRequestCancelled;

        /// <summary>Raised on the update thread when this side cancels its own outgoing map request.</summary>
        public event Action OutgoingMapRequestCancelled;

        /// <summary>Raised on the update thread when the peer accepted this side's request; the sender panel closes.</summary>
        public event Action MapRequestAccepted;

        /// <summary>Website-current MD5 supplied by the recipient when accepting, if version checking completed.</summary>
        public string AcceptedMapRequestMD5Hash { get; private set; } = string.Empty;

        /// <summary>Raised on the update thread when the peer denied this side's request; the sender panel closes.</summary>
        public event Action MapRequestDenied;

        /// <summary>Raised on the update thread when this side sends a map request (GOALS.md Part 2); the sender panel appears.</summary>
        public event Action MapRequestSent;

        /// <summary>
        /// Raised on the update thread when a map request goes unanswered for <see cref="MapRequestTimeoutMs"/>:
        /// on the SENDER side this is its own outgoing expiry watchdog; on the RECEIVER side it arrives with the
        /// peer's timeout message. Both sides switch their panel to the compact "Request timed out" display and
        /// hold it for <see cref="MapRequestTimeoutGraceMs"/> — during that grace window the request still counts
        /// as active (locks stay held, no new request can be sent) — after which both panels close and the locks
        /// release. A request may only ever end via sender-cancel, receiver-deny, or this timeout.
        /// </summary>
        public event Action MapRequestTimedOut;

        /// <summary>
        /// Raised on the update thread when an in-flight map request is ended by a session-level drop
        /// (see <see cref="PeerConnectionLost"/>): the recipient-side overlay hides and the incoming
        /// pending flag clears. Never raised for normal play — a request may only end via sender-cancel,
        /// receiver-deny or the timeout rule; this event exists so a dropped peer can never leave a
        /// stale prompt blocking either side's locks.
        /// </summary>
        public event Action MapRequestDismissed;

        /// <summary>
        /// Raised on the update thread when the connection to the peer drops, ending any in-flight map
        /// request early (whitelist safety net). The bool is true when THIS side initiated the teardown
        /// (its panel shows "Disconnected"); false when the PEER dropped first ("Peer disconnected").
        /// </summary>
        public event Action<bool> PeerConnectionLost;

        /// <summary>
        /// An outgoing map request times out (fires <see cref="MapRequestTimedOut"/>, then releases the
        /// single-active-request lock after the grace window) when the peer has not answered within this
        /// window. Settable so the headless loopback tests can verify the timeout without waiting the full
        /// window.
        /// </summary>
        public int MapRequestTimeoutMs { get; set; } = 15000;

        /// <summary>
        /// Grace window after a map request times out: both sides keep the request active (locks held, panels
        /// showing the compact timed-out display) for this long before closing it. Settable for tests.
        /// </summary>
        public int MapRequestTimeoutGraceMs { get; set; } = 1500;

        /// <summary>true while a timed-out outgoing request is inside its grace window (still counts as active).</summary>
        private bool mapRequestTimedOut;
        private bool resumeSongSelectMirroringAfterGameplay;

        /// <summary>true while an incoming request that timed out on the peer side is inside its grace window.</summary>
        private bool incomingMapRequestTimedOut;

        /// <summary>
        /// Bumped every time an outgoing map request is sent; pending expiry watchdogs carry the
        /// generation they were scheduled under and no-op once it changes (a newer request supersedes
        /// them). See <see cref="expireMapRequestIfUnanswered"/>.
        /// </summary>
        private int mapRequestGeneration;

        /// <summary>Raised on the update thread when this side answers a received map request (GOALS.md Part 2); carries the accept flag so the recipient side can apply the requester's mods on accept.</summary>
        public event Action<bool> MapRequestResponded;

        /// <summary>
        /// Raised on the update thread when the peer syncs its Difficulty Adjust parameters (GOALS.md
        /// Part 4): CS / OD / HP / ExtendedLimits. The mirroring side applies them to its local DA mod
        /// (reverting local edits); ApproachRate is never carried and stays client-local.
        /// </summary>
        public event Action<CoopModSyncState> ModSyncReceived;

        /// <summary>
        /// Smoothed round-trip time to the peer in milliseconds (EMA of ping/pong probes), 0 until
        /// the first probe completes. Drives the RTT / 2 gameplay-clock stagger for the authoritative
        /// player in AimBias / TapBias.
        /// </summary>
        public double SmoothedRttMs { get; private set; }

        /// <summary>
        /// A low-water RTT estimate for bias-mode clock start. A short game-thread hitch can delay PONG
        /// processing and inflate one sample; the minimum of a small recent window tracks path latency
        /// without letting that transient queueing delay turn into a large gameplay start offset.
        /// </summary>
        public double ClockStartRttMs
        {
            get
            {
                // Wait for enough samples to distinguish a one-off startup hitch from the actual path.
                if (recentRttSamples.Count < 3)
                    return 0;

                double minimum = double.MaxValue;
                int firstSample = Math.Max(0, recentRttSamples.Count - 5);

                for (int i = firstSample; i < recentRttSamples.Count; i++)
                    minimum = Math.Min(minimum, recentRttSamples[i]);

                return minimum;
            }
        }

        /// <summary>
        /// Most recent valid ping/pong probe round-trip time in milliseconds (unsmoothed). 0 until
        /// the first probe completes or after <see cref="resetRttState"/>. Read by the co-op ping HUD.
        /// </summary>
        public double LatestPingSampleMs { get; private set; }

        /// <summary>
        /// Rolling history of recent RTT probe samples (in milliseconds) for jitter calculation and sparkline display.
        /// Maintains the last 30 samples. Read by the co-op ping HUD on the update thread.
        /// </summary>
        public IReadOnlyList<double> RecentRttSamples => recentRttSamples;

        /// <summary>Mean absolute change between consecutive one-way latency samples, in milliseconds.</summary>
        public double SmoothedJitterMs
        {
            get
            {
                if (recentRttSamples.Count < 2)
                    return 0;

                double sum = 0;

                for (int i = 1; i < recentRttSamples.Count; i++)
                    sum += Math.Abs(recentRttSamples[i] - recentRttSamples[i - 1]) / 2;

                return sum / (recentRttSamples.Count - 1);
            }
        }

        private readonly List<double> recentRttSamples = new List<double>(30);
        private const int maxRttSamples = 30;

        private long lastPingSentTimeMs;

        /// <summary>Interval between RTT probes while a peer is connected.</summary>
        private const long PING_INTERVAL_MS = 1000;

        private bool isHost;

        /// <summary>
        /// Whether this player created the room. Pure plumbing — no gameplay advantage or disadvantage:
        /// song-select authority is mode-based (<see cref="IsSongSelectDriver"/>/<see cref="IsSongSelectMirrored"/>),
        /// and the only default it sets is roles (creator → Aim, peer → Tap; swappable via the toolbar).
        /// True until the session is left/disposed.
        /// </summary>
        public bool IsHost => isHost;

        /// <summary>Sets <see cref="isHost"/> — see <see cref="IsHost"/> for what it does and does not mean.</summary>
        private void setIsHost(bool value) => isHost = value;

        /// <summary>Raised on the update thread when a complete message arrives from the peer.</summary>
        public event Action<byte[]> MessageReceived;

        /// <summary>Raised on the update thread when the relay connection to the peer is established.</summary>
        public event Action PeerConnected;

        /// <summary>Raised on the update thread when the relay connection to the peer is lost.</summary>
        public event Action PeerDisconnected;

        private readonly Scheduler updateScheduler;

        private Lobby currentLobby;
        private bool hasLobby;
        private bool expectingJoin;
        private string pendingJoinRoomCode = string.Empty;
        private Connection activeConnection;
        private bool hasActiveConnection;

        #region transport-level fragmentation (GOALS.md Run 7 Part 1)

        /// <summary>
        /// Maximum number of partially-received fragment transfers kept at once (oldest evicted). Sized
        /// so concurrent asset streams (thumbnails + preview audio per beatmap) never collide with the
        /// reassembly map — a full map previously evicted healthy transfers and broke asset delivery.
        /// </summary>
        private const int MAX_FRAGMENT_REASSEMBLIES = 64;

        /// <summary>Incomplete fragment transfers older than this are pruned (lost final frames, etc.).</summary>
        private const long FRAGMENT_REASSEMBLY_TIMEOUT_MS = 30000;

        /// <summary>Monotonic source of <see cref="CoopProtocol.MSG_TRANSPORT_FRAGMENT"/> transfer ids.</summary>
        private long nextFragmentTransferId;

        /// <summary>
        /// Two-lane paced retry queue for fragment frames: lane 0 (urgent control frames) drains before
        /// lane 1 (bulk thumbnail / preview-audio frames), and a newly starting bulk transfer replaces
        /// queued frames of its type once the queued bulk backlog exceeds 300 KB. Facepunch.Steamworks
        /// 2.3.3 exposes no native connection-lane API, so the priority/gating is enforced here
        /// (see <see cref="PeersuSendLaneQueue"/>).
        /// </summary>
        private readonly PeersuSendLaneQueue sendLanes = new PeersuSendLaneQueue();

        /// <summary>Inbound fragment frames awaiting completion, keyed by transfer id.</summary>
        private readonly Dictionary<long, FragmentReassembly> fragmentReassemblies = new Dictionary<long, FragmentReassembly>();

        /// <summary>Reassembly state for one in-flight fragment transfer.</summary>
        private class FragmentReassembly
        {
            public readonly ushort TotalChunks;
            public readonly byte[][] Chunks;
            public readonly long CreatedMs;

            /// <summary>
            /// Original message type carried by this transfer (from the fragment header), so stale
            /// transfers can be purged per message type when a beatmap change supersedes them.
            /// </summary>
            public readonly byte OriginalType;
            public int Received;

            public FragmentReassembly(ushort totalChunks, byte originalType)
            {
                TotalChunks = totalChunks;
                Chunks = new byte[totalChunks][];
                CreatedMs = Environment.TickCount64;
                OriginalType = originalType;
            }
        }

        #endregion

        /// <summary>
        /// The host's relay socket manager. Steam only delivers incoming packets when the application
        /// calls <c>Receive()</c> on it, so <see cref="PumpMessages"/> drains this every frame.
        /// Null while not hosting.
        /// </summary>
        private PeersuHostRelaySocketManager hostRelaySocketManager;

        /// <summary>
        /// The client's relay connection manager (also drained by <see cref="PumpMessages"/>).
        /// Null while not connected as a client.
        /// </summary>
        private PeersuClientRelayConnectionManager clientRelayConnectionManager;

        /// <summary>Set once the relay receive pump has thrown, so the failure is logged only once.</summary>
        private bool relayPumpFailureLogged;

        /// <summary>Set once the first relay message of the current connection has been received and logged.</summary>
        private bool relayFirstMessageLogged;

        private PeersuLoopbackChannel loopback;
        private bool loopbackConnected;

        private PeersuLanChannel lanChannel;
        private bool lanConnected;

        /// <summary>Whether direct LAN mode is enabled (no Steam required for Host/Join).</summary>
        public bool LanMode { get; private set; }

        /// <summary>Enables or disables direct LAN mode while idle or unavailable.</summary>
        public void SetLanMode(bool enabled)
        {
            if (disposed || LoopbackEnabled || LanMode == enabled)
                return;

            if (State.Value is not (SteamSessionState.Idle or SteamSessionState.Unavailable))
                return;

            LanMode = enabled;
            State.Value = enabled || SteamClient.IsValid ? SteamSessionState.Idle : SteamSessionState.Unavailable;
        }
        private bool disposed;

        /// <summary>
        /// Guards the Steam event subscriptions in <see cref="Initialise"/> so a mid-session retry
        /// (GOALS.md Part 3 Steam watcher) can never double-register the callbacks.
        /// </summary>
        private bool steamEventsSubscribed;

        /// <summary>
        /// Peersu! (GOALS.md Part 3): true when a Steam client process (<c>steam.exe</c> or
        /// <c>steamwebhelper.exe</c>) is visible on this machine. Used by the OsuGameBase startup
        /// watchdog to decide when to retry <c>SteamClient.Init</c> after the game launched before
        /// Steam. Never throws — the probe runs on the update thread while the game waits for Steam.
        /// </summary>
        public static bool IsSteamClientProcessRunning()
        {
            try
            {
                return Process.GetProcessesByName("steam").Length > 0
                    || Process.GetProcessesByName("steamwebhelper").Length > 0;
            }
            catch (Exception)
            {
                // process enumeration can fail on locked-down machines — treat as "not up yet".
                return false;
            }
        }

        public SteamP2PSession(Scheduler updateScheduler)
        {
            this.updateScheduler = updateScheduler;
            Current = this;
        }

        /// <summary>
        /// Subscribe to Steam matchmaking/connection events. Only effective when the Steam client is valid;
        /// otherwise the state is set to <see cref="SteamSessionState.Unavailable"/> and nothing is subscribed.
        /// Safe to call repeatedly (the GOALS.md Part 3 Steam watcher re-runs it once Steam comes up
        /// mid-session) — event handlers are registered at most once.
        /// </summary>
        public bool Initialise()
        {
            if (LoopbackEnabled || LanMode)
            {
                State.Value = SteamSessionState.Idle;
                if (LoopbackEnabled || !SteamClient.IsValid)
                    return true;
            }

            if (!SteamClient.IsValid)
            {
                State.Value = SteamSessionState.Unavailable;
                return false;
            }

            State.Value = SteamSessionState.Idle;

            if (steamEventsSubscribed)
                return true;

            steamEventsSubscribed = true;

            SteamMatchmaking.OnLobbyCreated += onLobbyCreated;
            SteamMatchmaking.OnLobbyEntered += onLobbyEntered;
            SteamMatchmaking.OnLobbyMemberJoined += onLobbyMemberJoined;
            SteamMatchmaking.OnLobbyMemberLeave += onLobbyMemberLeave;
            SteamNetworkingSockets.OnConnectionStatusChanged += onConnectionStatusChanged;
            return true;
        }

        /// <summary>
        /// Host a new session: create a lobby (whose ID becomes the shareable room code), advertise the host
        /// Steam ID through lobby data, and open a Steam Datagram Relay socket for the peer to connect to.
        /// </summary>
        public void Host()
        {
            if (disposed || State.Value != SteamSessionState.Idle)
                return;

            if (LoopbackEnabled)
            {
                HostLoopback();
                return;
            }

            if (LanMode)
            {
                HostLan();
                return;
            }

            State.Value = SteamSessionState.Connecting;

            // the lobby itself arrives via the OnLobbyCreated event (see onLobbyCreated);
            // the task is only observed here to surface hard failures.
            Task.Run(() => SteamMatchmaking.CreateLobbyAsync(2)).ContinueWith(t =>
            {
                if (t.Exception != null)
                {
                    Logger.Log($"Peersu!: lobby creation failed. {t.Exception.GetBaseException()}");
                    RunOnUpdateThread(() =>
                    {
                        if (!disposed && State.Value == SteamSessionState.Connecting)
                            State.Value = SteamSessionState.Idle;
                    });
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Loopback-mode hosting: opens the local listener (ephemeral port) and marks the session as hosting
        /// with a synthetic room code. The bound port is published to the room file for the client
        /// (see <see cref="LoopbackPort"/>). No Steam matchmaking is involved.
        /// </summary>
        private void HostLoopback()
        {
            try
            {
                loopback = PeersuLoopbackChannel.CreateHost(0);
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: loopback host channel failed to start. {ex.Message}");
                return;
            }

            loopback.OnConnected += onLoopbackConnected;
            loopback.OnDisconnected += onLoopbackDisconnected;
            loopback.OnMessage += HandleLoopbackMessage;

            setIsHost(true);
            State.Value = SteamSessionState.Hosting;

            // synthetic room code: identifies the session in the room file; the real transport is the bound port.
            RoomCode.Value = $"loopback-{loopback.Port}";

            Logger.Log($"Peersu!: loopback host listening on port {loopback.Port}.");
        }

        /// <summary>
        /// Join an existing session by room code (the host's lobby ID). Reads the host's Steam ID from lobby
        /// data and connects to its relay socket via <see cref="SteamNetworkingSockets.ConnectRelay{T}"/>.
        /// </summary>
        public void Join(string roomCode)
        {
            if (disposed || State.Value != SteamSessionState.Idle)
                return;

            if (LoopbackEnabled)
            {
                Logger.Log("Peersu!: lobby joining is unavailable in loopback autotest mode; use ConnectLoopback.");
                return;
            }

            if (LanMode)
            {
                JoinLan(roomCode);
                return;
            }

            string trimmedCode = roomCode?.Trim() ?? string.Empty;

            if (!ulong.TryParse(trimmedCode, out ulong lobbyId) || lobbyId == 0)
            {
                Logger.Log($"Peersu!: \"{roomCode}\" is not a valid room code.");
                return;
            }

            State.Value = SteamSessionState.Connecting;
            expectingJoin = true;
            pendingJoinRoomCode = trimmedCode;

            // the lobby itself arrives via the OnLobbyEntered event (see onLobbyEntered);
            // the task is only observed here to surface hard failures.
            Task.Run(() => SteamMatchmaking.JoinLobbyAsync((SteamId)lobbyId)).ContinueWith(t =>
            {
                if (t.Exception != null)
                {
                    Logger.Log($"Peersu!: joining lobby {lobbyId} failed. {t.Exception.GetBaseException()}");
                    RunOnUpdateThread(() =>
                    {
                        if (!disposed && State.Value == SteamSessionState.Connecting)
                        {
                            expectingJoin = false;
                            State.Value = SteamSessionState.Idle;
                        }
                    });
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Connects to a host's relay socket directly by its Steam ID, without joining a lobby.
        /// Needed when both peers run under the same Steam account (Steam treats joining one's own
        /// lobby as a no-op, so <see cref="SteamMatchmaking.OnLobbyEntered"/> never fires); the relay connection itself
        /// does not require lobby membership.
        /// </summary>
        public void ConnectToHost(ulong hostSteamId)
        {
            if (disposed || State.Value != SteamSessionState.Idle)
                return;

            if (LoopbackEnabled)
            {
                Logger.Log("Peersu!: relay connecting is unavailable in loopback autotest mode; use ConnectLoopback.");
                return;
            }

            if (hostSteamId == 0)
            {
                Logger.Log("Peersu!: cannot connect — invalid host Steam ID.");
                return;
            }

            State.Value = SteamSessionState.Connecting;

            Logger.Log($"Peersu!: connecting to relay at host {hostSteamId} (no lobby join).");

            try
            {
                // keep the manager so PumpMessages can drain incoming relay packets from it.
                clientRelayConnectionManager = SteamNetworkingSockets.ConnectRelay<PeersuClientRelayConnectionManager>((SteamId)hostSteamId, RELAY_PORT);
            }
            catch (Exception ex)
            {
                // Steam rejects relay connections to one's own identity (and other transport failures surface
                // here too). Recover to Idle instead of letting the exception crash the game thread.
                Logger.Log($"Peersu!: relay connect to {hostSteamId} failed. {ex.Message}");

                if (!disposed && State.Value == SteamSessionState.Connecting)
                    State.Value = SteamSessionState.Idle;
            }
        }

        /// <summary>
        /// Loopback autotest mode: connects to the host's local loopback channel on <paramref name="port"/>.
        /// No-op unless <see cref="LoopbackEnabled"/>. The channel retries the connection briefly in the
        /// background; <see cref="State"/> transitions to <see cref="SteamSessionState.Connected"/> once up.
        /// </summary>
        public void ConnectLoopback(int port)
        {
            if (disposed || !LoopbackEnabled || State.Value != SteamSessionState.Idle)
                return;

            if (port <= 0)
            {
                Logger.Log("Peersu!: loopback connect failed — invalid port.");
                return;
            }

            State.Value = SteamSessionState.Connecting;

            Logger.Log($"Peersu!: connecting to loopback channel on port {port}.");

            try
            {
                loopback = PeersuLoopbackChannel.CreateClient(port);
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: loopback client channel failed to start. {ex.Message}");

                if (!disposed && State.Value == SteamSessionState.Connecting)
                    State.Value = SteamSessionState.Idle;

                return;
            }

            loopback.OnConnected += onLoopbackConnected;
            loopback.OnDisconnected += onLoopbackDisconnected;
            loopback.OnMessage += HandleLoopbackMessage;

            // the client worker connects asynchronously and can fire OnConnected before the
            // subscriptions above attach (localhost connect is faster than this method returns) —
            // recover the missed event via IsConnected instead of hanging in Connecting forever.
            if (loopback.IsConnected)
                onLoopbackConnected();
        }

        /// <summary>Leave the current lobby and close any active relay connection, returning to idle.</summary>
        public void Leave()
        {
            if (disposed)
                return;

            RunOnUpdateThread(() =>
            {
                // GOALS.md Run 7 Part 1: dropping the session drops any paced fragment frames too.
                clearPendingFragmentSends();

                // Whitelist safety net: THIS side initiated the teardown — end any in-flight map request
                // early and show the local "Disconnected" notice before the transport goes away. The peer's
                // own side raises PeerConnectionLost(false) when it notices the drop.
                bool wasConnected = LoopbackEnabled ? loopbackConnected : LanMode ? lanConnected : hasActiveConnection;
                bool hadActiveMapRequest = mapRequestActive || incomingMapRequestPending;

                if (wasConnected)
                {
                    Logger.Log("Peersu!: local side leaving — ending any in-flight map request and raising the disconnect notice.", LoggingTarget.Network);
                    PeerConnectionLost?.Invoke(true);

                    if (hadActiveMapRequest)
                        MapRequestDismissed?.Invoke();
                }

                if (LoopbackEnabled)
                {
                    loopback?.Dispose();
                    loopback = null;
                    loopbackConnected = false;
                    setIsHost(false);
                    RoomCode.Value = string.Empty;
                    PeerCount.Value = 0;
                    State.Value = SteamSessionState.Idle;
                    SyncBias.Value = CoopSyncBias.AimBias;
                    resetSongSelectModes();
                    resetRttState();
                    return;
                }

                if (lanChannel != null || LanMode)
                {
                    disposeLanChannel();
                    lanConnected = false;
                    setIsHost(false);
                    RoomCode.Value = string.Empty;
                    PeerCount.Value = 0;
                    State.Value = LanMode || SteamClient.IsValid ? SteamSessionState.Idle : SteamSessionState.Unavailable;
                    SyncBias.Value = CoopSyncBias.AimBias;
                    resetSongSelectModes();
                    resetRttState();
                    return;
                }

                if (hasLobby)
                    LeaveCore();

                RoomCode.Value = string.Empty;
                PeerCount.Value = 0;
                State.Value = SteamClient.IsValid ? SteamSessionState.Idle : SteamSessionState.Unavailable;
            });
        }

        /// <summary>
        /// Send a message to the connected peer over the relay connection. Only valid when
        /// <see cref="SteamSessionState.Connected"/>; returns whether the send succeeded.
        /// <para>
        /// GOALS.md Run 7 Part 1: payloads larger than <see cref="CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES"/>
        /// (12 KB) are split into <see cref="CoopProtocol.MSG_TRANSPORT_FRAGMENT"/> frames so they never
        /// trip the relay's send-buffer budget. Reliable packets refused with
        /// <see cref="Result.LimitExceeded"/> are paced through a retry queue instead of being dropped.
        /// </para>
        /// </summary>
        public bool SendMessage(byte[] data, SendType sendType = SendType.Reliable)
        {
            if (disposed || data == null || data.Length == 0)
                return false;

            if (LoopbackEnabled)
            {
                if (loopback == null || !loopbackConnected)
                    return false;

                return loopback.Send(data);
            }

            if (lanChannel != null)
            {
                if (!lanConnected)
                    return false;

                return lanChannel.Send(data);
            }

            if (!hasActiveConnection)
                return false;

            // universal transport-level chunking: anything above 12 KB goes out as fragment frames.
            if (data.Length > CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES)
                return SendFragmented(data, sendType);

            Result result = activeConnection.SendMessage(data, sendType);

            getViewportCoalesceKey(data, out byte coalesceGroup, out long coalesceKey);

            if (result == Result.OK)
            {
                if (coalesceGroup != 0)
                    sendLanes.DiscardOlderCoalesced(coalesceGroup, coalesceKey);

                return true;
            }

            if (result == Result.LimitExceeded && (sendType & SendType.Reliable) != 0)
            {
                int replaced = sendLanes.Enqueue(data, sendType, data[0],
                                                 System.Threading.Interlocked.Increment(ref nextFragmentTransferId),
                                                 coalesceGroup, coalesceKey);

                if (replaced > 0)
                    Logger.Log($"Peersu!: queued reliable send replaced {replaced} stale packet(s) while the relay send buffer was full.");

                return true;
            }

            if (result != Result.OK)
            {
                byte messageType = data.Length > 0 ? data[0] : (byte)0;
                Logger.Log($"Peersu!: relay send failed with {result} ({data.Length} bytes, message type 0x{messageType:X2}).");
                return false;
            }

            return true;
        }

        private static void getViewportCoalesceKey(byte[] data, out byte coalesceGroup, out long coalesceKey)
        {
            coalesceGroup = 0;
            coalesceKey = 0;

            if (data.Length < 9 || (data[0] != CoopProtocol.MSG_SONG_SELECT_VIEWPORT && data[0] != CoopProtocol.MSG_VIEWPORT_CHUNK))
                return;

            coalesceGroup = CoopProtocol.MSG_SONG_SELECT_VIEWPORT;
            coalesceKey = BitConverter.ToInt64(data, 1);
        }

        /// <summary>
        /// Splits an oversized payload into fragment frames and sends them sequentially. A frame refused
        /// with <see cref="Result.LimitExceeded"/> (or any other non-OK result) is queued for paced retry
        /// on the update thread instead of failing the whole send — the receiver reassembles out-of-order
        /// and duplicate frames by transfer id.
        /// </summary>
        private bool SendFragmented(byte[] data, SendType sendType)
        {
            getViewportCoalesceKey(data, out byte coalesceGroup, out long coalesceKey);

            int chunkCount = CoopProtocol.TransportFragmentCount(data.Length);
            if (chunkCount < 1)
                return false;

            if ((long)chunkCount * CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES < data.Length)
            {
                // beyond the 1024-frame cap the payload cannot be carried losslessly — refuse it
                // instead of silently truncating.
                Logger.Log($"Peersu!: {data.Length}-byte payload exceeds the fragment limit ({(long)CoopProtocol.MAX_TRANSPORT_FRAGMENT_COUNT * CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES} bytes); not sending.");
                return false;
            }

            long transferId = System.Threading.Interlocked.Increment(ref nextFragmentTransferId);
            ushort totalChunks = checked((ushort)chunkCount);

            Logger.Log($"Peersu!: fragmented send (transfer {transferId}, {data.Length} bytes → {chunkCount} chunks, message type 0x{(data.Length > 0 ? data[0] : 0):X2}).");

            for (int chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
            {
                if (disposed)
                    return false;

                byte[] frame = CoopProtocol.TransportFragmentPayload(transferId, (ushort)chunkIndex, totalChunks, data);

                // Queue bulk content even when Steam would accept it immediately. Sending a whole
                // preview slice in one frame can fill the relay queue and delay map-request controls.
                if ((sendType & SendType.Reliable) != 0 && PeersuSendLaneQueue.IsBulkType(data[0]))
                {
                    int replaced = sendLanes.Enqueue(frame, sendType, data[0], transferId, coalesceGroup, coalesceKey);

                    if (replaced > 0)
                        Logger.Log($"Peersu!: queued bulk backlog exceeds {PeersuSendLaneQueue.HoldThresholdBytes} bytes — replaced {replaced} stale queued frame(s) of the same transfer type.");

                    continue;
                }

                Result result = activeConnection.SendMessage(frame, sendType);

                if (result == Result.OK)
                    continue;

                if (result == Result.LimitExceeded)
                {
                    // relay send buffer saturated: pace this frame through the two-lane retry queue and
                    // keep pushing the remaining chunks — the receiver tolerates out-of-order arrival.
                    int replaced = sendLanes.Enqueue(frame, sendType, data[0], transferId, coalesceGroup, coalesceKey);

                    if (replaced > 0)
                        Logger.Log($"Peersu!: queued bulk backlog exceeds {PeersuSendLaneQueue.HoldThresholdBytes} bytes — replaced {replaced} stale queued frame(s) of the same transfer type.");

                    continue;
                }

                byte messageType = data.Length > 0 ? data[0] : (byte)0;
                Logger.Log($"Peersu!: relay fragmented send failed with {result} (transfer {transferId}, chunk {chunkIndex}/{totalChunks}, message type 0x{messageType:X2}).");
                return false;
            }

            if (coalesceGroup != 0)
                sendLanes.DiscardOlderCoalesced(coalesceGroup, coalesceKey);

            return true;
        }

        /// <summary>
        /// Drains fragment frames whose retry deadline has arrived, lane 0 (urgent control frames)
        /// strictly before lane 1 (bulk thumbnail / preview-audio frames). Called from
        /// <see cref="PumpMessages"/> every frame; frames that keep hitting <see cref="Result.LimitExceeded"/>
        /// are re-queued with exponential backoff and dropped after <see cref="PeersuSendLaneQueue.MaxAttempts"/>
        /// attempts.
        /// </summary>
        private void pumpFragmentSendQueue()
        {
            if (disposed)
                return;

            if (!hasActiveConnection)
            {
                clearPendingFragmentSends();
                return;
            }

            List<PeersuSendLaneQueue.Entry> due = sendLanes.DrainDue(Environment.TickCount64);

            foreach (PeersuSendLaneQueue.Entry pending in due)
            {
                if (disposed)
                    break;

                Result result = activeConnection.SendMessage(pending.Packet, pending.SendType);

                if (result == Result.OK)
                    continue;

                if (result != Result.LimitExceeded)
                {
                    Logger.Log($"Peersu!: queued fragment send failed with {result}; dropping it.");
                    continue;
                }

                if (!sendLanes.Reschedule(pending))
                    Logger.Log($"Peersu!: queued fragment send exceeded {PeersuSendLaneQueue.MaxAttempts} attempts; dropping it.");
            }
        }

        /// <summary>
        /// Bytes of bulk-lane (thumbnail / preview-audio) frames currently queued for retry — the
        /// application-level PendingReliable proxy (Facepunch.Steamworks 2.3.3 exposes no native
        /// <c>QuickStatus()</c>). Drives the hold/replace gate and diagnostics.
        /// </summary>
        public long PendingReliableBytes => sendLanes.PendingReliableBytes;

        /// <summary>Drops every queued fragment frame (connection loss / session teardown).</summary>
        private void clearPendingFragmentSends()
        {
            int queued = sendLanes.QueuedFrameCount;

            if (queued > 0)
                Logger.Log($"Peersu!: dropping {queued} queued fragment frame(s) (connection closed).");

            sendLanes.Clear();
        }

        /// <summary>
        /// Drops every queued outbound fragment frame carrying the given original message type (e.g. a
        /// superseded preview-audio transfer, 0x16). Called when a beatmap change invalidates an
        /// in-flight asset stream, so stale frames stop occupying the paced send queue.
        /// </summary>
        public void DiscardPendingFragmentSends(byte originalType)
        {
            int discarded = sendLanes.DiscardByOriginalType(originalType);

            if (discarded > 0)
                Logger.Log($"Peersu!: discarded {discarded} queued fragment frame(s) of message type 0x{originalType:X2} (superseded transfer).");
        }

        /// <summary>
        /// Drops every partially-received inbound fragment transfer carrying the given original message
        /// type (update thread only — the reassembly map is mutated from <see cref="DispatchReceivedPacket"/>).
        /// Called when a beatmap change invalidates an in-flight asset stream.
        /// </summary>
        public void DiscardPartialFragmentReassemblies(byte originalType)
        {
            foreach (long transferId in fragmentReassemblies.Where(kv => kv.Value.OriginalType == originalType).Select(kv => kv.Key).ToList())
            {
                Logger.Log($"Peersu!: discarding partial fragment transfer {transferId} of message type 0x{originalType:X2} (superseded transfer).");
                fragmentReassemblies.Remove(transferId);
            }
        }

        /// <summary>
        /// Whether a co-op session is active — i.e. a peer is actually connected. The Aim/Tap role switch
        /// is only visible and clickable in this state; while disconnected the game plays normally.
        /// </summary>
        public bool IsCoopSessionActive => State.Value == SteamSessionState.Connected;

        /// <summary>
        /// Whether this player's song select is currently driven by the peer — i.e. the local
        /// <see cref="LocalSongSelectMode"/> is <see cref="CoopSongSelectMode.Mirrored"/> while a co-op
        /// session is active. While true, local song-select input (carousel navigation/selection, start
        /// attempts, mod toggles, filters) is ignored and the peer's streamed state drives the screen
        /// (GOALS.md Part 1). With both sides in <see cref="CoopSongSelectMode.Free"/> nobody is locked.
        /// </summary>
        public bool IsSongSelectMirrored => IsCoopSessionActive && LocalSongSelectMode.Value == CoopSongSelectMode.Mirrored;

        /// <summary>
        /// Whether this player drives the peer's song select — i.e. the peer's
        /// <see cref="PeerSongSelectMode"/> is <see cref="CoopSongSelectMode.Mirrored"/> (so the peer is
        /// locked) while a co-op session is active. The driver streams its live carousel / viewport and
        /// pushes its selection + mods + preview assets to the mirroring peer.
        /// </summary>
        public bool IsSongSelectDriver => IsCoopSessionActive && PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored;

        /// <summary>
        /// Whether this player may announce the start of a co-op gameplay round. The song-select driver
        /// (peer is <see cref="CoopSongSelectMode.Mirrored"/>) always may; when neither side is mirroring
        /// (both <see cref="CoopSongSelectMode.Free"/>) the side that sent the map request holds the
        /// round-start authority — no host privilege. The mirroring side never announces.
        /// </summary>
        public bool CanBroadcastGameplayStart => IsCoopSessionActive
                                                 && (PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored
                                                     || (LocalSongSelectMode.Value == CoopSongSelectMode.Free && PeerSongSelectMode.Value == CoopSongSelectMode.Free
                                                         && mapRequestStartAuthority));

        /// <summary>
        /// Whether local song-select input is locked because this player is mirroring the peer's song
        /// select (see <see cref="IsSongSelectMirrored"/>). Role switching and sync-bias editing remain
        /// available to either player regardless of this flag.
        /// </summary>
        public bool IsClientInputLocked => IsSongSelectMirrored;

        /// <summary>
        /// Swaps the local Aim/Tap role and notifies the peer so both switches stay inverse mirrors.
        /// No-op when no co-op session is active.
        /// </summary>
        public void SwitchRole()
        {
            if (disposed || !IsCoopSessionActive)
                return;

            SetRole(CoopProtocol.Opposite(LocalRole.Value));
        }

        private void SetRole(CoopRole role)
        {
            LocalRole.Value = role;
            rolesExplicitlySet = true;
            SendMessage(CoopProtocol.RoleChangePayload(role), SendType.Reliable);
        }

        /// <summary>
        /// Sets the sync bias mode and pushes it reliably to the peer. Editable by either player
        /// (GOALS.md Part 1): the receiver mirrors the value through the built-in
        /// <see cref="CoopProtocol.MSG_SYNC_BIAS"/> message, so both sides always agree. No-op while not
        /// connected.
        /// </summary>
        public void SetSyncBias(CoopSyncBias bias)
        {
            if (disposed || !IsCoopSessionActive)
                return;

            SyncBias.Value = bias;
            SendMessage(CoopProtocol.SyncBiasPayload(bias), SendType.Reliable);
        }

        /// <summary>
        /// Flips this player's per-session song-select mode (GOALS.md Part 1) and notifies the peer so both
        /// sides agree on who is the driver and who is mirroring. Mutual exclusion is enforced in the UI —
        /// a player can only opt into <see cref="CoopSongSelectMode.Mirrored"/> while the peer is in
        /// <see cref="CoopSongSelectMode.Free"/> — but the guard is re-checked here as a safety net. No-op
        /// while not connected.
        /// </summary>
        public void SetSongSelectMode(CoopSongSelectMode mode)
        {
            if (disposed || !IsCoopSessionActive)
                return;

            // safety net: refuse to mirror while the peer is already mirroring (would leave both sides locked).
            if (mode == CoopSongSelectMode.Mirrored && PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored)
                return;

            if (LocalSongSelectMode.Value == mode)
                return;

            LocalSongSelectMode.Value = mode;
            SendMessage(CoopProtocol.SongSelectModePayload(mode), SendType.Reliable);
        }

        /// <summary>
        /// Ends song-select mirroring when a co-op round starts. The selected map and mods are retained
        /// for the round; only the song-select authority state is cleared.
        /// </summary>
        public void EndSongSelectMirroringForGameplay()
        {
            if (disposed || !IsCoopSessionActive)
                return;

            resumeSongSelectMirroringAfterGameplay = LocalSongSelectMode.Value == CoopSongSelectMode.Mirrored;

            if (LocalSongSelectMode.Value != CoopSongSelectMode.Free)
            {
                LocalSongSelectMode.Value = CoopSongSelectMode.Free;
                SendMessage(CoopProtocol.SongSelectModePayload(CoopSongSelectMode.Free), SendType.Reliable);
            }

            if (PeerSongSelectMode.Value != CoopSongSelectMode.Free)
                PeerSongSelectMode.Value = CoopSongSelectMode.Free;
        }

        /// <summary>
        /// Restores mirrored song select after a gameplay round when mirroring was active before the round.
        /// </summary>
        public void ResumeSongSelectMirroringAfterGameplay()
        {
            if (disposed || !IsCoopSessionActive || !resumeSongSelectMirroringAfterGameplay)
                return;

            resumeSongSelectMirroringAfterGameplay = false;
            SetSongSelectMode(CoopSongSelectMode.Mirrored);
        }

        /// <summary>
        /// Sends a Free-mode map request to the peer (GOALS.md Part 2): "I selected this beatmap — want to
        /// play it together?" Refused while not connected, or while a request is already in flight
        /// (single-active-request lock). Returns true when the request went out.
        /// </summary>
        public bool SendMapRequest(CoopMapRequestInfo info)
        {
            if (disposed || !IsCoopSessionActive || info == null)
                return false;

            // single-active-request lock (GOALS.md Part 2): at most one pending request at a time in
            // either direction. Bugfix (free-mode load deadlock): the incoming prompt now has its own
            // `incomingMapRequestPending` flag, cleared by answering, by the peer's cancel/timeout message,
            // or when the connection drops — so this refusal can never become permanent: an unanswered
            // prompt used to leave the shared flag stuck and every later local start attempt rejected for
            // the rest of the session.
            if (mapRequestActive || incomingMapRequestPending)
                return false;

            mapRequestActive = true;
            mapRequestStartAuthority = true;
            AcceptedMapRequestMD5Hash = string.Empty;
            SendMessage(CoopProtocol.MapRequestPayload(info), SendType.Reliable);
            MapRequestSent?.Invoke();

            // bugfix: arm the unanswered-request watchdog. Without it, a peer that never answers (or
            // never sees the prompt) leaves the single-active-request lock stuck forever, and every
            // later start attempt is silently swallowed by the lock check in SendMapRequest.
            int generation = ++mapRequestGeneration;
            ScheduleDelayed(() => expireMapRequestIfUnanswered(generation), MapRequestTimeoutMs);
            return true;
        }

        /// <summary>
        /// Timeout watchdog: when an outgoing map request went unanswered for <see cref="MapRequestTimeoutMs"/>
        /// this side switches to the timed-out compact display (the request STILL counts as active) and tells
        /// the peer, which does the same. No-ops when the request was already answered / cancelled, a newer
        /// request superseded this generation, or the session dropped.
        /// </summary>
        private void expireMapRequestIfUnanswered(int generation)
        {
            if (disposed || generation != mapRequestGeneration || !mapRequestActive || !IsCoopSessionActive)
                return;

            // Timed-out state: both panels switch to the compact "Request timed out" display and hold it for
            // MapRequestTimeoutGraceMs. The locks stay held during that window — a timed-out request still
            // counts as active, so no new request can slip in mid-display. finalizeExpiredMapRequest then frees
            // everything; a sender cancel during the grace bumps the generation and cancels this finalizer.
            mapRequestTimedOut = true;

            SendMessage(CoopProtocol.MapRequestTimeoutPayload(), SendType.Reliable);

            Logger.Log($"Peersu!: outgoing map request timed out — no answer within {MapRequestTimeoutMs} ms; both panels show the timed-out display for {MapRequestTimeoutGraceMs} ms (request stays active during it).", LoggingTarget.Network);
            MapRequestTimedOut?.Invoke();

            ScheduleDelayed(() => finalizeExpiredMapRequest(generation), MapRequestTimeoutGraceMs);
        }

        /// <summary>
        /// Closes a timed-out outgoing request once the grace window elapsed: frees the single-active-request
        /// lock and round authority. No-ops when superseded by a newer generation (including a sender cancel
        /// during the grace window), or when the session dropped.
        /// </summary>
        private void finalizeExpiredMapRequest(int generation)
        {
            if (disposed || generation != mapRequestGeneration || !mapRequestActive || !IsCoopSessionActive)
                return;

            mapRequestActive = false;
            mapRequestStartAuthority = false;
            mapRequestTimedOut = false;

            Logger.Log("Peersu!: timed-out map request grace elapsed — sender panel closed and the single-active-request lock freed.", LoggingTarget.Network);
        }

        /// <summary>
        /// Closes an incoming request that timed out on the requester's side once this side's grace window
        /// elapsed: clears the pending flag (the compact timed-out panel closes with it) so the player can
        /// start maps again. No-ops when superseded by a newer incoming generation or when the session dropped.
        /// </summary>
        private void finalizeIncomingMapRequestTimeout(int generation)
        {
            if (disposed || generation != incomingMapRequestGeneration || !incomingMapRequestPending || !IsCoopSessionActive)
                return;

            incomingMapRequestPending = false;
            incomingMapRequestTimedOut = false;

            Logger.Log("Peersu!: timed-out incoming map request grace elapsed — prompt closed and the player can start maps again.", LoggingTarget.Network);
        }

        /// <summary>
        /// Cancels this side's pending outgoing map request (GOALS.md Part 2). The peer dismisses its overlay.
        /// </summary>
        public void CancelMapRequest()
        {
            if (disposed || !IsCoopSessionActive || !mapRequestActive)
                return;

            mapRequestActive = false;
            mapRequestStartAuthority = false;
            mapRequestTimedOut = false;
            mapRequestGeneration++;
            AcceptedMapRequestMD5Hash = string.Empty;
            Logger.Log("Peersu!: outgoing map request cancelled locally.", LoggingTarget.Network);
            SendMessage(CoopProtocol.MapRequestCancelPayload(), SendType.Reliable);
            OutgoingMapRequestCancelled?.Invoke();
        }

        /// <summary>
        /// Responds to a received map request (GOALS.md Part 2). Accepting or denying closes the peer's
        /// sender panel, and either response clears the local incoming request lock.
        /// </summary>
        public void RespondToMapRequest(bool accept, string beatmapMd5Hash = null)
        {
            // Bugfix (free-mode load deadlock): answer clears the INCOMING pending flag, never the
            // outgoing request lock — responding to the peer's prompt must not touch this side's own
            // outgoing request state (the two directions have separate flags since the deadlock fix).
            // A timed-out prompt (already showing its compact display) ignores responses: the request is
            // decided and only closes via its grace-window finalizer.
            if (disposed || !IsCoopSessionActive || !incomingMapRequestPending || incomingMapRequestTimedOut)
                return;

            incomingMapRequestPending = false;
            incomingMapRequestGeneration++;
            Logger.Log($"Peersu!: responding {(accept ? "accept" : "deny")} to incoming map request.", LoggingTarget.Network);
            SendMessage(accept ? CoopProtocol.MapRequestAcceptPayload(beatmapMd5Hash) : CoopProtocol.MapRequestDenyPayload(), SendType.Reliable);
            // GOALS.md Part 2: OsuGame subscribes to apply the requester's mods locally on accept.
            MapRequestResponded?.Invoke(accept);
        }

        /// <summary>
        /// Sends this side's Difficulty Adjust parameters to the peer (GOALS.md Part 4): CS / OD / HP /
        /// ExtendedLimits, debounced by the caller (OsuGameBase) while the driver tweaks sliders. AR is
        /// intentionally not carried — it stays client-local. Returns false when not connected or disposed.
        /// </summary>
        public bool SendModSync(CoopModSyncState state)
        {
            if (disposed || !IsCoopSessionActive || state == null)
                return false;

            SendMessage(CoopProtocol.ModSyncPayload(state), SendType.Reliable);
            return true;
        }

        /// <summary>
        /// Resets both song-select modes to <see cref="CoopSongSelectMode.Free"/> without sending anything
        /// (used on connect / disconnect / leave so every room starts fresh and a dropped peer never leaves
        /// this side stuck in a mirror).
        /// </summary>
        private void resetSongSelectModes()
        {
            resumeSongSelectMirroringAfterGameplay = false;
            LocalSongSelectMode.Value = CoopSongSelectMode.Free;
            PeerSongSelectMode.Value = CoopSongSelectMode.Free;
            // GOALS.md Part 2: a dropped/left peer must never leave this side stuck holding a map-request lock or stale round authority.
            // Bugfix (free-mode load deadlock): the incoming pending flag clears here too, so reconnecting
            // (or a dropped peer) can never leave a stale prompt blocking this side's own start attempts.
            mapRequestActive = false;
            mapRequestStartAuthority = false;
            mapRequestTimedOut = false;
            incomingMapRequestPending = false;
            incomingMapRequestTimedOut = false;
        }

        /// <summary>
        /// Folds a ping/pong probe reply into <see cref="SmoothedRttMs"/> (exponential moving
        /// average). Stale, implausible or clock-skewed probes are ignored.
        /// </summary>
        private void updateRttFromPong(long sentTimestampMs)
        {
            double rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentTimestampMs;

            // reject stale probes and gross clock skew between the two machines
            if (rtt < 0 || rtt > 10000)
                return;

            LatestPingSampleMs = rtt;
            SmoothedRttMs = SmoothedRttMs <= 0 ? rtt : SmoothedRttMs * 0.8 + rtt * 0.2;

            recentRttSamples.Add(rtt);
            if (recentRttSamples.Count > maxRttSamples)
                recentRttSamples.RemoveAt(0);

            if (rtt >= 100)
                // This is diagnostic telemetry rather than an actionable user error. Keep it in logs without
                // turning every transient sample into a blocking notification toast.
                Logger.Log($"Peersu!: high RTT probe sample {rtt:F0} ms (EMA {SmoothedRttMs:F0} ms; clock-start baseline {ClockStartRttMs:F0} ms).", LoggingTarget.Network, level: LogLevel.Verbose);
        }

        /// <summary>Resets the RTT probe state (called whenever a peer connection becomes active).</summary>
        private void resetRttState()
        {
            SmoothedRttMs = 0;
            LatestPingSampleMs = 0;
            recentRttSamples.Clear();
            lastPingSentTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// Deterministically assigns roles the moment a peer connection becomes active: the host takes
        /// Aim and the joining client takes Tap, so both switches start as inverse mirrors without any
        /// handshake packet (both sides compute the same result independently). Runs on the update thread
        /// before <see cref="PeerConnected"/> fires.
        /// </summary>
        private void assignDeterministicRoles()
        {
            LocalRole.Value = isHost ? CoopRole.Aim : CoopRole.Tap;
            PeerRole.Value = CoopProtocol.Opposite(LocalRole.Value);

            Logger.Log($"Peersu!: co-op roles assigned — this player is {(isHost ? "Aim" : "Tap")}, peer is {(isHost ? "Tap" : "Aim")}.");
        }

        #region steam callbacks (may arrive on any thread — always marshalled)

        private void onLobbyCreated(Result result, Lobby lobby) => RunOnUpdateThread(() =>
        {
            if (disposed || State.Value != SteamSessionState.Connecting)
                return;

            if (result != Result.OK || !lobby.Id.IsValid)
            {
                Logger.Log($"Peersu!: failed to create lobby ({result}).");
                State.Value = SteamSessionState.Idle;
                return;
            }

            currentLobby = lobby;
            hasLobby = true;
            setIsHost(true);

            currentLobby.SetData(HOST_STEAM_ID_KEY, SteamClient.SteamId.ToString());
            currentLobby.SetData(RELAY_PORT_KEY, RELAY_PORT.ToString());

            // keep the manager so PumpMessages can drain incoming relay packets from it.
            hostRelaySocketManager = SteamNetworkingSockets.CreateRelaySocket<PeersuHostRelaySocketManager>(RELAY_PORT);

            RoomCode.Value = currentLobby.Id.ToString();
            PeerCount.Value = Math.Max(0, currentLobby.MemberCount - 1);
            State.Value = SteamSessionState.Hosting;

            Logger.Log($"Peersu!: hosting lobby {currentLobby.Id} (room code {RoomCode.Value}).");
        });

        private void onLobbyEntered(Lobby lobby) => RunOnUpdateThread(() =>
        {
            // only relevant while actively joining a lobby by room code.
            if (disposed || !expectingJoin || State.Value != SteamSessionState.Connecting)
                return;

            expectingJoin = false;

            if (!lobby.Id.IsValid)
            {
                Logger.Log("Peersu!: failed to join lobby.");
                State.Value = SteamSessionState.Idle;
                return;
            }

            currentLobby = lobby;
            hasLobby = true;

            string hostIdValue = currentLobby.Data.FirstOrDefault(kv => kv.Key == HOST_STEAM_ID_KEY).Value;

            if (!ulong.TryParse(hostIdValue, out ulong hostSteamId) || hostSteamId == 0)
            {
                Logger.Log("Peersu!: the host is not advertising a Steam ID in the lobby; cannot connect.");
                LeaveCore();
                RoomCode.Value = string.Empty;
                State.Value = SteamSessionState.Idle;
                return;
            }

            // keep the manager so PumpMessages can drain incoming relay packets from it.
            clientRelayConnectionManager = SteamNetworkingSockets.ConnectRelay<PeersuClientRelayConnectionManager>((SteamId)hostSteamId, RELAY_PORT);

            RoomCode.Value = pendingJoinRoomCode;
            PeerCount.Value = Math.Max(0, currentLobby.MemberCount - 1);

            Logger.Log($"Peersu!: joined lobby {currentLobby.Id}, connecting to relay at host {hostSteamId}.");

            // state transitions to Connected once the relay connection status event fires.
        });

        private void onLobbyMemberJoined(Lobby lobby, Friend friend) => RunOnUpdateThread(() =>
        {
            if (disposed || !IsCurrentLobby(lobby))
                return;

            PeerCount.Value = Math.Max(0, lobby.MemberCount - 1);
        });

        private void onLobbyMemberLeave(Lobby lobby, Friend friend) => RunOnUpdateThread(() =>
        {
            if (disposed || !IsCurrentLobby(lobby))
                return;

            PeerCount.Value = Math.Max(0, lobby.MemberCount - 1);
        });

        private void onConnectionStatusChanged(Connection connection, ConnectionInfo info) => RunOnUpdateThread(() =>
        {
            if (disposed)
                return;

            switch (info.State)
            {
                case ConnectionState.Connected:
                    activeConnection = connection;
                    hasActiveConnection = true;
                    relayFirstMessageLogged = false;

                    // No host privilege: both sides re-broadcast their explicit role (if any) on connect
                    // so roles converge after a reconnect — role messages are inverse mappings, so a
                    // simultaneous exchange converges on the same mapping on both sides. When no side has
                    // an explicit role, fall back to the deterministic defaults (creator = Aim, joiner = Tap).
                    if (rolesExplicitlySet)
                        SendMessage(CoopProtocol.RoleChangePayload(LocalRole.Value), SendType.Reliable);
                    else
                        assignDeterministicRoles();

                    resetRttState();

                    // GOALS.md Part 1: a fresh room always starts with both sides in Free song-select mode
                    // (and no driver/mirror routing); a reconnect must not resume a stale mirror.
                    resetSongSelectModes();

                    // No bias re-sync push on connect: both sides reset to Balanced on disconnect, so
                    // there is nothing to converge (and no host-only push).

                    State.Value = SteamSessionState.Connected;
                    PeerConnected?.Invoke();
                    break;

                case ConnectionState.ClosedByPeer:
                case ConnectionState.Dead:
                case ConnectionState.None:
                    if (hasActiveConnection)
                    {
                        hasActiveConnection = false;
                        activeConnection = default;
                        // GOALS.md Run 7 Part 1: the peer is gone — drop any paced fragment frames.
                        clearPendingFragmentSends();
                        // Whitelist safety net: capture the request state before the reset clears it, so a
                        // dropped peer ends any in-flight map request early instead of leaving stale locks.
                        bool hadActiveMapRequest = mapRequestActive || incomingMapRequestPending;
                        // GOALS.md Part 1: the peer is gone — drop back to Free song-select mode so this
                        // side is never left stuck mirroring a peer that no longer exists.
                        resetSongSelectModes();
                        State.Value = hasLobby ? SteamSessionState.Hosting : SteamSessionState.Idle;
                        PeerDisconnected?.Invoke();
                        Logger.Log("Peersu!: peer connection dropped — ending any in-flight map request and raising the disconnect notice.", LoggingTarget.Network);
                        PeerConnectionLost?.Invoke(false);

                        if (hadActiveMapRequest)
                            MapRequestDismissed?.Invoke();
                    }

                    break;
            }
        });

        #endregion

        #region relay message entry points (invoked by the Steam relay managers)

        /// <summary>
        /// Copies an incoming relay packet and delivers it to <see cref="MessageReceived"/> on the update thread,
        /// after applying any built-in protocol messages (e.g. role swaps).
        /// The native buffer is only valid during the callback, so it is copied here synchronously.
        /// </summary>
        internal void HandleRelayMessage(IntPtr data, int size)
        {
            if (disposed || size <= 0)
                return;

            if (!relayFirstMessageLogged)
            {
                relayFirstMessageLogged = true;
                Logger.Log($"Peersu!: first relay message received ({size} bytes, message type 0x{Marshal.ReadByte(data):X2}).");
            }

            var buffer = new byte[size];
            Marshal.Copy(data, buffer, 0, size);

            RunOnUpdateThread(() => DispatchReceivedPacket(buffer));
        }

        /// <summary>
        /// GOALS.md Run 7 Part 1: reassembles <see cref="CoopProtocol.MSG_TRANSPORT_FRAGMENT"/> frames
        /// into whole messages and runs the built-in protocol handling + <see cref="MessageReceived"/>
        /// dispatch on the update thread. Incomplete transfers return silently (their remaining frames
        /// complete them later); fragments older than <see cref="FRAGMENT_REASSEMBLY_TIMEOUT_MS"/> are
        /// pruned lazily here.
        /// </summary>
        private void DispatchReceivedPacket(byte[] buffer)
        {
            if (disposed || buffer == null || buffer.Length == 0)
                return;

            if (CoopProtocol.TryParseTransportFragment(buffer, out long transferId, out ushort chunkIndex, out ushort totalChunks, out byte originalType, out byte[] chunkData))
            {
                long nowMs = Environment.TickCount64;

                // prune stale transfers first so a lost peer cannot grow the reassembly map forever.
                foreach (long staleId in fragmentReassemblies.Where(kv => nowMs - kv.Value.CreatedMs > FRAGMENT_REASSEMBLY_TIMEOUT_MS).Select(kv => kv.Key).ToList())
                    fragmentReassemblies.Remove(staleId);

                if (!fragmentReassemblies.TryGetValue(transferId, out FragmentReassembly reassembly))
                {
                    if (fragmentReassemblies.Count >= MAX_FRAGMENT_REASSEMBLIES && fragmentReassemblies.Count > 0)
                    {
                        // evict the oldest transfer to make room — a stalled transfer must not block new ones.
                        long oldestId = fragmentReassemblies.OrderBy(kv => kv.Value.CreatedMs).First().Key;
                        Logger.Log($"Peersu!: fragment reassembly map full; evicted transfer {oldestId}.");
                        fragmentReassemblies.Remove(oldestId);
                    }

                    reassembly = new FragmentReassembly(totalChunks, originalType);
                    fragmentReassemblies[transferId] = reassembly;
                }

                if (reassembly.TotalChunks != totalChunks)
                {
                    // conflicting frame for an existing transfer — drop the whole transfer rather than
                    // deliver a corrupted message.
                    Logger.Log($"Peersu!: conflicting fragment frame for transfer {transferId} (totalChunks mismatch); dropping it.");
                    fragmentReassemblies.Remove(transferId);
                    return;
                }

                if (chunkIndex < reassembly.TotalChunks && reassembly.Chunks[chunkIndex] == null)
                {
                    reassembly.Chunks[chunkIndex] = chunkData;
                    reassembly.Received++;
                }

                if (reassembly.Received < reassembly.TotalChunks)
                    return;

                // every chunk arrived — rebuild the original payload and deliver it as one message.
                fragmentReassemblies.Remove(transferId);

                int originalLength = 0;
                foreach (byte[] chunk in reassembly.Chunks)
                    originalLength += chunk.Length;

                var original = new byte[originalLength];
                int offset = 0;

                foreach (byte[] chunk in reassembly.Chunks)
                {
                    Array.Copy(chunk, 0, original, offset, chunk.Length);
                    offset += chunk.Length;
                }

                if (original.Length > 0 && original[0] != originalType)
                    Logger.Log($"Peersu!: reassembled transfer {transferId} type 0x{original[0]:X2} disagrees with the fragment header (0x{originalType:X2}); delivering anyway.");

                Logger.Log($"Peersu!: reassembled fragmented message (transfer {transferId}, {original.Length} bytes, type 0x{(original.Length > 0 ? original[0] : 0):X2}).");

                DispatchBuiltInMessage(original);
                return;
            }

            DispatchBuiltInMessage(buffer);
        }

        /// <summary>
        /// Applies the built-in protocol messages (role swap, sync bias, ping/pong) and
        /// delivers the remaining payload to <see cref="MessageReceived"/>. Shared by the relay and
        /// loopback entry points (previously duplicated) so both transports behave identically.
        /// </summary>
        private void DispatchBuiltInMessage(byte[] buffer)
        {
            if (disposed || buffer == null || buffer.Length == 0)
                return;

            if (CoopProtocol.TryParseRoleChange(buffer, out CoopRole peerRole))
            {
                PeerRole.Value = peerRole;
                LocalRole.Value = CoopProtocol.Opposite(peerRole);
                rolesExplicitlySet = true;
            }

            // built-in Part 5 protocol messages (handled here, not dispatched to consumers):
            if (CoopProtocol.TryParseSyncBias(buffer, out CoopSyncBias receivedBias))
            {
                // Editable by either player (GOALS.md Part 1): both sides mirror the incoming value so they
                // always agree. A locked/disabled UI subscriber on SyncBias.ValueChanged used to throw here
                // and kill the relay receive pump; never let the mirror fail the pump.
                try
                {
                    SyncBias.Value = receivedBias;
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to mirror the peer's sync bias ({ex.Message}).");
                }

                return;
            }

            if (CoopProtocol.TryParseSongSelectMode(buffer, out CoopSongSelectMode peerSongSelectMode))
            {
                // GOALS.md Part 1: track the peer's mode so both sides agree on who drives and who mirrors.
                // Mutual exclusion is enforced by the UI + SetSongSelectMode, so a Mirrored peer never races
                // a local Mirrored; this just records the peer's state.
                PeerSongSelectMode.Value = peerSongSelectMode;
                return;
            }

            if (CoopProtocol.TryParsePing(buffer, out long pingTimestampMs))
            {
                // ephemeral latency probe — unreliable is fine; a lost pong just skips one sample.
                SendMessage(CoopProtocol.PongPayload(pingTimestampMs), SendType.Unreliable | SendType.NoNagle);
                return;
            }

            if (CoopProtocol.TryParsePong(buffer, out long pongTimestampMs))
            {
                updateRttFromPong(pongTimestampMs);
                return;
            }

            if (CoopProtocol.TryParseMapRequest(buffer, out CoopMapRequestInfo incomingMapRequest))
            {
                // GOALS.md Part 2: peer requests a map. Ignore while this side already holds a request in
                // flight (single-active-request lock, GOALS semantics) so two overlays never stack.
                // Bugfix (free-mode load deadlock): incoming prompts now track on their own
                // `incomingMapRequestPending` flag — the old code set the shared outgoing lock here, so a
                // prompt the player never answered blocked every later local start attempt for the rest of
                // the session. The prompt stays up until answered, cancelled by the peer, timed out by the
                // peer's expiry message, or dropped with the connection (PeerConnectionLost) — it is never
                // self-dismissed into a deny, so only an explicit decline can end a request early.
                if (!mapRequestActive && !incomingMapRequestPending)
                {
                    incomingMapRequestPending = true;
                    incomingMapRequestTimedOut = false;
                    MapRequestReceived?.Invoke(incomingMapRequest);
                }
                else
                {
                    // bugfix: surface the drop instead of swallowing it silently — the peer is left
                    // waiting on an answer that will never come.
                    Logger.Log($"Peersu!: ignoring incoming map request — this side already holds a request in flight.", LoggingTarget.Network);
                }

                return;
            }

            if (CoopProtocol.TryParseMapRequestCancel(buffer))
            {
                // GOALS.md Part 2: sender cancelled — dismiss the overlay and free the incoming pending
                // flag. Bugfix (free-mode load deadlock): only the incoming flag is touched; the peer's
                // cancel says nothing about this side's own outgoing request state. The generation bump also
                // invalidates any in-flight timed-out grace finalizer for this prompt.
                incomingMapRequestPending = false;
                incomingMapRequestTimedOut = false;
                incomingMapRequestGeneration++;
                Logger.Log("Peersu!: incoming map request cancelled by peer.", LoggingTarget.Network);
                MapRequestCancelled?.Invoke();
                return;
            }

            if (CoopProtocol.TryParseMapRequestAccept(buffer, out string acceptedMd5Hash))
            {
                // GOALS.md Part 2: peer accepted our request — free the lock so we can request again.
                // Bugfix (late accept after timeout): a timed-out request is already decided and inside its
                // grace display window — drop the accept silently WITHOUT replying with a cancel; both sides
                // close their panels on their own grace timers and the round-start path never sees it.
                if (mapRequestTimedOut)
                {
                    Logger.Log("Peersu!: late map-request accept dropped — the request had already timed out; no reply sent, both sides close on their grace timers.", LoggingTarget.Network);
                    return;
                }

                // Bugfix (late accept after expiry): if this request already expired (or was cancelled /
                // denied), the round-start authority is gone — firing the accepted path now would start a
                // round that can never be announced, desyncing both players. Tell the peer their prompt is
                // stale instead and drop the accept.
                if (!mapRequestActive || !mapRequestStartAuthority)
                {
                    Logger.Log($"Peersu!: late map-request accept dropped — the request already expired or was cancelled; peer prompt cancelled in reply.", LoggingTarget.Network);
                    SendMessage(CoopProtocol.MapRequestCancelPayload(), SendType.Reliable);
                    return;
                }

                mapRequestActive = false;
                mapRequestGeneration++;
                AcceptedMapRequestMD5Hash = acceptedMd5Hash;
                Logger.Log("Peersu!: outgoing map request accepted by peer.", LoggingTarget.Network);
                MapRequestAccepted?.Invoke();
                return;
            }

            if (CoopProtocol.TryParseMapRequestDeny(buffer))
            {
                // GOALS.md Part 2: peer denied our request — free the lock and drop round authority.
                // A deny arriving while this side's request is already timed out must not fire a stale
                // denial transition or cut the grace display short — drop it silently.
                if (mapRequestTimedOut)
                {
                    Logger.Log("Peersu!: late map-request deny dropped — the request had already timed out.", LoggingTarget.Network);
                    return;
                }

                // Bugfix (stale deny): only notify when a request was actually in flight; a deny arriving
                // after this side already expired or cancelled must not trigger a stale panel transition.
                bool hadRequestInFlight = mapRequestActive;
                mapRequestActive = false;
                mapRequestStartAuthority = false;
                mapRequestTimedOut = false;
                mapRequestGeneration++;

                if (hadRequestInFlight)
                {
                    Logger.Log("Peersu!: outgoing map request denied by peer.", LoggingTarget.Network);
                    MapRequestDenied?.Invoke();
                }

                return;
            }

            if (CoopProtocol.TryParseMapRequestTimeout(buffer))
            {
                // The requester's expiry fired on their side: this prompt timed out too. Switch to the compact
                // "Request timed out" display and hold it for MapRequestTimeoutGraceMs — the request still
                // counts as active during that window (the pending flag stays held), then closes via the
                // finalizer below. Duplicate/stale timeouts after a cancel are ignored by the guards.
                if (!incomingMapRequestPending || incomingMapRequestTimedOut)
                    return;

                incomingMapRequestTimedOut = true;

                // disarm the self-dismiss backstop watchdog — this prompt is already transitioning to its timed-out display.
                int generation = ++incomingMapRequestGeneration;

                Logger.Log($"Peersu!: peer's map request timed out unanswered — switching prompt to the timed-out display for {MapRequestTimeoutGraceMs} ms (request stays active during it).", LoggingTarget.Network);
                MapRequestTimedOut?.Invoke();

                ScheduleDelayed(() => finalizeIncomingMapRequestTimeout(generation), MapRequestTimeoutGraceMs);
                return;
            }

            if (CoopProtocol.TryParseModSync(buffer, out CoopModSyncState modSyncState))
            {
                // GOALS.md Part 4: peer synced its Difficulty Adjust parameters (CS/OD/HP/ExtendedLimits).
                // OsuGameBase applies them to the local DA mod; AR is never carried and stays client-local.
                ModSyncReceived?.Invoke(modSyncState);
                return;
            }

            MessageReceived?.Invoke(buffer);
        }

        /// <summary>
        /// Drains pending relay packets on the update thread. Steam only delivers incoming messages when
        /// the application calls <c>Receive()</c> on the socket/connection manager — without this pump no
        /// peer message is ever received (roles, song-select state and gameplay sync would all stay dead).
        /// Safe to call every frame; a no-op while there is no active relay socket (host) or connection
        /// (client). A failure is logged once instead of spamming the log every frame.
        /// </summary>
        public void PumpMessages()
        {
            if (disposed)
                return;

            // periodically probe the RTT (ping/pong) while connected so SmoothedRttMs stays fresh
            // for the AimBias / TapBias clock stagger.
            if (IsCoopSessionActive)
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                if (nowMs - lastPingSentTimeMs >= PING_INTERVAL_MS)
                {
                    lastPingSentTimeMs = nowMs;
                    // ephemeral latency probe — unreliable is fine; a lost ping just skips one RTT sample.
                    SendMessage(CoopProtocol.PingPayload(nowMs), SendType.Unreliable | SendType.NoNagle);
                }
            }

            // GOALS.md Run 7 Part 1: pace queued fragment frames (LimitExceeded backpressure).
            // Stale inbound reassemblies are pruned lazily inside DispatchReceivedPacket.
            pumpFragmentSendQueue();

            try
            {
                hostRelaySocketManager?.Receive(32);

                if (clientRelayConnectionManager != null && clientRelayConnectionManager.Connected)
                    clientRelayConnectionManager.Receive(32);
            }
            catch (Exception ex)
            {
                if (!relayPumpFailureLogged)
                {
                    relayPumpFailureLogged = true;
                    Logger.Log($"Peersu!: relay receive pump failed. {ex.Message}");
                }
            }
        }

        #endregion

        #region loopback entry points (invoked by the loopback channel worker thread — always marshalled)

        /// <summary>
        /// Loopback transport connected: the peer is up and the co-op session becomes active, mirroring the
        /// relay path's <see cref="ConnectionState.Connected"/> handling.
        /// </summary>
        private void onLoopbackConnected() => RunOnUpdateThread(() =>
        {
            if (disposed || loopbackConnected)
                return;

            loopbackConnected = true;
            assignDeterministicRoles();
            resetRttState();

            // GOALS.md Part 1: a fresh room starts with both sides in Free song-select mode.
            resetSongSelectModes();

            State.Value = SteamSessionState.Connected;
            PeerCount.Value = 1;
            PeerConnected?.Invoke();

            Logger.Log("Peersu!: loopback peer connected.");
        });

        /// <summary>
        /// Loopback transport dropped (peer exited or connection failed after connect): fall back to
        /// hosting/idle, mirroring the relay path's closed/dead handling.
        /// </summary>
        private void onLoopbackDisconnected() => RunOnUpdateThread(() =>
        {
            if (disposed || !loopbackConnected)
                return;

            loopbackConnected = false;
            PeerCount.Value = 0;
            // Whitelist safety net: capture the request state before the reset clears it, so a dropped
            // peer ends any in-flight map request early instead of leaving stale locks.
            bool hadActiveMapRequest = mapRequestActive || incomingMapRequestPending;
            // GOALS.md Part 1: the peer is gone — drop back to Free song-select mode.
            resetSongSelectModes();
            State.Value = isHost ? SteamSessionState.Hosting : SteamSessionState.Idle;
            PeerDisconnected?.Invoke();
            Logger.Log("Peersu!: loopback peer disconnected — raising the disconnect notice.", LoggingTarget.Network);
            PeerConnectionLost?.Invoke(false);

            if (hadActiveMapRequest)
                MapRequestDismissed?.Invoke();

            Logger.Log("Peersu!: loopback peer disconnected.");
        });

        /// <summary>
        /// Loopback-mode message entry point: applies built-in protocol messages (role swaps) and delivers
        /// the payload to <see cref="MessageReceived"/> on the update thread, mirroring
        /// <see cref="HandleRelayMessage"/>.
        /// </summary>
        internal void HandleLoopbackMessage(byte[] buffer)
        {
            if (disposed || buffer == null || buffer.Length == 0)
                return;

            RunOnUpdateThread(() => DispatchReceivedPacket(buffer));
        }

        #endregion

        #region LAN entry points (invoked by the LAN channel worker thread — always marshalled)

        private void HostLan()
        {
            disposeLanChannel();

            try
            {
                lanChannel = PeersuLanChannel.CreateHost(PeersuLanChannel.DEFAULT_PORT);
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: LAN host channel failed to start. {ex.Message}");
                return;
            }

            lanChannel.OnConnected += onLanConnected;
            lanChannel.OnDisconnected += onLanDisconnected;
            lanChannel.OnMessage += HandleLanMessage;
            lanChannel.OnConnectFailed += onLanConnectFailed;

            setIsHost(true);
            State.Value = SteamSessionState.Hosting;
            RoomCode.Value = PeersuLanChannel.GetLocalLanIPAddress();

            Logger.Log($"Peersu!: LAN host listening on {RoomCode.Value}:{lanChannel.Port}.");
        }

        private void JoinLan(string endpoint)
        {
            if (!PeersuLanChannel.TryParseEndpoint(endpoint, out var address, out int port))
            {
                Logger.Log($"Peersu!: \"{endpoint}\" is not a valid IP address.");
                return;
            }

            disposeLanChannel();
            State.Value = SteamSessionState.Connecting;
            Logger.Log($"Peersu!: connecting to LAN host {address}:{port}.");

            try
            {
                lanChannel = PeersuLanChannel.CreateClient(address, port);
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu!: LAN client channel failed to start. {ex.Message}");
                State.Value = SteamSessionState.Idle;
                return;
            }

            lanChannel.OnConnected += onLanConnected;
            lanChannel.OnDisconnected += onLanDisconnected;
            lanChannel.OnMessage += HandleLanMessage;
            lanChannel.OnConnectFailed += onLanConnectFailed;

            if (lanChannel.IsConnected)
                onLanConnected();
        }

        private void disposeLanChannel()
        {
            if (lanChannel == null)
                return;

            lanChannel.OnConnected -= onLanConnected;
            lanChannel.OnDisconnected -= onLanDisconnected;
            lanChannel.OnMessage -= HandleLanMessage;
            lanChannel.OnConnectFailed -= onLanConnectFailed;
            lanChannel.Dispose();
            lanChannel = null;
        }

        private void onLanConnected() => RunOnUpdateThread(() =>
        {
            if (disposed || lanConnected)
                return;

            lanConnected = true;
            assignDeterministicRoles();
            resetRttState();
            resetSongSelectModes();

            State.Value = SteamSessionState.Connected;
            PeerCount.Value = 1;
            PeerConnected?.Invoke();

            Logger.Log("Peersu!: LAN peer connected.");
        });

        private void onLanDisconnected() => RunOnUpdateThread(() =>
        {
            if (disposed || !lanConnected)
                return;

            lanConnected = false;
            PeerCount.Value = 0;
            bool hadActiveMapRequest = mapRequestActive || incomingMapRequestPending;
            resetSongSelectModes();
            State.Value = isHost ? SteamSessionState.Hosting : SteamSessionState.Idle;
            PeerDisconnected?.Invoke();
            Logger.Log("Peersu!: LAN peer disconnected — raising the disconnect notice.", LoggingTarget.Network);
            PeerConnectionLost?.Invoke(false);

            if (hadActiveMapRequest)
                MapRequestDismissed?.Invoke();

            Logger.Log("Peersu!: LAN peer disconnected.");
        });

        private void onLanConnectFailed(string error) => RunOnUpdateThread(() =>
        {
            if (disposed || lanConnected)
                return;

            Logger.Log($"Peersu!: LAN connect failed — {error}");
            disposeLanChannel();
            setIsHost(false);
            PeerCount.Value = 0;
            State.Value = LanMode || SteamClient.IsValid ? SteamSessionState.Idle : SteamSessionState.Unavailable;
        });

        internal void HandleLanMessage(byte[] buffer)
        {
            if (disposed || buffer == null || buffer.Length == 0)
                return;

            RunOnUpdateThread(() => DispatchReceivedPacket(buffer));
        }

        #endregion

        private bool IsCurrentLobby(Lobby lobby) =>
            hasLobby && lobby.Id.Value == currentLobby.Id.Value;

        private void LeaveCore()
        {
            expectingJoin = false;
            setIsHost(false);

            // a fresh session starts from the default bias (Balanced) with no stale RTT sample, and both
            // sides back in Free song-select mode (GOALS.md Part 1).
            SyncBias.Value = CoopSyncBias.AimBias;
            resetSongSelectModes();
            resetRttState();

            if (hasLobby)
            {
                try
                {
                    currentLobby.Leave();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: leaving lobby failed. {ex}");
                }

                currentLobby = default;
                hasLobby = false;
            }

            if (hasActiveConnection)
            {
                try
                {
                    activeConnection.Close();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: closing relay connection failed. {ex}");
                }

                hasActiveConnection = false;
                activeConnection = default;
            }

            // tear the relay managers down so the receive pump stops and a fresh host/join starts clean.
            if (hostRelaySocketManager != null)
            {
                try
                {
                    hostRelaySocketManager.Close();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: closing relay socket failed. {ex}");
                }

                hostRelaySocketManager = null;
            }

            clientRelayConnectionManager = null;
            relayFirstMessageLogged = false;
            relayPumpFailureLogged = false;
        }

        /// <summary>
        /// Runs <param name="action"/> on the osu!framework update thread, queueing it through the scheduler
        /// when currently invoked from a Steam callback thread.
        /// </summary>
        private void RunOnUpdateThread(Action action)
        {
            if (ThreadSafety.IsUpdateThread)
                action();
            else
                updateScheduler.Add(action);
        }

        /// <summary>
        /// Runs <param name="action"/> on the update thread after <param name="delayMs"/> milliseconds.
        /// No-op once disposed. Used to retry sends the relay rejects while the connection handshake is
        /// still settling (e.g. the song-select state push right after a peer connects).
        /// </summary>
        public void ScheduleDelayed(Action action, double delayMs)
        {
            if (disposed || action == null)
                return;

            updateScheduler.AddDelayed(action, delayMs);
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            disposeLanChannel();

            if (LoopbackEnabled)
            {
                // no Steam matchmaking/relay subscriptions were made in loopback mode —
                // just tear down the local channel.
                if (loopback != null)
                {
                    loopback.OnConnected -= onLoopbackConnected;
                    loopback.OnDisconnected -= onLoopbackDisconnected;
                    loopback.OnMessage -= HandleLoopbackMessage;
                    loopback.Dispose();
                    loopback = null;
                }

                if (Current == this)
                    Current = null;

                return;
            }

            SteamMatchmaking.OnLobbyCreated -= onLobbyCreated;
            SteamMatchmaking.OnLobbyEntered -= onLobbyEntered;
            SteamMatchmaking.OnLobbyMemberJoined -= onLobbyMemberJoined;
            SteamMatchmaking.OnLobbyMemberLeave -= onLobbyMemberLeave;
            SteamNetworkingSockets.OnConnectionStatusChanged -= onConnectionStatusChanged;

            LeaveCore();

            // NOTE: deliberately not resetting RoomCode/PeerCount/State here — Dispose runs during
            // app teardown on a non-update thread, and mutating bindables would drive UI listeners
            // (e.g. the toolbar role switch) into transform mutations on the wrong thread.

            if (Current == this)
                Current = null;
        }
    }
}
