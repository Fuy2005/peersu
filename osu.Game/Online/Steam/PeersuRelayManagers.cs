// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using Steamworks;
using Steamworks.Data;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Relay socket manager used by the <b>hosting</b> player. Steam instantiates this type itself
    /// (parameterless constructor required) when <see cref="SteamNetworkingSockets.CreateRelaySocket{T}"/> is called,
    /// so the active session is located through <see cref="SteamP2PSession.Current"/>.
    /// </summary>
    public class PeersuHostRelaySocketManager : SocketManager
    {
        public override void OnConnected(Connection connection, ConnectionInfo info)
        {
            // the base implementation registers the connection with the socket's receive poll group
            // (SteamNetworkingSockets.Internal.SetConnectionPollGroup) — without it, Receive() never
            // delivers anything. Connection state itself is tracked globally by SteamP2PSession via
            // OnConnectionStatusChanged; nothing else is needed here.
            base.OnConnected(connection, info);
        }

        public override void OnDisconnected(Connection connection, ConnectionInfo info)
        {
            // the base implementation closes the connection locally, freeing its poll-group slot.
            base.OnDisconnected(connection, info);
        }

        public override void OnMessage(Connection connection, NetIdentity from, IntPtr data, int size, long sentTime, long endTime, int channel)
            => SteamP2PSession.Current?.HandleRelayMessage(data, size);
    }

    /// <summary>
    /// Relay connection manager used by the <b>joining</b> player. Steam instantiates this type itself
    /// (parameterless constructor required) when <see cref="SteamNetworkingSockets.ConnectRelay{T}"/> is called.
    /// </summary>
    public class PeersuClientRelayConnectionManager : ConnectionManager
    {
        public override void OnConnected(ConnectionInfo info)
        {
            // The base implementation flips Connected=true / Connecting=false. SteamP2PSession.PumpMessages
            // only drains the relay (calls Receive()) while Connected is true, so skipping base here left the
            // client unable to receive ANYTHING — song-select sync, installed-manifest, and gameplay-start
            // messages all arrived at the socket but were never read off it.
            base.OnConnected(info);
        }

        public override void OnDisconnected(ConnectionInfo info)
        {
            // Base resets Connected=false so PumpMessages stops draining a closed connection.
            base.OnDisconnected(info);
        }

        public override void OnMessage(IntPtr data, int size, long sendTime, long endTime, int channel)
            => SteamP2PSession.Current?.HandleRelayMessage(data, size);
    }
}