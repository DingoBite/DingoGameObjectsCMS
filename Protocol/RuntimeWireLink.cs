using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Transport;

namespace DingoGameObjectsCMS.Protocol
{
    internal class RuntimeWireLink
    {
        public const int MAX_LOGICAL_RELIABLE_BYTES = 4 * 1024 * 1024;
        public const int MAX_CLIENT_LOGICAL_BYTES = 128 * 1024;
        private const int MAX_QUEUED_PACKETS = 32768;
        private const int MAX_QUEUED_BYTES = 32 * 1024 * 1024;
        private const int FRAGMENT_HEADER_BYTES = RuntimeWireCodec.HEADER_BYTES + sizeof(ulong) + 2 * sizeof(int);
        private const double FRAGMENT_TIMEOUT_SECONDS = 10d;
        private const double BACKPRESSURE_TIMEOUT_SECONDS = 15d;
        public readonly IRuntimeTransport Transport;
        public readonly RuntimeTransportConnection Connection;
        public ulong SessionId;
        public ulong ControlSessionId;
        public ulong ClientNonce;
        public string Failure;
        public string Rejection;
        public double HandshakeDeadline;
        public bool Observed;
        public RuntimeTransportEvent ConnectedEvent;

        private readonly Queue<byte[]> _reliable = new();
        private int _queuedBytes;
        private double? _backpressureSince;
        private byte[] _assembly;
        private RuntimeWireHeader _assemblyHeader;
        private int _assembled;
        private ulong _nextTransfer;
        private ulong _assemblingTransfer;
        private ulong _completedTransfer;
        private double _deadline;

        public RuntimeWireLink(IRuntimeTransport transport, RuntimeTransportConnection connection)
        {
            Transport = transport;
            Connection = connection;
        }

        public RuntimeTransportSendResult Send<T>(T message, Guid authority, ulong session, RuntimeTransportDelivery delivery, bool allowFragment) where T : struct
        {
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(message, writer, authority, session);
            var datagram = writer.ToArraySegment();
            var limit = Transport.GetMaxPayloadBytes(delivery);
            if (datagram.Count <= limit)
                return SendDatagram(delivery, datagram);
            if (!allowFragment || datagram.Count > MAX_LOGICAL_RELIABLE_BYTES || limit <= FRAGMENT_HEADER_BYTES || delivery != RuntimeTransportDelivery.ReliableOrdered)
                return RuntimeTransportSendResult.TooLarge;
            var fragmentBudget = limit - FRAGMENT_HEADER_BYTES;
            var fragments = (datagram.Count + fragmentBudget - 1) / fragmentBudget;
            if (fragments > MAX_QUEUED_PACKETS - _reliable.Count || datagram.Count + (long)fragments * FRAGMENT_HEADER_BYTES > MAX_QUEUED_BYTES - _queuedBytes)
                return RuntimeTransportSendResult.Backpressure;
            var transfer = checked(++_nextTransfer);
            for (var offset = 0; offset < datagram.Count; offset += fragmentBudget)
            {
                var count = Math.Min(fragmentBudget, datagram.Count - offset);
                using var fragment = new RuntimeWireWriter();
                RuntimeWireCodec.WriteHeader(fragment, RuntimeWireKind.ReliableFragment, authority, session);
                fragment.WriteULong(transfer);
                fragment.WriteInt(datagram.Count);
                fragment.WriteInt(offset);
                fragment.WriteBytes(datagram.Array, datagram.Offset + offset, count);
                var result = SendDatagram(delivery, fragment.ToArraySegment());
                if (result != RuntimeTransportSendResult.Accepted)
                    return result;
            }
            return RuntimeTransportSendResult.Accepted;
        }

        public bool AcceptFragment(RuntimeWireReader reader, in RuntimeWireHeader header, double now, out ArraySegment<byte> assembled, int maxBytes = MAX_LOGICAL_RELIABLE_BYTES)
        {
            assembled = default;
            if (_assembly != null && now >= _deadline)
            {
                ClearAssembly();
                throw new FormatException("CMS reliable fragment transfer timed out.");
            }
            var transfer = reader.ReadULong();
            var total = reader.ReadInt();
            var offset = reader.ReadInt();
            var part = reader.ReadBytesSegment(reader.Remaining);
            if (transfer == 0 || total <= RuntimeWireCodec.HEADER_BYTES || total > maxBytes || offset < 0 || part.Count <= 0 || part.Count > total - offset)
                throw new FormatException("Invalid bounded CMS reliable fragment.");
            if (transfer <= _completedTransfer || transfer < _assemblingTransfer)
                return false;
            if (_assembly == null)
            {
                if (offset != 0)
                    throw new FormatException("First CMS reliable fragment has a nonzero offset.");
                _assembly = new byte[total];
                _assemblingTransfer = transfer;
                _assemblyHeader = header;
                _deadline = now + FRAGMENT_TIMEOUT_SECONDS;
            }
            if (_assemblingTransfer != transfer || _assembly.Length != total || _assemblyHeader.Authority != header.Authority || _assemblyHeader.SessionId != header.SessionId)
                throw new FormatException("CMS reliable fragment conflicts with the active frame identity.");
            if (offset < _assembled && part.Count <= _assembled - offset)
            {
                if (!part.AsSpan().SequenceEqual(_assembly.AsSpan(offset, part.Count)))
                    throw new FormatException("CMS reliable duplicate fragment changed its bytes.");
                return false;
            }
            if (_assembled != offset)
                throw new FormatException("CMS reliable fragment does not continue the current frame.");
            part.AsSpan().CopyTo(_assembly.AsSpan(offset));
            _assembled += part.Count;
            if (_assembled < total)
                return false;
            assembled = new ArraySegment<byte>(_assembly);
            _completedTransfer = transfer;
            ClearAssembly();
            return true;
        }

        public void ClearAssembly()
        {
            _assembly = null;
            _assemblyHeader = default;
            _assembled = 0;
            _assemblingTransfer = 0;
            _deadline = 0;
        }

        public void Maintain(double now)
        {
            if (_assembly != null && now >= _deadline)
            {
                ClearAssembly();
                Failure = "CMS reliable fragment transfer timed out.";
            }
            if (Failure != null)
                return;
            if (_reliable.Count != 0)
            {
                _backpressureSince ??= now;
                if (now - _backpressureSince.Value >= BACKPRESSURE_TIMEOUT_SECONDS)
                {
                    Failure = "CMS reliable queue backpressure timed out.";
                    return;
                }
            }
            while (_reliable.TryPeek(out var datagram))
            {
                var result = Transport.Send(Connection, RuntimeTransportDelivery.ReliableOrdered, new ArraySegment<byte>(datagram));
                if (result == RuntimeTransportSendResult.Backpressure)
                    return;
                if (result != RuntimeTransportSendResult.Accepted)
                {
                    Failure = $"CMS queued reliable datagram failed: {result}.";
                    return;
                }
                _reliable.Dequeue();
                _queuedBytes -= datagram.Length;
                _backpressureSince = now;
            }
            _backpressureSince = null;
        }

        public void Clear()
        {
            _reliable.Clear();
            _queuedBytes = 0;
            _backpressureSince = null;
            ClearAssembly();
        }

        public ulong ApplicationSession(bool retained)
        {
            if (ControlSessionId == 0 || Rejection != null || Failure != null)
                return 0;
            return retained ? ControlSessionId : HandshakeDeadline == 0 ? SessionId : 0;
        }

        private RuntimeTransportSendResult SendDatagram(RuntimeTransportDelivery delivery, ArraySegment<byte> datagram)
        {
            if (Failure != null)
                return RuntimeTransportSendResult.Closed;
            if (delivery != RuntimeTransportDelivery.ReliableOrdered)
                return Transport.Send(Connection, delivery, datagram);
            var result = _reliable.Count == 0 ? Transport.Send(Connection, delivery, datagram) : RuntimeTransportSendResult.Backpressure;
            if (result != RuntimeTransportSendResult.Backpressure)
                return result;
            if (_reliable.Count >= MAX_QUEUED_PACKETS || datagram.Count > MAX_QUEUED_BYTES - _queuedBytes)
                return RuntimeTransportSendResult.Backpressure;
            var owned = datagram.AsSpan().ToArray();
            _reliable.Enqueue(owned);
            _queuedBytes += owned.Length;
            return RuntimeTransportSendResult.Accepted;
        }
    }
}
