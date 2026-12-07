using System;

namespace DingoGameObjectsCMS.Protocol
{
    public enum RuntimeWireKind : ushort
    {
        ReliableFragment = ushort.MaxValue,
        SessionHello = 1,
        SessionManifest = 2,
        SessionReady = 3,
        ProtocolReject = 4,
        BaselineChunk = 5,
        CheckpointChunk = 6,
        StoreDelta = 7,
        StoreAck = 8,
        StoreResyncRequest = 9,
        StoreRemoved = 10,
        StateStreamFrame = 11,
        CommandEnvelope = 12,
        CommandResult = 13,
        ServerCommandEnvelope = 14,
        InputEnvelope = 15,
        InputReceipt = 16,
        CommandJournalBatch = 17,
        CommandJournalResyncRequest = 18,
        TickInputPacket = 19,
        TickInputOwnership = 20,
        TickInputReceipt = 21,
        TickInputRetired = 22,
        CoherentSampleFragment = 23,
        Application = 24,
        CoherentSampleDecoded = 25,
        CoherentSampleApplied = 26,
        CoherentSampleRetired = 27,
        CoherentSampleRecovery = 28,
        CoherentSampleRetirement = 29,
    }

    public readonly struct RuntimeWireHeader
    {
        public readonly ushort Version;
        public readonly RuntimeWireKind Kind;
        public readonly Guid Authority;
        public readonly ulong SessionId;
        public RuntimeWireHeader(ushort version, RuntimeWireKind kind, Guid authority, ulong sessionId)
        {
            Version = version;
            Kind = kind;
            Authority = authority;
            SessionId = sessionId;
        }
    }

    public struct RtApplication
    {
        public ushort Kind;
        public ArraySegment<byte> Payload;
    }

    /// <summary>Explicit CMS wire IDs and schemas. The header counts toward every transport budget.</summary>
    public static partial class RuntimeWireCodec
    {
        public const ushort VERSION = 2;
        public const int HEADER_BYTES = 28;
        public const int MAX_INSTANCE_KEY_BYTES = 128;

        static RuntimeWireCodec()
        {
            Register<RtSessionHello>(RuntimeWireKind.SessionHello, WriteRtSessionHello, ReadRtSessionHello);
            Register<RtSessionManifest>(RuntimeWireKind.SessionManifest, WriteRtSessionManifest, ReadRtSessionManifest);
            Register<RtSessionReady>(RuntimeWireKind.SessionReady, WriteRtSessionReady, ReadRtSessionReady);
            Register<RtProtocolReject>(RuntimeWireKind.ProtocolReject, WriteRtProtocolReject, ReadRtProtocolReject);
            Register<RtBaselineChunk>(RuntimeWireKind.BaselineChunk, WriteRtBaselineChunk, ReadRtBaselineChunk);
            Register<RtCheckpointChunk>(RuntimeWireKind.CheckpointChunk, WriteRtCheckpointChunk, ReadRtCheckpointChunk);
            Register<RtStoreDelta>(RuntimeWireKind.StoreDelta, WriteRtStoreDelta, ReadRtStoreDelta);
            Register<RtStoreAck>(RuntimeWireKind.StoreAck, WriteRtStoreAck, ReadRtStoreAck);
            Register<RtStoreResyncRequest>(RuntimeWireKind.StoreResyncRequest, WriteRtStoreResyncRequest, ReadRtStoreResyncRequest);
            Register<RtStoreRemoved>(RuntimeWireKind.StoreRemoved, WriteRtStoreRemoved, ReadRtStoreRemoved);
            Register<RtStateStreamFrame>(RuntimeWireKind.StateStreamFrame, WriteRtStateStreamFrame, ReadRtStateStreamFrame);
            Register<RtCommandEnvelope>(RuntimeWireKind.CommandEnvelope, WriteRtCommandEnvelope, ReadRtCommandEnvelope);
            Register<RtCommandResult>(RuntimeWireKind.CommandResult, WriteRtCommandResult, ReadRtCommandResult);
            Register<RtServerCommandEnvelope>(RuntimeWireKind.ServerCommandEnvelope, WriteRtServerCommandEnvelope, ReadRtServerCommandEnvelope);
            Register<RtInputEnvelope>(RuntimeWireKind.InputEnvelope, WriteRtInputEnvelope, ReadRtInputEnvelope);
            Register<RtInputReceipt>(RuntimeWireKind.InputReceipt, WriteRtInputReceipt, ReadRtInputReceipt);
            Register<RtCommandJournalBatch>(RuntimeWireKind.CommandJournalBatch, WriteRtCommandJournalBatch, ReadRtCommandJournalBatch);
            Register<RtCommandJournalResyncRequest>(RuntimeWireKind.CommandJournalResyncRequest, WriteRtCommandJournalResyncRequest, ReadRtCommandJournalResyncRequest);
            Register<RtTickInputPacket>(RuntimeWireKind.TickInputPacket, WriteRtTickInputPacket, ReadRtTickInputPacket);
            Register<RtTickInputOwnership>(RuntimeWireKind.TickInputOwnership, WriteRtTickInputOwnership, ReadRtTickInputOwnership);
            Register<RtTickInputReceipt>(RuntimeWireKind.TickInputReceipt, WriteRtTickInputReceipt, ReadRtTickInputReceipt);
            Register<RtTickInputRetired>(RuntimeWireKind.TickInputRetired, WriteRtTickInputRetired, ReadRtTickInputRetired);
            Register<RtCoherentSampleFragment>(RuntimeWireKind.CoherentSampleFragment, WriteRtCoherentSampleFragment, ReadRtCoherentSampleFragment);
            Register<RtApplication>(RuntimeWireKind.Application, WriteRtApplication, ReadRtApplication);
            Register<RtCoherentSampleDecoded>(RuntimeWireKind.CoherentSampleDecoded, (writer, value) => writer.WriteRtCoherentSampleDecoded(value), reader => reader.ReadRtCoherentSampleDecoded());
            Register<RtCoherentSampleApplied>(RuntimeWireKind.CoherentSampleApplied, (writer, value) => writer.WriteRtCoherentSampleApplied(value), reader => reader.ReadRtCoherentSampleApplied());
            Register<RtCoherentSampleRetired>(RuntimeWireKind.CoherentSampleRetired, (writer, value) => writer.WriteRtCoherentSampleRetired(value), reader => reader.ReadRtCoherentSampleRetired());
            Register<RtCoherentSampleRecovery>(RuntimeWireKind.CoherentSampleRecovery, (writer, value) => writer.WriteRtCoherentSampleRecovery(value), reader => reader.ReadRtCoherentSampleRecovery());
            Register<RtCoherentSampleRetirement>(RuntimeWireKind.CoherentSampleRetirement, (writer, value) => writer.WriteRtCoherentSampleRetirement(value), reader => reader.ReadRtCoherentSampleRetirement());
        }

        public static ushort GetMessageId<T>() where T : struct => (ushort)Schema<T>.Kind;

        public static int Measure<T>(T value) where T : struct
        {
            using var writer = new RuntimeWireWriter();
            Pack(value, writer);
            return writer.Position;
        }

        public static void Pack<T>(T value, RuntimeWireWriter writer, Guid authority = default, ulong sessionId = 0) where T : struct
        {
            if (Schema<T>.Write == null)
                throw new ArgumentException($"Unregistered CMS datagram type '{typeof(T).Name}'.");
            WriteHeader(writer, Schema<T>.Kind, authority, sessionId);
            Schema<T>.Write(writer, value);
        }

        internal static void WriteHeader(RuntimeWireWriter writer, RuntimeWireKind kind, Guid authority, ulong sessionId)
        {
            writer.WriteUShort(VERSION);
            writer.WriteUShort((ushort)kind);
            writer.WriteGuid(authority);
            writer.WriteULong(sessionId);
        }

        public static bool TryReadHeader(RuntimeWireReader reader, out RuntimeWireHeader header)
        {
            if (reader.Remaining < HEADER_BYTES)
            {
                header = default;
                return false;
            }
            header = new RuntimeWireHeader(reader.ReadUShort(), (RuntimeWireKind)reader.ReadUShort(), reader.ReadGuid(), reader.ReadULong());
            return true;
        }

        public static bool UnpackId(RuntimeWireReader reader, out ushort id)
        {
            var valid = TryReadHeader(reader, out var header) && header.Version == VERSION;
            id = valid ? (ushort)header.Kind : (ushort)0;
            return valid;
        }

        internal static T Read<T>(RuntimeWireReader reader) where T : struct
        {
            if (Schema<T>.Read == null)
                throw new FormatException($"Unregistered CMS datagram type '{typeof(T).Name}'.");
            return Schema<T>.Read(reader);
        }

        private static void Register<T>(RuntimeWireKind kind, Action<RuntimeWireWriter, T> write, Func<RuntimeWireReader, T> read) where T : struct
        {
            Schema<T>.Kind = kind;
            Schema<T>.Write = write;
            Schema<T>.Read = read;
        }

        // static: 1 — immutable assigned wire kind and delegates for each built-in message.
        private static class Schema<T>
        {
            public static RuntimeWireKind Kind;
            public static Action<RuntimeWireWriter, T> Write;
            public static Func<RuntimeWireReader, T> Read;
        }
    }
}
