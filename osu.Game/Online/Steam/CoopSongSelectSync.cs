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

        /// <summary>
        /// In-flight chunked viewport snapshots awaiting reassembly, keyed by the snapshot's monotonic
        /// sequence id. Bounded so a lost final chunk can never leak buffers.
        /// </summary>
        private readonly Dictionary<long, ViewportChunkBuffer> viewportChunkBuffers = new Dictionary<long, ViewportChunkBuffer>();

        /// <summary>Maximum number of partially-received chunked snapshots kept at once.</summary>
        private const int MAX_VIEWPORT_CHUNK_BUFFERS = 4;

        /// <summary>Partial state of one chunked viewport snapshot (GOALS.md Run 6 Part 2).</summary>
        private class ViewportChunkBuffer
        {
            public readonly ushort ChunkCount;
            public readonly byte[][] Chunks;
            public int Received;

            public ViewportChunkBuffer(ushort chunkCount)
            {
                ChunkCount = chunkCount;
                Chunks = new byte[chunkCount][];
            }
        }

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

            var payload = CoopProtocol.ViewportPayload(viewport);

            // GOALS.md Run 6 Part 2: large snapshots overflow the relay's send-buffer budget and get
            // rejected with Steamworks' Result.LimitExceeded, so payloads above the chunk cap are
            // split into ≤12 KB envelopes (MSG_VIEWPORT_CHUNK) that the peer reassembles. Small
            // snapshots still travel as a single 0x0D packet.
            if (payload.Length <= CoopProtocol.VIEWPORT_CHUNK_MAX_BYTES)
                return session.SendMessage(payload);

            int chunkCount = CoopProtocol.ViewportChunkCount(payload);

            for (ushort i = 0; i < chunkCount; i++)
            {
                if (!session.SendMessage(CoopProtocol.ViewportChunkEnvelope(payload, i, (ushort)chunkCount)))
                    return false;
            }

            return true;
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
        /// installed-library manifest so each side's "Installed" badges reflect the new arrangement, and
        /// discard the cached viewport seed (GOALS.md Run 7 Part 3).
        /// </summary>
        /// <remarks>
        /// The new host restarts its viewport sequence counter with its own numbering, so the stale-order
        /// guard (<c>sequenceId &lt;= LatestViewport.SequenceId</c>) would reject every snapshot from the
        /// new host — and a demoted peer seeding its fresh mirror from the old host's cached viewport
        /// would render the previous host's cards at a stale scroll offset (the "bunched/overlapping
        /// cards, scroll locked until a map is clicked" bug). Clearing the seed here (this handler is
        /// subscribed at game start, before any song-select screen) guarantees the first snapshot from
        /// the new host is always accepted.
        /// </remarks>
        private void onHostTransfer()
        {
            if (disposed)
                return;

            LatestViewport = null;
            viewportChunkBuffers.Clear();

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

            if (CoopProtocol.TryParseViewportChunkHeader(data, out long chunkSeq, out ushort chunkIndex) is ushort chunkCount)
            {
                ProcessViewportChunk(data, chunkSeq, chunkIndex, chunkCount);
            }
            else if (CoopProtocol.TryParseSongSelectState(data, out CoopSongSelectState state))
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

        /// <summary>
        /// Reassembles a chunked viewport snapshot (GOALS.md Run 6 Part 2). Chunks are buffered per
        /// snapshot sequence id; once every chunk of a snapshot has arrived the reassembled payload is
        /// processed exactly like a single-packet viewport snapshot. Stale snapshots are dropped and
        /// the buffer set is bounded so lost chunks can never leak memory.
        /// </summary>
        private void ProcessViewportChunk(byte[] data, long sequenceId, ushort chunkIndex, ushort chunkCount)
        {
            if (LatestViewport != null && sequenceId <= LatestViewport.SequenceId)
                return;

            if (!viewportChunkBuffers.TryGetValue(sequenceId, out ViewportChunkBuffer buffer))
            {
                if (viewportChunkBuffers.Count >= MAX_VIEWPORT_CHUNK_BUFFERS)
                    viewportChunkBuffers.Remove(viewportChunkBuffers.Keys.Min());

                buffer = new ViewportChunkBuffer(chunkCount);
                viewportChunkBuffers[sequenceId] = buffer;
            }

            if (buffer.Chunks[chunkIndex] != null)
                return; // duplicate chunk

            buffer.Chunks[chunkIndex] = CoopProtocol.ViewportChunkPayload(data);
            buffer.Received++;

            if (buffer.Received < buffer.ChunkCount)
                return;

            // all chunks arrived — reassemble and process as a normal viewport snapshot.
            viewportChunkBuffers.Remove(sequenceId);

            var payload = new byte[buffer.Chunks.Sum(c => c.Length)];
            int offset = 0;

            foreach (byte[] chunk in buffer.Chunks)
            {
                Array.Copy(chunk, 0, payload, offset, chunk.Length);
                offset += chunk.Length;
            }

            if (!CoopProtocol.TryParseViewport(payload, out CoopSongSelectViewport viewport))
                return;

            LatestViewport = viewport;
            PeerViewportReceived?.Invoke(viewport);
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