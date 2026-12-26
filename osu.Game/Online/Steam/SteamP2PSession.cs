// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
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
        /// session (host pill switch, received RoleChange packet or host transfer). Part 4 (Run 2):
        /// once true, peer connects must not reset the roles back to the deterministic defaults — the
        /// host keeps its chosen role and re-broadcasts it on connect and round start, and the client
        /// keeps mirroring until a fresh broadcast corrects it.
        /// </summary>
        private bool rolesExplicitlySet;

        /// <summary>
        /// The active sync bias mode (GOALS.md Part 5). Host-authoritative: the host changes it via
        /// <see cref="SetSyncBias"/> (pushed reliably to the peer); clients mirror the host's value
        /// through the built-in <see cref="CoopProtocol.MSG_SYNC_BIAS"/> message.
        /// </summary>
        public readonly Bindable<CoopSyncBias> SyncBias = new Bindable<CoopSyncBias>(CoopSyncBias.AimBias);

        /// <summary>
        /// Smoothed round-trip time to the peer in milliseconds (EMA of ping/pong probes), 0 until
        /// the first probe completes. Drives the RTT / 2 gameplay-clock stagger for the authoritative
        /// player in AimBias / TapBias.
        /// </summary>
        public double SmoothedRttMs { get; private set; }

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

        private readonly List<double> recentRttSamples = new List<double>(30);
        private const int maxRttSamples = 30;

        private long lastPingSentTimeMs;

        /// <summary>Interval between RTT probes while a peer is connected.</summary>
        private const long PING_INTERVAL_MS = 1000;

        private bool isHost;

        /// <summary>
        /// Whether this player created the lobby (song-select authority, ready-handshake initiator)
        /// or received host authority via a mid-session transfer (MSG_HOST_TRANSFER). True until the
        /// authority is transferred away or the session is left/disposed.
        /// </summary>
        public bool IsHost => isHost;

        /// <summary>
        /// Reactive mirror of <see cref="IsHost"/> for UI binding (the toolbar transfer-host button
        /// and the song-select mirror visibility). Only refreshed on the update thread.
        /// </summary>
        public readonly BindableBool IsHostBindable = new BindableBool();

        /// <summary>Raised on the update thread when the co-op host authority moved between peers (in either direction).</summary>
        public event Action HostChanged;

        /// <summary>
        /// Sets <see cref="isHost"/> and refreshes the reactive mirror when on the update thread.
        /// The mirror is deliberately skipped on non-update threads (the dispose/teardown path),
        /// where firing UI listeners would mutate drawables off-thread.
        /// </summary>
        private void setIsHost(bool value)
        {
            isHost = value;

            if (ThreadSafety.IsUpdateThread)
                IsHostBindable.Value = value;
        }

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
        /// Maximum fragment frames kept awaiting a send-queue retry. Bounded so a sustained
        /// <see cref="Result.LimitExceeded"/> condition cannot grow the queue without limit. Sized for
        /// the largest single co-op transfer (a 384 KB preview-audio clip = 32 frames) plus several
        /// concurrent thumbnail transfers, so a burst of bulk frames cannot overflow the queue and
        /// drop frames of other transfers.
        /// </summary>
        private const int MAX_PENDING_FRAGMENT_SEND = 1024;

        /// <summary>Maximum send attempts for one fragment frame before it is dropped (paced retries).</summary>
        private const int FRAGMENT_SEND_MAX_ATTEMPTS = 40;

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

        /// <summary>Fragment frames queued for paced retry after <see cref="Result.LimitExceeded"/>.</summary>
        private readonly List<PendingFragmentSend> pendingFragmentSends = new List<PendingFragmentSend>();

        /// <summary>Guards <see cref="pendingFragmentSends"/> (written from send threads and the update thread).</summary>
        private readonly object sendQueueLock = new object();

        /// <summary>Inbound fragment frames awaiting completion, keyed by transfer id.</summary>
        private readonly Dictionary<long, FragmentReassembly> fragmentReassemblies = new Dictionary<long, FragmentReassembly>();

        /// <summary>One fragment frame awaiting a send-queue retry.</summary>
        private class PendingFragmentSend
        {
            public byte[] Packet { get; set; }
            public SendType SendType { get; set; }
            public int Attempts;
            public long NextAttemptMs;

            /// <summary>
            /// Whether this frame carries bulk asset-streaming data (thumbnail/audio chunk, message types
            /// 0x14/0x16). Bulk frames are retried only after every control frame in the queue has
            /// drained, so round/playback control never starves behind a large asset transfer.
            /// </summary>
            public bool IsBulk =>
                Packet != null && Packet.Length > 13
                && (Packet[13] == CoopProtocol.MSG_BEATMAP_THUMB_DATA || Packet[13] == CoopProtocol.MSG_BEATMAP_AUDIO_DATA);
        }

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
        private bool disposed;

        public SteamP2PSession(Scheduler updateScheduler)
        {
            this.updateScheduler = updateScheduler;
            Current = this;
        }

        /// <summary>
        /// Subscribe to Steam matchmaking/connection events. Only effective when the Steam client is valid;
        /// otherwise the state is set to <see cref="SteamSessionState.Unavailable"/> and nothing is subscribed.
        /// </summary>
        public bool Initialise()
        {
            if (LoopbackEnabled)
            {
                // loopback autotest mode: no Steam networking involved; the peer is reached over a local
                // channel (see PeersuLoopbackChannel). Steam presence is irrelevant here.
                State.Value = SteamSessionState.Idle;
                return true;
            }

            if (!SteamClient.IsValid)
            {
                State.Value = SteamSessionState.Unavailable;
                return false;
            }

            State.Value = SteamSessionState.Idle;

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
        /// trip the relay's send-buffer budget; frames refused with <see cref="Result.LimitExceeded"/>
        /// are paced through a retry queue instead of being dropped.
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

            if (!hasActiveConnection)
                return false;

            // universal transport-level chunking: anything above 12 KB goes out as fragment frames.
            if (data.Length > CoopProtocol.TRANSPORT_CHUNK_MAX_BYTES)
                return SendFragmented(data, sendType);

            Result result = activeConnection.SendMessage(data, sendType);

            if (result != Result.OK)
            {
                byte messageType = data.Length > 0 ? data[0] : (byte)0;
                Logger.Log($"Peersu!: relay send failed with {result} ({data.Length} bytes, message type 0x{messageType:X2}).");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Splits an oversized payload into fragment frames and sends them sequentially. A frame refused
        /// with <see cref="Result.LimitExceeded"/> (or any other non-OK result) is queued for paced retry
        /// on the update thread instead of failing the whole send — the receiver reassembles out-of-order
        /// and duplicate frames by transfer id.
        /// </summary>
        private bool SendFragmented(byte[] data, SendType sendType)
        {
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

                Result result = activeConnection.SendMessage(frame, sendType);

                if (result == Result.OK)
                    continue;

                if (result == Result.LimitExceeded)
                {
                    // relay send buffer saturated: pace this frame through the retry queue and keep
                    // pushing the remaining chunks — the receiver tolerates out-of-order arrival.
                    EnqueueFragmentSend(frame, sendType);
                    continue;
                }

                byte messageType = data.Length > 0 ? data[0] : (byte)0;
                Logger.Log($"Peersu!: relay fragmented send failed with {result} (transfer {transferId}, chunk {chunkIndex}/{totalChunks}, message type 0x{messageType:X2}).");
                return false;
            }

            return true;
        }

        /// <summary>Queues a fragment frame for paced retry (update-thread pump).</summary>
        private void EnqueueFragmentSend(byte[] frame, SendType sendType)
        {
            lock (sendQueueLock)
            {
                if (pendingFragmentSends.Count >= MAX_PENDING_FRAGMENT_SEND)
                {
                    Logger.Log("Peersu!: fragment send queue is full; dropping the oldest queued frame.");
                    pendingFragmentSends.RemoveAt(0);
                }

                pendingFragmentSends.Add(new PendingFragmentSend
                {
                    Packet = frame,
                    SendType = sendType,
                    Attempts = 1,
                    NextAttemptMs = Environment.TickCount64 + 25,
                });
            }
        }

        /// <summary>
        /// Retries queued fragment frames once their backoff elapsed. Called every update frame from
        /// <see cref="PumpMessages"/>; frames that keep hitting <see cref="Result.LimitExceeded"/> back
        /// off exponentially and are dropped after <see cref="FRAGMENT_SEND_MAX_ATTEMPTS"/> attempts.
        /// </summary>
        private void pumpFragmentSendQueue()
        {
            if (disposed)
                return;

            PendingFragmentSend[] due = null;

            lock (sendQueueLock)
            {
                if (pendingFragmentSends.Count == 0)
                    return;

                long nowMs = Environment.TickCount64;
                var ready = new List<PendingFragmentSend>();

                for (int i = pendingFragmentSends.Count - 1; i >= 0; i--)
                {
                    if (pendingFragmentSends[i].NextAttemptMs <= nowMs)
                    {
                        ready.Add(pendingFragmentSends[i]);
                        pendingFragmentSends.RemoveAt(i);
                    }
                }

                if (ready.Count > 0)
                {
                    ready.Reverse();

                    // control frames drain before bulk asset frames (stable order within each group),
                    // so a saturated queue never delays round/playback control behind a large transfer.
                    ready = ready.OrderBy(pending => pending.IsBulk).ToList();
                    due = ready.ToArray();
                }
            }

            if (due == null)
                return;

            if (!hasActiveConnection)
            {
                clearPendingFragmentSends();
                return;
            }

            foreach (PendingFragmentSend pending in due)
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

                pending.Attempts++;

                if (pending.Attempts > FRAGMENT_SEND_MAX_ATTEMPTS)
                {
                    Logger.Log($"Peersu!: queued fragment send exceeded {FRAGMENT_SEND_MAX_ATTEMPTS} attempts; dropping it.");
                    continue;
                }

                // exponential backoff capped at 250 ms — keeps retrying without flooding a saturated buffer.
                long backoffMs = Math.Min(25L << Math.Min(pending.Attempts - 1, 4), 250);
                pending.NextAttemptMs = Environment.TickCount64 + backoffMs;

                lock (sendQueueLock)
                    pendingFragmentSends.Add(pending);
            }
        }

        /// <summary>Drops every queued fragment frame (connection loss / session teardown).</summary>
        private void clearPendingFragmentSends()
        {
            lock (sendQueueLock)
            {
                if (pendingFragmentSends.Count > 0)
                    Logger.Log($"Peersu!: dropping {pendingFragmentSends.Count} queued fragment frame(s) (connection closed).");

                pendingFragmentSends.Clear();
            }
        }

        /// <summary>
        /// Drops every queued outbound fragment frame carrying the given original message type (e.g. a
        /// superseded preview-audio transfer, 0x16). Called when a beatmap change invalidates an
        /// in-flight asset stream, so stale frames stop occupying the paced send queue.
        /// </summary>
        public void DiscardPendingFragmentSends(byte originalType)
        {
            int discarded = 0;

            lock (sendQueueLock)
            {
                for (int i = pendingFragmentSends.Count - 1; i >= 0; i--)
                {
                    byte[] packet = pendingFragmentSends[i].Packet;

                    if (packet != null && packet.Length > 13 && packet[13] == originalType)
                    {
                        pendingFragmentSends.RemoveAt(i);
                        discarded++;
                    }
                }
            }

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
        /// Whether this is a client mirroring a connected host — i.e. a co-op session is active and we are
        /// not the host. While true, local song-select input (carousel navigation/selection, start attempts,
        /// mod toggles, filters, role switch) is silently ignored and the host's synced state drives the
        /// screen instead (GOALS.md Part 4).
        /// </summary>
        public bool IsClientInputLocked => IsCoopSessionActive && !IsHost;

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
        /// Sets the sync bias mode and pushes it reliably to the peer. Host-only: clients mirror the
        /// host's setting through the built-in <see cref="CoopProtocol.MSG_SYNC_BIAS"/> message and
        /// must not change it themselves. No-op while not host or not connected.
        /// </summary>
        public void SetSyncBias(CoopSyncBias bias)
        {
            if (disposed || !isHost || !IsCoopSessionActive)
                return;

            SyncBias.Value = bias;
            SendMessage(CoopProtocol.SyncBiasPayload(bias), SendType.Reliable);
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
        /// Hands co-op host authority to the connected peer without dropping the relay connection
        /// (MSG_HOST_TRANSFER, reliable). Song-select authority, ready-handshake initiation and the
        /// Aim role move to the peer (deterministic host = Aim); the former host becomes a client.
        /// Only valid while hosting an active session.
        /// </summary>
        /// <returns>
        /// True if the transfer packet was handed to the transport; false otherwise (the local host
        /// state is left untouched on failure).
        /// </returns>
        public bool TransferHost()
        {
            if (disposed || !isHost || !IsCoopSessionActive)
                return false;

            if (!SendMessage(CoopProtocol.HostTransferPayload(), SendType.Reliable))
            {
                Logger.Log("Peersu!: host transfer failed — could not send the transfer packet. Staying as host.");
                return false;
            }

            setIsHost(false);
            assignDeterministicRoles();
            HostChanged?.Invoke();

            Logger.Log("Peersu!: host authority transferred to the peer; local role reassigned (host = Aim).");
            return true;
        }

        /// <summary>
        /// Deterministically assigns roles the moment a peer connection becomes active: the host takes
        /// Aim and the joining client takes Tap, so both switches start as inverse mirrors without any
        /// handshake packet (both sides compute the same result independently). Runs on the update thread
        /// before <see cref="PeerConnected"/> fires; re-run after a mid-session host transfer (MSG_HOST_TRANSFER).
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

                    // Part 4 (Run 2): never reset explicitly chosen roles on connect. The host keeps
                    // its current role and re-broadcasts it (reliable) so the client mirrors it; the
                    // client keeps its mirrored role — the host's broadcast corrects it — and only the
                    // very first connect (no role ever exchanged) falls back to the deterministic
                    // defaults (host = Aim, client = Tap).
                    if (isHost)
                    {
                        if (rolesExplicitlySet)
                            SendMessage(CoopProtocol.RoleChangePayload(LocalRole.Value), SendType.Reliable);
                    }
                    else if (!rolesExplicitlySet)
                    {
                        assignDeterministicRoles();
                    }

                    resetRttState();

                    // the host pushes the current sync bias so the peer mirrors it before gameplay starts.
                    if (isHost)
                        SendMessage(CoopProtocol.SyncBiasPayload(SyncBias.Value), SendType.Reliable);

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
                        State.Value = hasLobby ? SteamSessionState.Hosting : SteamSessionState.Idle;
                        PeerDisconnected?.Invoke();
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
        /// Applies the built-in protocol messages (host transfer, role swap, sync bias, ping/pong) and
        /// delivers the remaining payload to <see cref="MessageReceived"/>. Shared by the relay and
        /// loopback entry points (previously duplicated) so both transports behave identically.
        /// </summary>
        private void DispatchBuiltInMessage(byte[] buffer)
        {
            if (disposed || buffer == null || buffer.Length == 0)
                return;

            if (CoopProtocol.TryParseHostTransfer(buffer))
            {
                // host authority transferred in: take over, reassign the deterministic roles
                // (new host = Aim) and let UI / song-select sync react via HostChanged.
                setIsHost(true);
                assignDeterministicRoles();
                HostChanged?.Invoke();
            }

            if (CoopProtocol.TryParseRoleChange(buffer, out CoopRole peerRole))
            {
                PeerRole.Value = peerRole;
                LocalRole.Value = CoopProtocol.Opposite(peerRole);
                rolesExplicitlySet = true;
            }

            // built-in Part 5 protocol messages (handled here, not dispatched to consumers):
            if (CoopProtocol.TryParseSyncBias(buffer, out CoopSyncBias receivedBias) && !isHost)
            {
                // Part 4 (Run 2): a locked/disabled UI subscriber on SyncBias.ValueChanged used to
                // throw here and kill the relay receive pump; never let the mirror fail the pump.
                try
                {
                    SyncBias.Value = receivedBias;
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: failed to mirror the host's sync bias ({ex.Message}).");
                }

                return;
            }

            if (CoopProtocol.TryParsePing(buffer, out long pingTimestampMs))
            {
                SendMessage(CoopProtocol.PongPayload(pingTimestampMs), SendType.NoDelay);
                return;
            }

            if (CoopProtocol.TryParsePong(buffer, out long pongTimestampMs))
            {
                updateRttFromPong(pongTimestampMs);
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
                    SendMessage(CoopProtocol.PingPayload(nowMs), SendType.NoDelay);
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

            // the host pushes the current sync bias so the peer mirrors it before gameplay starts.
            if (isHost)
                SendMessage(CoopProtocol.SyncBiasPayload(SyncBias.Value), SendType.Reliable);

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
            State.Value = isHost ? SteamSessionState.Hosting : SteamSessionState.Idle;
            PeerDisconnected?.Invoke();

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

        private bool IsCurrentLobby(Lobby lobby) =>
            hasLobby && lobby.Id.Value == currentLobby.Id.Value;

        private void LeaveCore()
        {
            expectingJoin = false;
            setIsHost(false);

            // a fresh session starts from the default bias with no stale RTT sample.
            SyncBias.Value = CoopSyncBias.AimBias;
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

    /// <summary>
    /// Session-level protocol messages. Other message families live in their feature files;
    /// all parts merge into this single static class.
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Logical host-authority transfer: 1 byte, reliable (SendType.NoNagle). The relay connection
        /// and lobby stay alive; only the co-op host role swaps. The receiver becomes host and both
        /// peers reassign the deterministic roles (host = Aim).
        /// </summary>
        public const byte MSG_HOST_TRANSFER = 0x0F;

        public static byte[] HostTransferPayload() => new[] { MSG_HOST_TRANSFER };

        public static bool TryParseHostTransfer(byte[] data) =>
            data != null && data.Length == 1 && data[0] == MSG_HOST_TRANSFER;
    }
}