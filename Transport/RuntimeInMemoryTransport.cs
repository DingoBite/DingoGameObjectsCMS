using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.Transport
{
    public readonly struct RuntimeInMemoryDelivery
    {
        public readonly int Delay;
        public readonly bool Drop;
        public readonly int Duplicates;
        public RuntimeInMemoryDelivery(int delay = 0, bool drop = false, int duplicates = 0)
        {
            if (delay < 0 || duplicates < 0 || duplicates > 8)
                throw new ArgumentOutOfRangeException(nameof(delay), "The fault schedule requires a non-negative delay and up to eight duplicate packets.");
            Delay = delay;
            Drop = drop;
            Duplicates = duplicates;
        }
    }

    /// <summary>Owner-scoped address space for local sessions and deterministic tests.</summary>
    public class RuntimeInMemoryTransportNetwork
    {
        private readonly Dictionary<RuntimeTransportAddress, RuntimeInMemoryTransport> _listeners = new();
        internal bool Add(RuntimeTransportAddress address, RuntimeInMemoryTransport transport) => _listeners.TryAdd(address, transport);
        internal void Remove(RuntimeTransportAddress address) => _listeners.Remove(address);
        internal bool TryGet(RuntimeTransportAddress address, out RuntimeInMemoryTransport transport) => _listeners.TryGetValue(address, out transport);
    }

    public class RuntimeInMemoryTransport : IRuntimeTransport
    {
        private const int MAX_CONNECTIONS = 128;
        private readonly RuntimeInMemoryTransportNetwork _network;
        private readonly int _reliableLimit;
        private readonly int _unreliableLimit;
        private readonly int _queueLimit;
        private readonly int _queueBytesLimit;
        private readonly Func<ulong, RuntimeTransportDelivery, RuntimeInMemoryDelivery> _schedule;
        private readonly Dictionary<RuntimeTransportConnection, RuntimeInMemoryLink> _links = new();
        private readonly Queue<RuntimeTransportEvent> _control = new();
        private readonly List<RuntimeInMemoryPacket> _packets = new();
        private RuntimeTransportAddress? _address;
        private ulong _nextGeneration;
        private ulong _sendSequence;
        private long _poll;
        private int _queuedBytes;
        private bool _connecting;
        private bool _stopping;
        private bool _disposed;

        public event Action<RuntimeTransportEvent> EventReceived;
        public int PendingPayloads => _packets.Count;
        public int PendingBytes => _queuedBytes;

        public RuntimeInMemoryTransport(RuntimeInMemoryTransportNetwork network, int reliableLimit = 64 * 1024, int unreliableLimit = 1200, int queueLimit = 1024, int queueBytesLimit = 8 * 1024 * 1024, Func<ulong, RuntimeTransportDelivery, RuntimeInMemoryDelivery> schedule = null)
        {
            _network = network ?? throw new ArgumentNullException(nameof(network));
            if (reliableLimit <= 0 || unreliableLimit <= 0 || queueLimit <= 0 || queueBytesLimit <= 0)
                throw new ArgumentOutOfRangeException(nameof(reliableLimit), "In-memory transport limits must be positive.");
            _reliableLimit = Math.Min(reliableLimit, queueBytesLimit);
            _unreliableLimit = Math.Min(unreliableLimit, queueBytesLimit);
            _queueLimit = queueLimit;
            _queueBytesLimit = queueBytesLimit;
            _schedule = schedule;
        }

        public static void CreatePair(out RuntimeInMemoryTransport listener, out RuntimeInMemoryTransport client)
        {
            var network = new RuntimeInMemoryTransportNetwork();
            listener = new RuntimeInMemoryTransport(network);
            client = new RuntimeInMemoryTransport(network);
        }

        public bool TryListen(RuntimeTransportAddress address, out string error)
        {
            if (_disposed || _stopping || _connecting || _address.HasValue || _links.Count != 0 || string.IsNullOrEmpty(address.Host) || !_network.Add(address, this))
            {
                error = $"Cannot listen at {address}. The endpoint is unavailable or the adapter is already active.";
                return false;
            }
            _address = address;
            error = null;
            return true;
        }

        public bool TryConnect(RuntimeTransportAddress address, out string error)
        {
            if (_disposed || _stopping || _connecting || _address.HasValue || _links.Count != 0)
            {
                error = "The adapter is already active or disposed.";
                return false;
            }

            var connection = Allocate();
            _connecting = true;
            if (!_network.TryGet(address, out var remote) || remote._links.Count >= MAX_CONNECTIONS || remote._control.Count >= MAX_CONNECTIONS * 2 || remote._reliableLimit != _reliableLimit || remote._unreliableLimit != _unreliableLimit)
                _control.Enqueue(new RuntimeTransportEvent(this, RuntimeTransportEventKind.ConnectFailed, connection, reason: $"No compatible listener available at {address}."));
            else
            {
                var remoteConnection = remote.Allocate();
                _links.Add(connection, new RuntimeInMemoryLink(remote, remoteConnection));
                remote._links.Add(remoteConnection, new RuntimeInMemoryLink(this, connection));
                _control.Enqueue(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Connected, connection));
                remote._control.Enqueue(new RuntimeTransportEvent(remote, RuntimeTransportEventKind.Connected, remoteConnection));
            }
            error = null;
            return true;
        }

        public void Poll()
        {
            if (_disposed)
                return;
            _poll++;
            while (_control.TryDequeue(out var control))
            {
                if (!_address.HasValue)
                    _connecting = false;
                if (control.Kind == RuntimeTransportEventKind.Connected)
                {
                    if (!_links.TryGetValue(control.Connection, out var link))
                        continue;
                    link.Connected = true;
                }
                EventReceived?.Invoke(control);
            }
            for (var index = 0; index < _packets.Count;)
            {
                var packet = _packets[index];
                if (packet.Due > _poll)
                {
                    index++;
                    continue;
                }
                RemovePacket(index);
                if (_links.ContainsKey(packet.Connection))
                    EventReceived?.Invoke(new RuntimeTransportEvent(this, RuntimeTransportEventKind.Payload, packet.Connection, packet.Delivery, new ArraySegment<byte>(packet.Bytes)));
            }
        }

        public int GetMaxPayloadBytes(RuntimeTransportDelivery delivery) => delivery switch
        {
            RuntimeTransportDelivery.ReliableOrdered => _reliableLimit,
            RuntimeTransportDelivery.Unreliable => _unreliableLimit,
            _ => 0,
        };

        public RuntimeTransportSendResult Send(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload)
        {
            if (!_links.TryGetValue(connection, out var link))
                return RuntimeTransportSendResult.Closed;
            var remote = link.Remote;
            var limit = GetMaxPayloadBytes(delivery);
            if (limit == 0 || payload.Count > limit)
                return RuntimeTransportSendResult.TooLarge;
            var fault = _schedule?.Invoke(_sendSequence + 1, delivery) ?? default;
            var reliable = delivery == RuntimeTransportDelivery.ReliableOrdered;
            var copies = reliable ? 1 : fault.Drop ? 0 : checked(1 + fault.Duplicates);
            // Schedule duplicate datagrams only up to the receiver's total capacity.
            if (copies > 1)
            {
                copies = Math.Min(copies, remote._queueLimit);
                if (payload.Count > 0)
                    copies = Math.Min(copies, remote._queueBytesLimit / payload.Count);
            }
            if (copies > remote._queueLimit - remote._packets.Count || (long)payload.Count * copies > remote._queueBytesLimit - remote._queuedBytes)
                return RuntimeTransportSendResult.Backpressure;
            _sendSequence++;
            var due = remote._poll + 1 + fault.Delay;
            if (reliable)
            {
                due = Math.Max(due, link.ReliableDue);
                link.ReliableDue = due;
            }
            for (var index = 0; index < copies; index++)
            {
                var bytes = payload.AsSpan().ToArray();
                remote._packets.Add(new RuntimeInMemoryPacket(link.Connection, delivery, due, bytes));
                remote._queuedBytes += bytes.Length;
            }
            return RuntimeTransportSendResult.Accepted;
        }

        public void Disconnect(RuntimeTransportConnection connection) => Close(connection, "Connection closed.");

        public void Stop()
        {
            if (_stopping)
                return;
            _stopping = true;
            try
            {
                if (_address.HasValue)
                {
                    _network.Remove(_address.Value);
                    _address = null;
                }
                foreach (var connection in new List<RuntimeTransportConnection>(_links.Keys))
                {
                    Close(connection, "Transport stopped.");
                }
                _packets.Clear();
                _queuedBytes = 0;
                _sendSequence = 0;
                _poll = 0;
                _connecting = false;
                while (_control.TryDequeue(out var control))
                {
                    if (control.Kind is RuntimeTransportEventKind.Disconnected or RuntimeTransportEventKind.ConnectFailed)
                        EventReceived?.Invoke(control);
                }
            }
            finally
            {
                _control.Clear();
                _stopping = false;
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

        private RuntimeTransportConnection Allocate()
        {
            var id = 1;
            foreach (var connection in _links.Keys)
            {
                id = Math.Max(id, connection.Id + 1);
            }
            return new RuntimeTransportConnection(this, checked(++_nextGeneration), id);
        }

        private void Close(RuntimeTransportConnection connection, string reason)
        {
            if (!_links.TryGetValue(connection, out var link))
                return;
            RemoveLink(connection, reason);
            link.Remote.RemoveLink(link.Connection, reason);
        }

        private void RemoveLink(RuntimeTransportConnection connection, string reason)
        {
            if (!_links.Remove(connection, out var link))
                return;
            for (var index = _packets.Count - 1; index >= 0; index--)
            {
                if (_packets[index].Connection == connection)
                    RemovePacket(index);
            }
            var kind = link.Connected ? RuntimeTransportEventKind.Disconnected : RuntimeTransportEventKind.ConnectFailed;
            _control.Enqueue(new RuntimeTransportEvent(this, kind, connection, reason: reason));
        }

        private void RemovePacket(int index)
        {
            _queuedBytes -= _packets[index].Bytes.Length;
            _packets.RemoveAt(index);
        }
    }

    internal class RuntimeInMemoryLink
    {
        public readonly RuntimeInMemoryTransport Remote;
        public readonly RuntimeTransportConnection Connection;
        public long ReliableDue;
        public bool Connected;

        public RuntimeInMemoryLink(RuntimeInMemoryTransport remote, RuntimeTransportConnection connection)
        {
            Remote = remote;
            Connection = connection;
        }
    }

    internal readonly struct RuntimeInMemoryPacket
    {
        public readonly RuntimeTransportConnection Connection;
        public readonly RuntimeTransportDelivery Delivery;
        public readonly long Due;
        public readonly byte[] Bytes;

        public RuntimeInMemoryPacket(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, long due, byte[] bytes)
        {
            Connection = connection;
            Delivery = delivery;
            Due = due;
            Bytes = bytes;
        }
    }
}
