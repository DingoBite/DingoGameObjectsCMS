using System;
using System.Runtime.CompilerServices;

namespace DingoGameObjectsCMS.Transport
{
    public readonly struct RuntimeTransportAddress : IEquatable<RuntimeTransportAddress>
    {
        public readonly string Host;
        public readonly ushort Port;
        public RuntimeTransportAddress(string host, ushort port) { Host = host; Port = port; }
        public bool Equals(RuntimeTransportAddress other) => Port == other.Port && string.Equals(Host, other.Host, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is RuntimeTransportAddress other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Host, Port);
        public override string ToString() => $"{Host}:{Port}";
    }

    /// <summary>A handle belongs to the adapter that issued it. A native ID may be reused. Issue strictly increasing generations per adapter, including failed connects and after Stop.</summary>
    public readonly struct RuntimeTransportConnection : IEquatable<RuntimeTransportConnection>
    {
        public readonly IRuntimeTransport Source;
        public readonly ulong Generation;
        public readonly int Id;
        public bool IsValid => Source != null && Generation != 0;
        public RuntimeTransportConnection(IRuntimeTransport source, ulong generation, int id) { Source = source; Generation = generation; Id = id; }
        public bool Equals(RuntimeTransportConnection other) => ReferenceEquals(Source, other.Source) && Generation == other.Generation && Id == other.Id;
        public override bool Equals(object obj) => obj is RuntimeTransportConnection other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Source == null ? 0 : RuntimeHelpers.GetHashCode(Source), Generation, Id);
        public static bool operator ==(RuntimeTransportConnection left, RuntimeTransportConnection right) => left.Equals(right);
        public static bool operator !=(RuntimeTransportConnection left, RuntimeTransportConnection right) => !left.Equals(right);
    }

    public enum RuntimeTransportDelivery : byte { ReliableOrdered, Unreliable }
    public enum RuntimeTransportSendResult : byte { Accepted, Backpressure, TooLarge, Closed }
    public enum RuntimeTransportEventKind : byte { Connected, Payload, Disconnected, ConnectFailed }

    public readonly struct RuntimeTransportEvent
    {
        public readonly IRuntimeTransport Source;
        public readonly RuntimeTransportEventKind Kind;
        public readonly RuntimeTransportConnection Connection;
        public readonly RuntimeTransportDelivery Delivery;
        public readonly ArraySegment<byte> Payload;
        public readonly ulong NativeIdentity;
        public readonly string Reason;
        public readonly string RemoteAddress;

        public RuntimeTransportEvent(IRuntimeTransport source, RuntimeTransportEventKind kind, RuntimeTransportConnection connection, RuntimeTransportDelivery delivery = default, ArraySegment<byte> payload = default, ulong nativeIdentity = 0, string reason = null, string remoteAddress = null)
        {
            Source = source;
            Kind = kind;
            Connection = connection;
            Delivery = delivery;
            Payload = payload;
            NativeIdentity = nativeIdentity;
            Reason = reason;
            RemoteAddress = remoteAddress;
        }
    }

    /// <summary>
    /// Owner-thread connection and byte delivery. Inbound payloads are exclusively owned immutable arrays
    /// that consumers may retain. On return from Send the caller may reuse its outbound buffer.
    /// Accepted denotes adapter custody, independent of CMS publication or application acknowledgements.
    /// </summary>
    public interface IRuntimeTransport : IDisposable
    {
        event Action<RuntimeTransportEvent> EventReceived;
        bool TryListen(RuntimeTransportAddress address, out string error);
        bool TryConnect(RuntimeTransportAddress address, out string error);
        void Poll();
        void Disconnect(RuntimeTransportConnection connection);
        void Stop();
        int GetMaxPayloadBytes(RuntimeTransportDelivery delivery);
        RuntimeTransportSendResult Send(RuntimeTransportConnection connection, RuntimeTransportDelivery delivery, ArraySegment<byte> payload);
    }
}
