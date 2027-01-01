// Copyright (c) pili.ppy.ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Single-machine loopback transport used by the Peersu! live autotest (enabled via the
    /// <c>PEERSU_LOOPBACK=1</c> environment variable). It mirrors the semantics of the Steam Datagram
    /// Relay path (one connected peer, unordered unreliable-style message delivery via length-prefixed
    /// payloads) over a localhost TCP connection, so the full co-op protocol can be exercised end-to-end
    /// without a second Steam account: Steam refuses relay connections whose target identity is the
    /// caller's own, and the autotest runs both peers under one account.
    /// <para>
    /// All callbacks (<see cref="OnConnected"/>, <see cref="OnMessage"/>, <see cref="OnDisconnected"/>) are
    /// invoked on the internal worker thread; callers are responsible for marshalling onto the update
    /// thread (see <see cref="SteamP2PSession"/>).
    /// </para>
    /// </summary>
    internal sealed class PeersuLoopbackChannel : IDisposable
    {
        /// <summary>Upper bound for a single received message; guards against a corrupted length prefix allocating huge buffers.</summary>
        private const int max_message_size = 4 * 1024 * 1024;

        /// <summary>Client-side connect retry budget (the host may not have its listener up yet).</summary>
        private const int connect_attempt_count = 50;

        private const int connect_retry_delay_ms = 200;

        /// <summary>Fired once the peer connection is established (worker thread).</summary>
        public event Action OnConnected;

        /// <summary>Fired with each complete message received from the peer (worker thread).</summary>
        public event Action<byte[]> OnMessage;

        /// <summary>Fired once when the peer connection ends, after a successful connect (worker thread).</summary>
        public event Action OnDisconnected;

        private readonly TcpListener listener;
        private readonly int connectPort;

        private TcpClient tcpClient;
        private volatile NetworkStream stream;
        private Thread workerThread;
        private readonly object writeLock = new object();
        private volatile bool disposed;

        /// <summary>
        /// Set once the peer connection is established, before <see cref="OnConnected"/> fires. A
        /// subscriber that attaches after the event was raised (the worker can connect before
        /// <see cref="CreateClient"/> returns) can still detect the connection through this flag.
        /// </summary>
        private volatile bool connected;

        /// <summary>
        /// The TCP port in use: the bound listener port for hosts (pass <c>0</c> to pick an ephemeral port),
        /// or the target port for clients. Available immediately after construction.
        /// </summary>
        public int Port { get; }

        /// <summary>
        /// Whether the peer connection is established. Set before <see cref="OnConnected"/> is raised,
        /// so a subscriber that attaches after the event can still detect the connection (recovery hook
        /// for the worker-connects-before-subscribe race in <see cref="CreateClient"/>).
        /// </summary>
        public bool IsConnected => connected;

        private PeersuLoopbackChannel(TcpListener listener, int connectPort)
        {
            this.listener = listener;
            this.connectPort = connectPort;
            Port = listener != null ? ((IPEndPoint)listener.LocalEndpoint).Port : connectPort;
        }

        /// <summary>
        /// Creates the listening (host) end on <paramref name="port"/> (0 = ephemeral) and starts accepting
        /// the single peer on a background thread. Throws if the listener cannot be bound.
        /// </summary>
        public static PeersuLoopbackChannel CreateHost(int port)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var channel = new PeersuLoopbackChannel(listener, 0);
            channel.StartWorker();
            return channel;
        }

        /// <summary>
        /// Creates the connecting (client) end toward <paramref name="port"/>; the connection (with retries)
        /// is established on a background thread.
        /// </summary>
        public static PeersuLoopbackChannel CreateClient(int port)
        {
            var channel = new PeersuLoopbackChannel(null, port);
            channel.StartWorker();
            return channel;
        }

        private void StartWorker()
        {
            workerThread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"Peersu loopback ({(listener != null ? "host" : "client")}:{Port})"
            };
            workerThread.Start();
        }

        private void Run()
        {
            try
            {
                if (listener != null)
                {
                    tcpClient = listener.AcceptTcpClient();
                }
                else
                {
                    for (int attempt = 0; attempt < connect_attempt_count && !disposed; attempt++)
                    {
                        try
                        {
                            var client = new TcpClient();
                            client.Connect(IPAddress.Loopback, connectPort);
                            tcpClient = client;
                            break;
                        }
                        catch (SocketException)
                        {
                            Thread.Sleep(connect_retry_delay_ms);
                        }
                    }
                }

                if (disposed || tcpClient == null)
                    return;

                stream = tcpClient.GetStream();
                connected = true;
                OnConnected?.Invoke();

                var lengthBuffer = new byte[4];

                while (!disposed)
                {
                    if (!ReadFully(lengthBuffer))
                        break;

                    int length = BitConverter.ToInt32(lengthBuffer, 0);
                    if (length <= 0 || length > max_message_size)
                        break;

                    var payload = new byte[length];
                    if (!ReadFully(payload))
                        break;

                    OnMessage?.Invoke(payload);
                }
            }
            catch (Exception)
            {
                // peer dropped or socket error — reported through OnDisconnected below.
            }
            finally
            {
                Cleanup();

                if (connected && !disposed)
                    OnDisconnected?.Invoke();
            }
        }

        /// <summary>
        /// Sends one length-prefixed message to the peer. Returns false when not connected, disposed, or the
        /// write failed (the peer connection is then considered broken by the read loop).
        /// </summary>
        public bool Send(byte[] data)
        {
            if (disposed || data == null || data.Length == 0)
                return false;

            var currentStream = stream;
            if (currentStream == null)
                return false;

            try
            {
                lock (writeLock)
                {
                    var lengthBytes = BitConverter.GetBytes(data.Length);
                    currentStream.Write(lengthBytes, 0, lengthBytes.Length);
                    currentStream.Write(data, 0, data.Length);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool ReadFully(byte[] buffer)
        {
            var currentStream = stream;
            if (currentStream == null)
                return false;

            int offset = 0;

            while (offset < buffer.Length)
            {
                int read;

                try
                {
                    read = currentStream.Read(buffer, offset, buffer.Length - offset);
                }
                catch (Exception)
                {
                    return false;
                }

                if (read <= 0)
                    return false;

                offset += read;
            }

            return true;
        }

        private void Cleanup()
        {
            try
            {
                stream?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                tcpClient?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                listener?.Stop();
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            Cleanup();
        }
    }
}