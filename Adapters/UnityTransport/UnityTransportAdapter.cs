using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Networking.Transport;
using DisconnectReason = Unity.Networking.Transport.Error.DisconnectReason;
using StatusCode = Unity.Networking.Transport.Error.StatusCode;

namespace DingoGameObjectsCMS.Transport.UnityTransport
{
    public class UnityTransportAdapter : IRuntimeTransport
    {
        // A 1200-byte UDP datagram leaves room for IPv6 and UDP headers on a minimum-MTU path.
        // Reserve headroom inside the datagram for UTP connection and reliable pipeline headers.
        public const int RELIABLE_PAYLOAD_BYTES = 1100;
        public const int UNRELIABLE_PAYLOAD_BYTES = 1150;
        private const int MAX_DATAGRAM_BYTES = 1200;
        public const int CONNECT_RETRY_MS = 500;
        public const int CONNECT_ATTEMPTS = 6;
        public const int IDLE_TIMEOUT_MS = 5000;

        private readonly Dictionary<NetworkConnection, UdpTransportConnection> _byNative = new();
        private readonly Dictionary<RuntimeTransportConnection, UdpTransportConnection> _connections = new();
        private NetworkDriver _driver;
        private NetworkPipeline _reliable;
        private ulong _driverLife;
        private ulong _nextConnection;
        private bool _listening;
        private bool _polling;
        private bool _disposed;

        public string LocalEndpoint => _driver.IsCreated ? _driver.GetLocalEndpoint().ToString() : string.Empty;
        public ushort BoundPort => _driver.IsCreated ? _driver.GetLocalEndpoint().Port : (ushort)0;
        public long SentMessages { get; private set; }
        public long SentBytes { get; private set; }
        public long ReceivedMessages { get; private set; }
        public long ReceivedBytes { get; private set; }
        public long BackpressureCount { get; private set; }

        public event Action<RuntimeTransportEvent> EventReceived;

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

        public unsafe RuntimeTransportSendResult Send(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
        {
            if (!_connections.TryGetValue(connection, out var peer) || !peer.Connected)
                return RuntimeTransportSendResult.Closed;
            if (payload.Count > GetMaxPayloadBytes(delivery))
                return RuntimeTransportSendResult.TooLarge;

            var pipeline = delivery == RuntimeTransportDelivery.ReliableOrdered ? _reliable : NetworkPipeline.Null;
            var status = _driver.BeginSend(pipeline, peer.Native, out var writer, payload.Count);
            if (status != 0)
                return TranslateSendError(peer, status);

            if (payload.Count != 0)
            {
                fixed (byte* bytes = payload.Array)
                {
                    if (!writer.WriteBytesUnsafe(bytes + payload.Offset, payload.Count))
                    {
                        _driver.AbortSend(writer);
                        return RuntimeTransportSendResult.TooLarge;
                    }
                }
            }

            status = _driver.EndSend(writer);
            if (status < 0)
                return TranslateSendError(peer, status);

            SentMessages++;
            SentBytes += payload.Count;
            return RuntimeTransportSendResult.Accepted;
        }

        public void Poll()
        {
            if (!_driver.IsCreated || _polling)
                return;

            var life = _driverLife;
            _polling = true;
            try
            {
                _driver.ScheduleUpdate().Complete();
                while (_driverLife == life && _listening)
                {
                    var native = _driver.Accept();
                    if (!native.IsCreated)
                        break;

                    PublishConnected(Track(native));
                }

                while (_driverLife == life)
                {
                    var kind = _driver.PopEvent(out var native, out var reader, out var pipeline);
                    if (kind == NetworkEvent.Type.Empty)
                        break;
                    if (!_byNative.TryGetValue(native, out var peer))
                        continue;

                    switch (kind)
                    {
                        case NetworkEvent.Type.Connect:
                            PublishConnected(peer);
                            break;
                        case NetworkEvent.Type.Data:
                            PublishPayload(peer, pipeline, reader);
                            break;
                        case NetworkEvent.Type.Disconnect:
                            var reason = reader.Length == 0 ? "Unknown" : ((DisconnectReason)reader.ReadByte()).ToString();
                            Retire(peer, $"Unity Transport disconnected ({reason}).", false);
                            break;
                    }
                }
            }
            finally
            {
                _polling = false;
            }
        }

        public bool TryGetRemoteEndpoint(RuntimeTransportConnection connection, out string endpoint)
        {
            endpoint = null;
            if (!_connections.TryGetValue(connection, out var peer))
                return false;

            endpoint = _driver.GetRemoteEndpoint(peer.Native).ToString();
            return true;
        }

        public void Disconnect(RuntimeTransportConnection connection)
        {
            if (_connections.TryGetValue(connection, out var peer))
                Retire(peer, "Unity Transport connection closed by its owner.", true);
        }

        public void Stop()
        {
            if (!_driver.IsCreated)
                return;

            var peers = new List<UdpTransportConnection>(_connections.Values);
            _byNative.Clear();
            _connections.Clear();
            try
            {
                foreach (var peer in peers)
                {
                    _driver.Disconnect(peer.Native);
                }

                // Disconnect enters UTP's connection layer on the next update, not on a send-only flush.
                while (_driver.PopEvent(out _, out _, out _) != NetworkEvent.Type.Empty)
                {
                }

                _driver.ScheduleUpdate().Complete();
            }
            finally
            {
                ReleaseDriver();
            }

            foreach (var peer in peers)
            {
                PublishTerminal(peer, "Unity Transport stopped.");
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
            if (_disposed || _driver.IsCreated)
            {
                error = "The Unity Transport adapter is already running or disposed.";
                return false;
            }

            if (!TryResolveEndpoint(address, listen, out var endpoint, out error))
                return false;

            try
            {
                CreateDriver();
                _driverLife++;
                _reliable = _driver.CreatePipeline(typeof(ReliableSequencedPipelineStage));
                if (listen)
                {
                    var status = _driver.Bind(endpoint);
                    if (status == 0)
                        status = _driver.Listen();
                    if (status != 0)
                    {
                        error = $"Unity Transport could not listen on {endpoint} (status {status}).";
                        ReleaseDriver();
                        return false;
                    }

                    _listening = true;
                }
                else
                {
                    var native = _driver.Connect(endpoint);
                    if (!native.IsCreated)
                    {
                        error = $"Unity Transport could not start a connection to {endpoint}.";
                        ReleaseDriver();
                        return false;
                    }

                    Track(native);
                }
            }
            catch (Exception exception)
            {
                ReleaseDriver();
                error = $"Unity Transport could not start at {endpoint}: {exception.Message}";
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

        private UdpTransportConnection Track(NetworkConnection native)
        {
            var connection = new RuntimeTransportConnection(this, ++_nextConnection, native.GetHashCode());
            var peer = new UdpTransportConnection(native, connection);
            _byNative.Add(native, peer);
            _connections.Add(connection, peer);
            return peer;
        }

        private void PublishConnected(UdpTransportConnection peer)
        {
            if (peer.Connected)
                return;
            var reliable = _driver.GetMaxSupportedPayloadSize(peer.Native, _reliable);
            var unreliable = _driver.GetMaxSupportedPayloadSize(peer.Native, NetworkPipeline.Null);
            if (reliable < RELIABLE_PAYLOAD_BYTES || unreliable < UNRELIABLE_PAYLOAD_BYTES)
            {
                Retire(peer, $"Unity Transport path payload limits ({reliable}/{unreliable}) are below the configured CMS limits ({RELIABLE_PAYLOAD_BYTES}/{UNRELIABLE_PAYLOAD_BYTES}).", true);
                return;
            }

            var endpoint = _driver.GetRemoteEndpoint(peer.Native);
            if (!IPAddress.TryParse(endpoint.ToFixedStringNoPort().ToString().Trim('[', ']'), out var ip))
            {
                Retire(peer, $"Unity Transport connected without a valid peer IP ({endpoint}).", true);
                return;
            }

            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            peer.Connected = true;
            EventReceived?.Invoke(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Connected, peer.Connection, remoteAddress: ip.ToString()));
        }

        private unsafe void PublishPayload(UdpTransportConnection peer, NetworkPipeline pipeline, DataStreamReader reader)
        {
            if (!peer.Connected)
                return;
            if (!pipeline.Equals(_reliable) && !pipeline.Equals(NetworkPipeline.Null))
                return;

            var delivery = pipeline.Equals(_reliable) ? RuntimeTransportDelivery.ReliableOrdered : RuntimeTransportDelivery.Unreliable;
            if (reader.Length > GetMaxPayloadBytes(delivery))
            {
                Retire(peer, $"Unity Transport received {reader.Length} bytes above the CMS {delivery} limit.", true);
                return;
            }

            var bytes = new byte[reader.Length];
            if (bytes.Length != 0)
            {
                fixed (byte* destination = bytes)
                {
                    reader.ReadBytesUnsafe(destination, bytes.Length);
                }
            }

            ReceivedMessages++;
            ReceivedBytes += bytes.Length;
            EventReceived?.Invoke(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Payload, peer.Connection, delivery, new ArraySegment<byte>(bytes)));
        }

        private RuntimeTransportSendResult TranslateSendError(UdpTransportConnection peer, int status)
        {
            switch ((StatusCode)status)
            {
                case StatusCode.NetworkPacketOverflow:
                    return RuntimeTransportSendResult.TooLarge;
                case StatusCode.NetworkSendQueueFull:
                    BackpressureCount++;
                    return RuntimeTransportSendResult.Backpressure;
                default:
                    Retire(peer, $"Unity Transport send failed (status {(StatusCode)status}).", true);
                    return RuntimeTransportSendResult.Closed;
            }
        }

        private void Retire(UdpTransportConnection peer, string reason, bool disconnectNative)
        {
            _byNative.Remove(peer.Native);
            _connections.Remove(peer.Connection);
            if (disconnectNative)
                _driver.Disconnect(peer.Native);
            PublishTerminal(peer, reason);
        }

        private void PublishTerminal(UdpTransportConnection peer, string reason)
        {
            var kind = peer.Connected ? RuntimeTransportEventKind.Disconnected : RuntimeTransportEventKind.ConnectFailed;
            EventReceived?.Invoke(new RuntimeTransportEvent(this, kind, peer.Connection, reason: reason));
        }

        private void ReleaseDriver()
        {
            _listening = false;
            _driverLife++;
            if (_driver.IsCreated)
                _driver.Dispose();
            _driver = default;
        }

        private void CreateDriver()
        {
            var settings = new NetworkSettings(Allocator.Temp);
            try
            {
                settings.WithNetworkConfigParameters(connectTimeoutMS: CONNECT_RETRY_MS, maxConnectAttempts: CONNECT_ATTEMPTS, disconnectTimeoutMS: IDLE_TIMEOUT_MS, maxMessageSize: MAX_DATAGRAM_BYTES);
                _driver = NetworkDriver.Create(new UDPNetworkInterface(), settings);
            }
            finally
            {
                settings.Dispose();
            }
        }

        private static bool TryResolveEndpoint(RuntimeTransportAddress address, bool listen, out NetworkEndpoint endpoint, out string error)
        {
            endpoint = default;
            var host = address.Host?.Trim().Trim('[', ']');
            if (string.IsNullOrEmpty(host) || (!listen && address.Port == 0))
            {
                error = $"Invalid Unity Transport endpoint '{address}'.";
                return false;
            }

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                host = "127.0.0.1";
            if (NetworkEndpoint.TryParse(host, address.Port, out endpoint, NetworkFamily.Ipv4) || NetworkEndpoint.TryParse(host, address.Port, out endpoint, NetworkFamily.Ipv6))
            {
                error = null;
                return true;
            }

            if (!listen)
            {
                try
                {
                    var addresses = Dns.GetHostAddresses(host);
                    foreach (var ip in addresses)
                    {
                        var family = ip.AddressFamily == AddressFamily.InterNetwork ? NetworkFamily.Ipv4 : NetworkFamily.Ipv6;
                        if (NetworkEndpoint.TryParse(ip.ToString(), address.Port, out endpoint, family))
                        {
                            error = null;
                            return true;
                        }
                    }
                }
                catch (SocketException exception)
                {
                    error = $"Unity Transport could not resolve '{host}': {exception.SocketErrorCode}.";
                    return false;
                }
            }

            error = $"Unity Transport could not parse endpoint '{address}'.";
            return false;
        }
    }

    public class UdpTransportConnection
    {
        public readonly NetworkConnection Native;
        public readonly RuntimeTransportConnection Connection;
        public bool Connected;

        public UdpTransportConnection(NetworkConnection native, RuntimeTransportConnection connection)
        {
            Native = native;
            Connection = connection;
        }
    }
}
