// Copyright (c) ppy Pty Ltd. See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Bindables;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Streams the host's Song Select selection to the client and exchanges locally-installed library
    /// manifests so both peers know which maps the other already owns.
    /// All events fire on the update thread (inherited from <see cref="SteamP2PSession"/>).
    /// </summary>
    public class CoopSongSelectSync : IDisposable
    {
        /// <summary>The most recently received song-select selection (host pushes, client receives).</summary>
        public readonly Bindable<CoopSongSelectState> State = new Bindable<CoopSongSelectState>(new CoopSongSelectState());

        /// <summary>Online beatmap set IDs the peer has installed locally (host's view of the client's library and vice versa).</summary>
        public readonly Bindable<HashSet<int>> PeerInstalledSetIds = new Bindable<HashSet<int>>(new HashSet<int>());

        /// <summary>The most recent song-select viewport snapshot received from the host (client side).</summary>
        public CoopSongSelectViewport LatestViewport { get; private set; }

        /// <summary>Raised on the update thread when a new song-select selection arrives from the peer.</summary>
        public event Action<CoopSongSelectState> PeerStateChanged;

        /// <summary>Raised on the update thread when a new song-select viewport snapshot arrives from the host.</summary>
        public event Action<CoopSongSelectViewport> PeerViewportReceived;

        /// <summary>Raised on the update thread when the peer's installed-library manifest arrives or is cleared.</summary>
        public event Action PeerInstalledMapsChanged;

        private readonly SteamP2PSession session;
        private List<CoopInstalledMap> localInstalledMaps = new List<CoopInstalledMap>();
        private bool disposed;

        /// <summary>How many times a send is retried when the relay rejects it (handshake still settling).</summary>
        private const int SEND_RETRY_COUNT = 3;

        /// <summary>Delay between send retries, in milliseconds.</summary>
        private const double SEND_RETRY_DELAY_MS = 500;

        public CoopSongSelectSync(SteamP2PSession session)
        {
            ArgumentNullException.ThrowIfNull(session);

            this.session = session;

            session.MessageReceived += ProcessIncomingMessage;
            session.PeerConnected += onPeerConnected;
            session.PeerDisconnected += onPeerDisconnected;
            session.HostChanged += onHostTransfer;
        }

        /// <summary>Whether the peer already owns the beatmap set with the given online ID.</summary>
        public bool IsPeerInstalled(int beatmapSetOnlineId) =>
            beatmapSetOnlineId > 0 && PeerInstalledSetIds.Value.Contains(beatmapSetOnlineId);

        /// <summary>
        /// Host side: push the current local selection to the peer. No-op (returns false) when there is
        /// no active relay connection.
        /// </summary>
        public bool PushLocalState(CoopSongSelectState state)
        {
            if (disposed || state == null)
                return false;

            return session.SendMessage(CoopProtocol.SongSelectStatePayload(state));
        }

        /// <summary>
        /// Host side: push a song-select viewport snapshot to the client. No-op (returns false) when there is
        /// no active relay connection.
        /// </summary>
        public bool PushViewport(CoopSongSelectViewport viewport)
        {
            if (disposed || viewport == null)
                return false;

            return session.SendMessage(CoopProtocol.ViewportPayload(viewport));
        }

        /// <summary>
        /// Host side: push the current local selection to the peer, retrying a few times when the relay
        /// rejects the send (the connection handshake may still be settling right after a peer connects).
        /// </summary>
        public void PushLocalStateWithRetry(CoopSongSelectState state)
        {
            if (disposed || state == null)
                return;

            pushStateWithRetry(state, 0);
        }

        private void pushStateWithRetry(CoopSongSelectState state, int attempt)
        {
            if (disposed || session.State.Value != SteamSessionState.Connected)
                return;

            if (!PushLocalState(state) && attempt < SEND_RETRY_COUNT)
                session.ScheduleDelayed(() => pushStateWithRetry(state, attempt + 1), SEND_RETRY_DELAY_MS);
        }

        /// <summary>
        /// Declares the locally installed library. The manifest is sent immediately when a peer is connected
        /// and re-sent automatically whenever a peer connects (with retries — the relay can reject sends
        /// while the connection handshake is still settling).
        /// </summary>
        public void SetLocalLibrary(IEnumerable<CoopInstalledMap> maps)
        {
            if (disposed)
                return;

            localInstalledMaps = (maps ?? Enumerable.Empty<CoopInstalledMap>()).ToList();

            if (session.State.Value == SteamSessionState.Connected)
                sendManifestWithRetry(0);
        }

        private void sendManifestWithRetry(int attempt)
        {
            if (disposed || session.State.Value != SteamSessionState.Connected)
                return;

            if (!session.SendMessage(CoopProtocol.InstalledManifestPayload(localInstalledMaps)) && attempt < SEND_RETRY_COUNT)
                session.ScheduleDelayed(() => sendManifestWithRetry(attempt + 1), SEND_RETRY_DELAY_MS);
        }

        private void onPeerConnected()
        {
            if (disposed)
                return;

            // both peers advertise their library on connect so Song Select can badge installed maps.
            if (localInstalledMaps.Count > 0)
                sendManifestWithRetry(0);
        }

        private void onPeerDisconnected()
        {
            if (disposed)
                return;

            PeerInstalledSetIds.Value = new HashSet<int>();
            PeerInstalledMapsChanged?.Invoke();
        }

        /// <summary>
        /// Host transfer (MSG_HOST_TRANSFER): both peers' host/client roles just swapped. Re-send the
        /// installed-library manifest so each side's "Installed" badges reflect the new arrangement.
        /// </summary>
        private void onHostTransfer()
        {
            if (disposed)
                return;

            if (localInstalledMaps.Count > 0)
                sendManifestWithRetry(0);
        }

        /// <summary>
        /// Processes a raw relay message from the peer: song-select state updates <see cref="State"/> and
        /// raises <see cref="PeerStateChanged"/>; an installed-library manifest updates <see cref="PeerInstalledSetIds"/>.
        /// Public so headless tests can simulate peer messages without a live Steam connection.
        /// </summary>
        public void ProcessIncomingMessage(byte[] data)
        {
            if (disposed)
                return;

            if (CoopProtocol.TryParseSongSelectState(data, out CoopSongSelectState state))
            {
                State.Value = state;
                PeerStateChanged?.Invoke(state);
            }
            else if (CoopProtocol.TryParseInstalledManifest(data, out List<CoopInstalledMap> maps))
            {
                PeerInstalledSetIds.Value = maps.Where(m => m.OnlineID > 0).Select(m => m.OnlineID).ToHashSet();
                PeerInstalledMapsChanged?.Invoke();
            }
            else if (CoopProtocol.TryParseViewport(data, out CoopSongSelectViewport viewport))
            {
                // Discard stale or out-of-order snapshots: the sequence id is monotonic on the host, so
                // anything older than the latest accepted one must not overwrite newer state.
                if (LatestViewport != null && viewport.SequenceId <= LatestViewport.SequenceId)
                    return;

                LatestViewport = viewport;
                PeerViewportReceived?.Invoke(viewport);
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;

            session.MessageReceived -= ProcessIncomingMessage;
            session.PeerConnected -= onPeerConnected;
            session.PeerDisconnected -= onPeerDisconnected;
            session.HostChanged -= onHostTransfer;
        }
    }
}