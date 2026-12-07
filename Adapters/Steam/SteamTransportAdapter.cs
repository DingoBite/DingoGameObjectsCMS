using System;
using System.Collections.Generic;
using System.Globalization;

namespace DingoGameObjectsCMS.Transport.Steam
{
    public class SteamTransportAdapter : IRuntimeTransport
    {
        public const ushort DEFAULT_VIRTUAL_PORT = 23;
        public const int RELIABLE_PAYLOAD_BYTES = 1100;
        public const int UNRELIABLE_PAYLOAD_BYTES = 1150;
        private const int MAX_CONNECTIONS = 64;

        private readonly ISteamTransportPlatform _platform;
        private readonly Func<ulong, bool> _isLobbyPeer;
        private readonly bool _relayOnly;
        private readonly Dictionary<uint, SteamTransportConnection> _byNative = new();
        private readonly Dictionary<RuntimeTransportConnection, SteamTransportConnection> _connections = new();
        private readonly List<SteamTransportConnection> _pollConnections = new();
        private readonly List<SteamTransportNativeMessage> _messages = new();
        private uint _listener;
        private uint _pollGroup;
        private ulong _localIdentity;
        private ulong _life;
        private ulong _nextConnection;
        private bool _polling;
        private bool _disposed;

        public long SentMessages { get; private set; }
        public long SentBytes { get; private set; }
        public long ReceivedMessages { get; private set; }
        public long ReceivedBytes { get; private set; }
        public long BackpressureCount { get; private set; }

        public event Action<RuntimeTransportEvent> EventReceived;

        // The application owns Steam initialization and its SteamAPI.RunCallbacks pump.
        public SteamTransportAdapter(Func<ulong, bool> isLobbyPeer, bool relayOnly = false)
            : this(new SteamworksTransportPlatform(), isLobbyPeer, relayOnly)
        {
        }

        public SteamTransportAdapter(ISteamTransportPlatform platform, Func<ulong, bool> isLobbyPeer, bool relayOnly = false)
        {
            _platform = platform ?? throw new ArgumentNullException(nameof(platform));
            _isLobbyPeer = isLobbyPeer ?? throw new ArgumentNullException(nameof(isLobbyPeer));
            _relayOnly = relayOnly;
        }

        public bool TryListen(RuntimeTransportAddress address, out string error)
        {
            return TryStart(address, true, out error);
        }

        public bool TryConnect(RuntimeTransportAddress address, out string error)
        {
            return TryStart(address, false, out error);
        }

        public int GetMaxPayloadBytes(RuntimeTransportDelivery delivery)
        {
            return delivery == RuntimeTransportDelivery.ReliableOrdered ? RELIABLE_PAYLOAD_BYTES : UNRELIABLE_PAYLOAD_BYTES;
        }

        public RuntimeTransportSendResult Send(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
        {
            if (!_connections.TryGetValue(connection, out var peer) || !peer.Connected)
                return RuntimeTransportSendResult.Closed;
            if (payload.Count > GetMaxPayloadBytes(delivery))
                return RuntimeTransportSendResult.TooLarge;

            var result = _platform.Send(peer.Native, delivery, payload);
            switch (result)
            {
                case RuntimeTransportSendResult.Accepted:
                    SentMessages++;
                    SentBytes += payload.Count;
                    break;
                case RuntimeTransportSendResult.Backpressure:
                    BackpressureCount++;
                    break;
                case RuntimeTransportSendResult.Closed:
                    Retire(peer, "Steam transport closed while attempting to send.");
                    break;
            }

            return result;
        }

        public void Poll()
        {
            if (_pollGroup == 0 || _polling)
                return;

            var life = _life;
            _polling = true;
            try
            {
                _pollConnections.AddRange(_connections.Values);
                foreach (var peer in _pollConnections)
                {
                    if (_life != life)
                        break;
                    if (_connections.ContainsKey(peer.Connection))
                        CheckConnection(peer);
                }

                if (_life == life)
                    PollMessages(life);
            }
            finally
            {
                _pollConnections.Clear();
                _messages.Clear();
                _polling = false;
            }
        }

        public bool TryGetRouteStatus(RuntimeTransportConnection connection, out string status)
        {
            status = null;
            if (!_connections.TryGetValue(connection, out var peer) || !peer.Connected || !_platform.TryGetRouteStatus(peer.Native, out var details))
                return false;

            status = $"Steam peer={peer.Identity}, {details}";
            return true;
        }

        public void Disconnect(RuntimeTransportConnection connection)
        {
            if (_connections.TryGetValue(connection, out var peer))
                Retire(peer, "Steam connection closed by its owner.");
        }

        public void Stop()
        {
            if (_pollGroup == 0)
                return;

            var peers = new List<SteamTransportConnection>(_connections.Values);
            _byNative.Clear();
            _connections.Clear();
            try
            {
                foreach (var peer in peers)
                {
                    CloseOwnedConnection(peer);
                }
            }
            finally
            {
                ReleaseSocket();
            }

            foreach (var peer in peers)
            {
                PublishTerminal(peer, "Steam transport stopped.");
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                Stop();
            }
            finally
            {
                EventReceived = null;
            }
        }

        private bool TryStart(RuntimeTransportAddress address, bool listen, out string error)
        {
            if (_disposed || _pollGroup != 0)
            {
                error = "The Steam transport adapter is already running or disposed.";
                return false;
            }

            if (!ulong.TryParse(address.Host, NumberStyles.None, CultureInfo.InvariantCulture, out var identity) || identity == 0 || address.Port == 0 || address.Port >= 1000)
            {
                error = $"Invalid Steam transport address '{address}'. Expected a SteamID and a virtual port from 1 through 999.";
                return false;
            }

            uint native = 0;
            try
            {
                _localIdentity = _platform.LocalIdentity;
                if (_localIdentity == 0 || (listen ? identity != _localIdentity : identity == _localIdentity) || !_isLobbyPeer(identity))
                {
                    error = $"Steam peer {identity} is not valid for this active lobby and transport role.";
                    return false;
                }

                _pollGroup = _platform.CreatePollGroup();
                if (_pollGroup == 0)
                {
                    error = "Steam could not allocate a CMS poll group.";
                    return false;
                }

                var life = ++_life;
                if (listen)
                {
                    _listener = _platform.Listen(address.Port, _relayOnly, (listener, connection) =>
                    {
                        if (_life == life)
                            OnIncoming(listener, connection);
                    });
                    if (_listener == 0)
                    {
                        error = $"Steam could not listen on virtual port {address.Port}.";
                        ReleaseSocket();
                        return false;
                    }
                }
                else
                {
                    native = _platform.Connect(identity, address.Port, _relayOnly);
                    if (native == 0 || !TryTrack(native, identity))
                    {
                        error = $"Steam could not open a CMS connection to {address}.";
                        ReleaseFailedStart(native);
                        return false;
                    }
                }
            }
            catch (Exception exception)
            {
                ReleaseFailedStart(native);
                error = $"Steam transport could not start: {exception.Message}";
                return false;
            }

            SentMessages = 0;
            SentBytes = 0;
            ReceivedMessages = 0;
            ReceivedBytes = 0;
            BackpressureCount = 0;
            error = null;
            return true;
        }

        private void OnIncoming(uint listener, uint native)
        {
            if (_listener == 0 || listener != _listener || _byNative.ContainsKey(native))
                return;

            // Inspect the current native connection before acting on a queued callback.
            if (!_platform.TryGetConnection(native, out var state) || state.Listener != _listener || state.State != SteamTransportNativeState.Connecting)
                return;

            var identity = state.Identity;
            if (identity == 0 || identity == _localIdentity || !_isLobbyPeer(identity) || _connections.Count >= MAX_CONNECTIONS || !_platform.Accept(native) || !TryTrack(native, identity))
                _platform.Close(native);
        }

        private bool TryTrack(uint native, ulong identity)
        {
            var id = new RuntimeTransportConnection(this, ++_nextConnection, unchecked((int)native));
            if (!_platform.Assign(native, _pollGroup, id.Generation))
                return false;

            var peer = new SteamTransportConnection(native, id, identity);
            _byNative.Add(native, peer);
            _connections.Add(id, peer);
            return true;
        }

        private void CheckConnection(SteamTransportConnection peer)
        {
            if (!_platform.TryGetConnection(peer.Native, out var state) || state.Generation != peer.Connection.Generation)
            {
                Retire(peer, "Steam lost this CMS connection.");
                return;
            }

            if (state.State == SteamTransportNativeState.Closed)
            {
                Retire(peer, $"Steam disconnected: {state.CloseReason}");
                return;
            }

            if (!_isLobbyPeer(peer.Identity) || ((state.State == SteamTransportNativeState.Connected || state.Identity != 0) && state.Identity != peer.Identity))
            {
                Retire(peer, "The Steam peer no longer matches an active lobby member.");
                return;
            }

            if (!peer.Connected && state.State == SteamTransportNativeState.Connected)
            {
                peer.Connected = true;
                EventReceived?.Invoke(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Connected, peer.Connection, nativeIdentity: peer.Identity));
            }
        }

        private void PollMessages(ulong life)
        {
            _platform.Receive(_pollGroup, _messages, RELIABLE_PAYLOAD_BYTES, UNRELIABLE_PAYLOAD_BYTES);
            foreach (var message in _messages)
            {
                if (_life != life)
                    break;
                if (!_byNative.TryGetValue(message.Connection, out var peer) || !peer.Connected || message.Generation != peer.Connection.Generation)
                    continue;
                if (message.ReceivedBytes < 0 || message.ReceivedBytes > GetMaxPayloadBytes(message.Delivery) || message.ReceivedBytes != message.Payload.Count)
                {
                    Retire(peer, $"Steam received {message.ReceivedBytes} bytes outside the CMS {message.Delivery} message bounds.");
                    continue;
                }

                ReceivedMessages++;
                ReceivedBytes += message.ReceivedBytes;
                EventReceived?.Invoke(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Payload, peer.Connection, message.Delivery, message.Payload, peer.Identity));
            }
        }

        private void Retire(SteamTransportConnection peer, string reason)
        {
            _byNative.Remove(peer.Native);
            _connections.Remove(peer.Connection);
            CloseOwnedConnection(peer);
            PublishTerminal(peer, reason);
        }

        private void PublishTerminal(SteamTransportConnection peer, string reason)
        {
            var kind = peer.Connected ? RuntimeTransportEventKind.Disconnected : RuntimeTransportEventKind.ConnectFailed;
            EventReceived?.Invoke(new RuntimeTransportEvent(this, kind, peer.Connection, nativeIdentity: peer.Identity, reason: reason));
        }

        private void ReleaseSocket()
        {
            _life++;
            var listener = _listener;
            var pollGroup = _pollGroup;
            _localIdentity = 0;
            _listener = 0;
            _pollGroup = 0;
            try
            {
                if (listener != 0)
                    _platform.CloseListener(listener);
            }
            finally
            {
                if (pollGroup != 0)
                    _platform.DestroyPollGroup(pollGroup);
            }
        }

        private void ReleaseFailedStart(uint native)
        {
            try
            {
                if (native != 0)
                    _platform.Close(native);
            }
            finally
            {
                ReleaseSocket();
            }
        }

        private void CloseOwnedConnection(SteamTransportConnection peer)
        {
            if (_platform.TryGetConnection(peer.Native, out var state) && state.Generation == peer.Connection.Generation)
                _platform.Close(peer.Native);
        }
    }

    public class SteamTransportConnection
    {
        public readonly uint Native;
        public readonly RuntimeTransportConnection Connection;
        public readonly ulong Identity;
        public bool Connected;

        public SteamTransportConnection(uint native, RuntimeTransportConnection connection, ulong identity)
        {
            Native = native;
            Connection = connection;
            Identity = identity;
        }
    }
}
