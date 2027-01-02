// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Direct LAN TCP transport with <c>NoDelay = true</c> (Nagle disabled) for low-latency local
    /// co-op sessions without routing through Steam Datagram Relay. Uses the same 4-byte length-prefixed
    /// message framing and callback contract as <see cref="PeersuLoopbackChannel"/>.
    /// <para>
    /// All callbacks (<see cref="OnConnected"/>, <see cref="OnMessage"/>, <see cref="OnDisconnected"/>,
    /// <see cref="OnConnectFailed"/>) fire on the worker thread; callers must marshal onto the update thread.
    /// </para>
    /// </summary>
    internal sealed class PeersuLanChannel : IDisposable
    {
        public const int DEFAULT_PORT = SteamP2PSession.RELAY_PORT;

        private const int max_message_size = 4 * 1024 * 1024;
        private const int connect_timeout_ms = 5000;

        public event Action OnConnected;
        public event Action<byte[]> OnMessage;
        public event Action OnDisconnected;
        public event Action<string> OnConnectFailed;

        private readonly TcpListener listener;
        private readonly IPAddress connectAddress;
        private readonly int connectPort;

        private TcpClient tcpClient;
        private volatile NetworkStream stream;
        private Thread workerThread;
        private readonly object writeLock = new object();
        private volatile bool disposed;
        private volatile bool connected;

        public int Port { get; }
        public bool IsConnected => connected;

        private PeersuLanChannel(TcpListener listener, IPAddress connectAddress, int connectPort)
        {
            this.listener = listener;
            this.connectAddress = connectAddress;
            this.connectPort = connectPort;
            Port = listener != null ? ((IPEndPoint)listener.LocalEndpoint).Port : connectPort;
        }

        public static PeersuLanChannel CreateHost(int port = DEFAULT_PORT)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();

            var channel = new PeersuLanChannel(listener, null, 0);
            channel.StartWorker();
            return channel;
        }

        public static PeersuLanChannel CreateClient(IPAddress address, int port = DEFAULT_PORT)
        {
            var channel = new PeersuLanChannel(null, address, port);
            channel.StartWorker();
            return channel;
        }

        /// <summary>
        /// Parses an IP address with optional <c>:port</c> (defaults to <see cref="DEFAULT_PORT"/>).
        /// </summary>
        public static bool TryParseEndpoint(string input, out IPAddress address, out int port)
        {
            address = null;
            port = DEFAULT_PORT;

            string trimmed = input?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
                return false;

            if (IPAddress.TryParse(trimmed, out var bareAddress))
            {
                address = bareAddress;
                return true;
            }

            int lastColon = trimmed.LastIndexOf(':');
            if (lastColon <= 0 || lastColon == trimmed.Length - 1)
                return false;

            string hostPart = trimmed.Substring(0, lastColon).Trim('[', ']');
            string portPart = trimmed.Substring(lastColon + 1);

            if (!IPAddress.TryParse(hostPart, out var parsedAddress))
                return false;

            if (!int.TryParse(portPart, out int parsedPort) || parsedPort <= 0 || parsedPort > 65535)
                return false;

            address = parsedAddress;
            port = parsedPort;
            return true;
        }

        /// <summary>
        /// Returns the best local IPv4 address for LAN play, preferring active physical Ethernet/Wi-Fi
        /// private addresses (RFC 1918), then link-local (<c>169.254.x.x</c>) for direct PC-to-PC cables.
        /// </summary>
        public static string GetLocalLanIPAddress()
        {
            var candidates = new List<(IPAddress Address, int Score)>();

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                        continue;

                    bool isVirtual = ni.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                     || ni.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                                     || ni.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                                     || ni.Description.Contains("Docker", StringComparison.OrdinalIgnoreCase)
                                     || ni.Description.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                                     || ni.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase);

                    var props = ni.GetIPProperties();
                    bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !EqualityComparer<IPAddress>.Default.Equals(g.Address, IPAddress.Any));

                    foreach (var unicast in props.UnicastAddresses)
                    {
                        var addr = unicast.Address;
                        if (addr.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr))
                            continue;

                        byte[] b = addr.GetAddressBytes();
                        bool isPrivate = b[0] == 10
                                         || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                                         || (b[0] == 192 && b[1] == 168);
                        bool isLinkLocal = b[0] == 169 && b[1] == 254;

                        int score = 0;
                        if (isPrivate) score += 100;
                        else if (isLinkLocal) score += 40;
                        if (hasGateway) score += 30;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 15;
                        else if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 10;
                        if (isVirtual) score -= 50;

                        candidates.Add((addr, score));
                    }
                }
            }
            catch (Exception)
            {
            }

            if (candidates.Count > 0)
                return candidates.OrderByDescending(c => c.Score).First().Address.ToString();

            return IPAddress.Loopback.ToString();
        }

        private void StartWorker()
        {
            workerThread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"Peersu LAN ({(listener != null ? "host" : "client")}:{Port})"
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
                    var client = new TcpClient();
                    var connectTask = client.ConnectAsync(connectAddress, connectPort);

                    if (!connectTask.Wait(connect_timeout_ms))
                    {
                        client.Dispose();
                        if (!disposed)
                            OnConnectFailed?.Invoke($"Timed out connecting to {connectAddress}:{connectPort}.");
                        return;
                    }

                    if (connectTask.IsFaulted)
                    {
                        client.Dispose();
                        if (!disposed)
                            OnConnectFailed?.Invoke(connectTask.Exception?.GetBaseException().Message ?? "Connection failed.");
                        return;
                    }

                    tcpClient = client;
                }

                if (disposed || tcpClient == null)
                    return;

                tcpClient.NoDelay = true;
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
            catch (Exception ex)
            {
                if (!connected && listener == null && !disposed)
                    OnConnectFailed?.Invoke(ex.GetBaseException().Message);
            }
            finally
            {
                Cleanup();

                if (connected && !disposed)
                    OnDisconnected?.Invoke();
            }
        }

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

            stream = null;
            tcpClient = null;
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
