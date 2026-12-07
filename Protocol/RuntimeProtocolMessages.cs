using System;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using Unity.Collections;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Protocol
{
    [Serializable, Preserve]
    public struct RtSessionHello
    {
        public RuntimeSessionDescriptor Descriptor;
        public ulong ClientNonce;
        public string ExpectedInstanceKey;
    }

    [Serializable, Preserve]
    public struct RtSessionManifest
    {
        public ulong SessionId;
        public int AssignedConnectionId;
        public string InstanceKey;
        public ulong ClientNonce;
        public RuntimeSessionDescriptor Descriptor;
        public RuntimeAssetCatalogEntry[] Assets;
        public RuntimeStoreCatalogEntry[] Stores;
    }

    [Serializable, Preserve]
    public struct RtSessionReady
    {
        public ulong SessionId;
    }

    [Serializable, Preserve]
    public struct RtProtocolReject
    {
        public RuntimeProtocolRejectCode Code;
        public string Detail;
    }

    [Serializable, Preserve]
    public struct RtBaselineChunk
    {
        public RuntimeBaselineChunk Value;
    }

    [Serializable, Preserve]
    public struct RtCheckpointChunk
    {
        public RuntimeCheckpointChunk Value;
    }

    [Serializable, Preserve]
    public struct RtStoreDelta
    {
        public RuntimeStoreDeltaKind Kind;
        public ulong SessionId;
        public NetStoreRef Store;
        public ulong BaselineId;
        public ulong DeliverySequence;
        public ulong FromRevision;
        public ulong ToRevision;
        public byte[] Payload;
    }

    [Serializable, Preserve]
    public struct RtStoreAck
    {
        public ulong SessionId;
        public NetStoreRef Store;
        public ulong BaselineId;
        public ulong DeliverySequence;
    }

    [Serializable, Preserve]
    public struct RtStoreResyncRequest
    {
        public ulong SessionId;
        public NetStoreRef Store;
        public ulong BaselineId;
        public ulong ExpectedDeliverySequence;
    }

    [Serializable, Preserve]
    public struct RtStoreRemoved
    {
        public ulong SessionId;
        public NetStoreRef Store;
        public ulong DeliverySequence;
    }

    [Serializable, Preserve]
    public struct RtStateStreamFrame
    {
        public ulong SessionId;
        public NetStoreRef Store;
        public uint StreamTypeId;
        public uint Sequence;
        public uint SimulationTick;
        public byte[] Payload;
    }

    [Serializable, Preserve]
    public struct RtCommandEnvelope
    {
        public ulong SessionId;
        public RuntimeCommandEnvelope Value;
    }

    [Serializable, Preserve]
    public struct RtCommandResult
    {
        public ulong SessionId;
        public ulong ClientSequence;
        public RuntimeCommandRejectCode RejectCode;
    }

    [Serializable, Preserve]
    public struct RtServerCommandEnvelope
    {
        public ulong SessionId;
        public RuntimeCommandEnvelope Value;
    }

    [Serializable, Preserve]
    public struct RtInputEnvelope
    {
        public ulong SessionId;
        public RuntimeCommandEnvelope Value;
    }

    [Serializable, Preserve]
    public struct RtInputReceipt
    {
        public ulong SessionId;
        public RuntimeInputReceipt Value;
    }

    public static class RuntimeInputReceiptWireSerialization
    {
        public static void WriteRuntimeInputReceipt(this RuntimeWireWriter writer, RuntimeInputReceipt value)
        {
            writer.WriteULong(value.InputSequence);
            writer.WriteULong(value.CommittedThrough);
            writer.WriteByte((byte)value.RejectCode);
            var count = value.Stores?.Length ?? 0;
            if (count > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES)
                throw new InvalidOperationException("Input receipt store count exceeds the protocol limit.");
            writer.WriteInt(count);
            for (var i = 0; i < count; i++)
            {
                var store = value.Stores[i];
                writer.WriteFixedString32Bytes(store.Store.StoreId);
                writer.WriteUInt(store.Store.StoreGeneration);
                writer.WriteULong(store.StoreRevision);
            }
        }

        public static RuntimeInputReceipt ReadRuntimeInputReceipt(this RuntimeWireReader reader)
        {
            var sequence = reader.ReadULong();
            var committedThrough = reader.ReadULong();
            var rejectCode = (RuntimeCommandRejectCode)reader.ReadByte();
            var count = reader.ReadInt();
            if (count < 0 || count > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES || count > reader.Remaining / 13)
                throw new FormatException("Input receipt store count exceeds the protocol limit.");
            var stores = new RuntimeInputStoreRevision[count];
            for (var i = 0; i < count; i++)
            {
                var reference = new NetStoreRef(reader.ReadFixedString32Bytes(), reader.ReadUInt());
                stores[i] = new RuntimeInputStoreRevision(reference, reader.ReadULong());
            }
            return new RuntimeInputReceipt(sequence, committedThrough, rejectCode, stores);
        }
    }

    [Serializable, Preserve]
    public struct RuntimeCommandJournalWireEntry
    {
        public long ApplyBeforeTick;
        public ulong Sequence;
        public uint CommandTypeId;
        public ushort CommandCodecVersion;
        public byte[] Payload;
        public bool SessionWide;
        public FixedString32Bytes[] StoreIds;
    }

    [Serializable, Preserve]
    public struct RtCommandJournalBatch
    {
        public ulong SessionId;
        public string CheckpointGroupId;
        public string CheckpointHash;
        public ulong FromCursor;
        public ulong ScannedThroughCursor;
        public bool CompletesCatchup;
        public RuntimeCommandJournalWireEntry[] Entries;
    }

    [Serializable, Preserve]
    public struct RtCommandJournalResyncRequest
    {
        public ulong SessionId;
        public string CheckpointGroupId;
        public string CheckpointHash;
        public ulong ExpectedCursor;
        public bool ForceCheckpointBaseline;
    }

    public static class RuntimeCommandJournalWireCodec
    {
        public static RtCommandJournalBatch ToWire(RuntimeCommandJournalBatch batch)
        {
            if (batch == null)
            {
                throw new ArgumentNullException(nameof(batch));
            }
            if (batch.Entries.Count > RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES)
            {
                throw new InvalidOperationException(
                    $"Journal batch contains {batch.Entries.Count} entries; limit is {RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES}.");
            }

            var entries = new RuntimeCommandJournalWireEntry[batch.Entries.Count];
            var payloadBytes = 0;
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = batch.Entries[i];
                payloadBytes = checked(payloadBytes + entry.EncodedCommand.PayloadBytes);
                entries[i] = new RuntimeCommandJournalWireEntry
                {
                    ApplyBeforeTick = entry.ApplyBeforeTick,
                    Sequence = entry.Sequence,
                    CommandTypeId = entry.EncodedCommand.TypeId,
                    CommandCodecVersion = entry.EncodedCommand.CodecVersion,
                    Payload = RuntimeEncodedCommand.CopyPayload(entry.EncodedCommand.Payload),
                    SessionWide = entry.Scope.IsSessionWide,
                    StoreIds = CopyStoreIds(entry.Scope),
                };
            }
            if (payloadBytes > RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES)
            {
                throw new InvalidOperationException(
                    $"Journal batch payload is {payloadBytes} bytes; limit is {RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES}.");
            }

            return new RtCommandJournalBatch
            {
                SessionId = batch.SessionId,
                CheckpointGroupId = batch.CheckpointGroupId,
                CheckpointHash = batch.CheckpointHash,
                FromCursor = batch.FromCursor,
                ScannedThroughCursor = batch.ScannedThroughCursor,
                CompletesCatchup = batch.CompletesCatchup,
                Entries = entries,
            };
        }

        public static RuntimeCommandJournalBatch FromWire(in RtCommandJournalBatch wire)
        {
            var wireEntries = wire.Entries ?? Array.Empty<RuntimeCommandJournalWireEntry>();
            if (wireEntries.Length > RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES)
            {
                throw new FormatException(
                    $"Journal batch contains {wireEntries.Length} entries; limit is {RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES}.");
            }

            var entries = new RuntimeCommandJournalEntry[wireEntries.Length];
            var payloadBytes = 0;
            for (var i = 0; i < entries.Length; i++)
            {
                var wireEntry = wireEntries[i];
                payloadBytes = checked(payloadBytes + (wireEntry.Payload?.Length ?? 0));
                var scope = wireEntry.SessionWide
                    ? RequireSessionScope(wireEntry.StoreIds)
                    : new RuntimeCommandJournalScope(
                        wireEntry.StoreIds
                        ?? throw new FormatException(
                            $"Journal entry {i} has no store-set scope."));
                entries[i] = new RuntimeCommandJournalEntry(
                    wireEntry.ApplyBeforeTick,
                    wireEntry.Sequence,
                    new RuntimeEncodedCommand(
                        wireEntry.CommandTypeId,
                        wireEntry.CommandCodecVersion,
                        wireEntry.Payload),
                    scope);
            }
            if (payloadBytes > RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES)
            {
                throw new FormatException(
                    $"Journal batch payload is {payloadBytes} bytes; limit is {RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES}.");
            }

            return new RuntimeCommandJournalBatch(
                wire.SessionId,
                wire.CheckpointGroupId,
                wire.CheckpointHash,
                wire.FromCursor,
                wire.ScannedThroughCursor,
                entries,
                wire.CompletesCatchup);
        }

        private static FixedString32Bytes[] CopyStoreIds(RuntimeCommandJournalScope scope)
        {
            if (scope.IsSessionWide)
            {
                return Array.Empty<FixedString32Bytes>();
            }

            var result = new FixedString32Bytes[scope.StoreIds.Count];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = scope.StoreIds[i];
            }

            return result;
        }

        private static RuntimeCommandJournalScope RequireSessionScope(
            FixedString32Bytes[] storeIds)
        {
            if (storeIds != null && storeIds.Length > 0)
            {
                throw new FormatException(
                    "A session-wide journal scope cannot also carry StoreIds.");
            }

            return RuntimeCommandJournalScope.Session;
        }
    }
}
