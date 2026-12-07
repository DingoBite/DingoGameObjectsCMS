using System;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.Protocol
{
    public static partial class RuntimeWireCodec
    {
        private static void WriteRuntimeSessionDescriptor(RuntimeWireWriter writer, RuntimeSessionDescriptor value)
        {
            writer.WriteUShort(value.ProtocolVersion);
            writer.WriteString(value.BuildId);
            writer.WriteString(value.RuntimeSchemaHash);
            writer.WriteString(value.AssetCatalogHash);
            writer.WriteString(value.ResourceCatalogHash);
            writer.WriteString(value.StateStreamCatalogHash);
            writer.WriteString(value.InputCatalogHash);
            writer.WriteString(value.CommandCatalogHash);
            writer.WriteString(value.ServerCommandCatalogHash);
            writer.WriteString(value.InputConsumptionCatalogHash);
            writer.WriteString(value.CoherentSampleCatalogHash);
            writer.WriteUInt((uint)value.SupportedFeatures);
            writer.WriteUInt((uint)value.RequiredFeatures);
            writer.WriteString(value.ContentTypeCatalogHash);
            writer.WriteString(value.RequiredContentHash, RuntimeReplayHash.SHA256_HEX_CHARS);
        }

        private static RuntimeSessionDescriptor ReadRuntimeSessionDescriptor(RuntimeWireReader reader) => new()
        {
            ProtocolVersion = reader.ReadUShort(),
            BuildId = reader.ReadString(),
            RuntimeSchemaHash = reader.ReadString(),
            AssetCatalogHash = reader.ReadString(),
            ResourceCatalogHash = reader.ReadString(),
            StateStreamCatalogHash = reader.ReadString(),
            InputCatalogHash = reader.ReadString(),
            CommandCatalogHash = reader.ReadString(),
            ServerCommandCatalogHash = reader.ReadString(),
            InputConsumptionCatalogHash = reader.ReadString(),
            CoherentSampleCatalogHash = reader.ReadString(),
            SupportedFeatures = (RuntimeProtocolFeatures)reader.ReadUInt(),
            RequiredFeatures = (RuntimeProtocolFeatures)reader.ReadUInt(),
            ContentTypeCatalogHash = reader.ReadString(),
            RequiredContentHash = reader.ReadString(RuntimeReplayHash.SHA256_HEX_CHARS),
        };

        private static void WriteRuntimeAssetCatalogEntry(RuntimeWireWriter writer, RuntimeAssetCatalogEntry value)
        {
            writer.WriteUInt(value.AssetNetId);
            writer.WriteString(value.ExactKey);
            writer.WriteString(value.AssetGuid);
            writer.WriteString(value.MaterializedContentHash);
        }

        private static RuntimeAssetCatalogEntry ReadRuntimeAssetCatalogEntry(RuntimeWireReader reader) => new()
        {
            AssetNetId = reader.ReadUInt(),
            ExactKey = reader.ReadString(),
            AssetGuid = reader.ReadString(),
            MaterializedContentHash = reader.ReadString(),
        };

        private static void WriteRuntimeStoreCatalogEntry(RuntimeWireWriter writer, RuntimeStoreCatalogEntry value)
        {
            writer.WriteFixedString32Bytes(value.StoreId);
            writer.WriteUInt(value.StoreGeneration);
        }

        private static RuntimeStoreCatalogEntry ReadRuntimeStoreCatalogEntry(RuntimeWireReader reader) => new()
        {
            StoreId = reader.ReadFixedString32Bytes(),
            StoreGeneration = reader.ReadUInt(),
        };

        private static void WriteNetStoreRef(RuntimeWireWriter writer, NetStoreRef value)
        {
            writer.WriteFixedString32Bytes(value.StoreId);
            writer.WriteUInt(value.StoreGeneration);
        }

        private static NetStoreRef ReadNetStoreRef(RuntimeWireReader reader) => new()
        {
            StoreId = reader.ReadFixedString32Bytes(),
            StoreGeneration = reader.ReadUInt(),
        };

        private static void WriteRuntimeBaselineChunk(RuntimeWireWriter writer, RuntimeBaselineChunk value)
        {
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteULong(value.BaselineId);
            writer.WriteULong(value.DeliverySequence);
            writer.WriteULong(value.StoreRevision);
            writer.WriteString(value.CheckpointGroupId);
            writer.WriteLong(value.CompletedTick);
            writer.WriteULong(value.JournalCursor);
            writer.WriteString(value.CheckpointHash);
            writer.WriteUShort(value.ChunkIndex);
            writer.WriteUShort(value.ChunkCount);
            writer.WriteInt(value.LogicalLength);
            writer.WriteBytesAndSize(value.PayloadHash);
            writer.WriteBytesAndSize(value.Payload);
        }

        private static RuntimeBaselineChunk ReadRuntimeBaselineChunk(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            BaselineId = reader.ReadULong(),
            DeliverySequence = reader.ReadULong(),
            StoreRevision = reader.ReadULong(),
            CheckpointGroupId = reader.ReadString(),
            CompletedTick = reader.ReadLong(),
            JournalCursor = reader.ReadULong(),
            CheckpointHash = reader.ReadString(),
            ChunkIndex = reader.ReadUShort(),
            ChunkCount = reader.ReadUShort(),
            LogicalLength = reader.ReadInt(),
            PayloadHash = reader.ReadBytesAndSize(32),
            Payload = reader.ReadBytesAndSize(RuntimeProtocol.BASELINE_CHUNK_BYTES),
        };

        private static void WriteRuntimeCheckpointChunk(RuntimeWireWriter writer, RuntimeCheckpointChunk value)
        {
            writer.WriteULong(value.SessionId);
            writer.WriteString(value.CheckpointGroupId);
            writer.WriteLong(value.CompletedTick);
            writer.WriteULong(value.JournalCursor);
            writer.WriteString(value.CheckpointHash);
            writer.WriteString(value.SchemaHash);
            writer.WriteUShort(value.SectionIndex);
            writer.WriteUShort(value.SectionCount);
            writer.WriteUInt(value.SectionId);
            writer.WriteUInt(value.SectionVersion);
            writer.WriteInt(value.SectionPayloadLength);
            writer.WriteBytesAndSize(value.SectionPayloadHash);
            writer.WriteUShort(value.PageIndex);
            writer.WriteUShort(value.PageCount);
            writer.WriteBytesAndSize(value.PagePayloadHash);
            writer.WriteBytesAndSize(value.Payload);
        }

        private static RuntimeCheckpointChunk ReadRuntimeCheckpointChunk(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            CheckpointGroupId = reader.ReadString(),
            CompletedTick = reader.ReadLong(),
            JournalCursor = reader.ReadULong(),
            CheckpointHash = reader.ReadString(),
            SchemaHash = reader.ReadString(),
            SectionIndex = reader.ReadUShort(),
            SectionCount = reader.ReadUShort(),
            SectionId = reader.ReadUInt(),
            SectionVersion = reader.ReadUInt(),
            SectionPayloadLength = reader.ReadInt(),
            SectionPayloadHash = reader.ReadBytesAndSize(32),
            PageIndex = reader.ReadUShort(),
            PageCount = reader.ReadUShort(),
            PagePayloadHash = reader.ReadBytesAndSize(32),
            Payload = reader.ReadBytesAndSize(RuntimeProtocol.BASELINE_CHUNK_BYTES),
        };

        private static void WriteRuntimeCommandEnvelope(RuntimeWireWriter writer, RuntimeCommandEnvelope value)
        {
            writer.WriteUInt(value.CommandTypeId);
            writer.WriteULong(value.ClientSequence);
            writer.WriteUInt(value.ExpectedStoreGeneration);
            writer.WriteBytesAndSize(value.Payload);
        }

        private static RuntimeCommandEnvelope ReadRuntimeCommandEnvelope(RuntimeWireReader reader) => new()
        {
            CommandTypeId = reader.ReadUInt(),
            ClientSequence = reader.ReadULong(),
            ExpectedStoreGeneration = reader.ReadUInt(),
            Payload = reader.ReadBytesAndSize(RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES),
        };

        private static void WriteRuntimeCommandJournalWireEntry(RuntimeWireWriter writer, RuntimeCommandJournalWireEntry value)
        {
            writer.WriteLong(value.ApplyBeforeTick);
            writer.WriteULong(value.Sequence);
            writer.WriteUInt(value.CommandTypeId);
            writer.WriteUShort(value.CommandCodecVersion);
            writer.WriteBytesAndSize(value.Payload);
            writer.WriteBoolean(value.SessionWide);
            writer.WriteArray(value.StoreIds, (output, element) => output.WriteFixedString32Bytes(element));
        }

        private static RuntimeCommandJournalWireEntry ReadRuntimeCommandJournalWireEntry(RuntimeWireReader reader) => new()
        {
            ApplyBeforeTick = reader.ReadLong(),
            Sequence = reader.ReadULong(),
            CommandTypeId = reader.ReadUInt(),
            CommandCodecVersion = reader.ReadUShort(),
            Payload = reader.ReadBytesAndSize(RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES),
            SessionWide = reader.ReadBoolean(),
            StoreIds = reader.ReadArray(input => input.ReadFixedString32Bytes(), 1024, 1),
        };

        private static void WriteRtSessionHello(RuntimeWireWriter writer, RtSessionHello value)
        {
            writer.WriteString(value.ExpectedInstanceKey, 128);
            WriteRuntimeSessionDescriptor(writer, value.Descriptor);
            writer.WriteULong(value.ClientNonce);
        }

        private static RtSessionHello ReadRtSessionHello(RuntimeWireReader reader) => new()
        {
            ExpectedInstanceKey = reader.ReadString(128),
            Descriptor = ReadRuntimeSessionDescriptor(reader),
            ClientNonce = reader.ReadULong(),
        };

        private static void WriteRtSessionManifest(RuntimeWireWriter writer, RtSessionManifest value)
        {
            writer.WriteString(value.InstanceKey, 128);
            writer.WriteULong(value.ClientNonce);
            writer.WriteULong(value.SessionId);
            writer.WriteInt(value.AssignedConnectionId);
            WriteRuntimeSessionDescriptor(writer, value.Descriptor);
            writer.WriteArray(value.Assets, WriteRuntimeAssetCatalogEntry);
            writer.WriteArray(value.Stores, WriteRuntimeStoreCatalogEntry);
        }

        private static RtSessionManifest ReadRtSessionManifest(RuntimeWireReader reader) => new()
        {
            InstanceKey = reader.ReadString(128),
            ClientNonce = reader.ReadULong(),
            SessionId = reader.ReadULong(),
            AssignedConnectionId = reader.ReadInt(),
            Descriptor = ReadRuntimeSessionDescriptor(reader),
            Assets = reader.ReadArray(ReadRuntimeAssetCatalogEntry, 65535, 10),
            Stores = reader.ReadArray(ReadRuntimeStoreCatalogEntry, 1024, 5),
        };

        private static void WriteRtSessionReady(RuntimeWireWriter writer, RtSessionReady value)
        {
            writer.WriteULong(value.SessionId);
        }

        private static RtSessionReady ReadRtSessionReady(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
        };

        private static void WriteRtProtocolReject(RuntimeWireWriter writer, RtProtocolReject value)
        {
            writer.WriteByte((byte)value.Code);
            writer.WriteString(value.Detail);
        }

        private static RtProtocolReject ReadRtProtocolReject(RuntimeWireReader reader) => new()
        {
            Code = (RuntimeProtocolRejectCode)reader.ReadByte(),
            Detail = reader.ReadString(),
        };

        private static void WriteRtBaselineChunk(RuntimeWireWriter writer, RtBaselineChunk value)
        {
            WriteRuntimeBaselineChunk(writer, value.Value);
        }

        private static RtBaselineChunk ReadRtBaselineChunk(RuntimeWireReader reader) => new()
        {
            Value = ReadRuntimeBaselineChunk(reader),
        };

        private static void WriteRtCheckpointChunk(RuntimeWireWriter writer, RtCheckpointChunk value)
        {
            WriteRuntimeCheckpointChunk(writer, value.Value);
        }

        private static RtCheckpointChunk ReadRtCheckpointChunk(RuntimeWireReader reader) => new()
        {
            Value = ReadRuntimeCheckpointChunk(reader),
        };

        private static void WriteRtStoreDelta(RuntimeWireWriter writer, RtStoreDelta value)
        {
            writer.WriteByte((byte)value.Kind);
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteULong(value.BaselineId);
            writer.WriteULong(value.DeliverySequence);
            writer.WriteULong(value.FromRevision);
            writer.WriteULong(value.ToRevision);
            writer.WriteBytesAndSize(value.Payload);
        }

        private static RtStoreDelta ReadRtStoreDelta(RuntimeWireReader reader) => new()
        {
            Kind = (RuntimeStoreDeltaKind)reader.ReadByte(),
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            BaselineId = reader.ReadULong(),
            DeliverySequence = reader.ReadULong(),
            FromRevision = reader.ReadULong(),
            ToRevision = reader.ReadULong(),
            Payload = reader.ReadBytesAndSize(RuntimeProtocol.MAX_RELIABLE_DELTA_BATCH_BYTES),
        };

        private static void WriteRtStoreAck(RuntimeWireWriter writer, RtStoreAck value)
        {
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteULong(value.BaselineId);
            writer.WriteULong(value.DeliverySequence);
        }

        private static RtStoreAck ReadRtStoreAck(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            BaselineId = reader.ReadULong(),
            DeliverySequence = reader.ReadULong(),
        };

        private static void WriteRtStoreResyncRequest(RuntimeWireWriter writer, RtStoreResyncRequest value)
        {
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteULong(value.BaselineId);
            writer.WriteULong(value.ExpectedDeliverySequence);
        }

        private static RtStoreResyncRequest ReadRtStoreResyncRequest(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            BaselineId = reader.ReadULong(),
            ExpectedDeliverySequence = reader.ReadULong(),
        };

        private static void WriteRtStoreRemoved(RuntimeWireWriter writer, RtStoreRemoved value)
        {
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteULong(value.DeliverySequence);
        }

        private static RtStoreRemoved ReadRtStoreRemoved(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            DeliverySequence = reader.ReadULong(),
        };

        private static void WriteRtStateStreamFrame(RuntimeWireWriter writer, RtStateStreamFrame value)
        {
            writer.WriteULong(value.SessionId);
            WriteNetStoreRef(writer, value.Store);
            writer.WriteUInt(value.StreamTypeId);
            writer.WriteUInt(value.Sequence);
            writer.WriteUInt(value.SimulationTick);
            writer.WriteBytesAndSize(value.Payload);
        }

        private static RtStateStreamFrame ReadRtStateStreamFrame(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Store = ReadNetStoreRef(reader),
            StreamTypeId = reader.ReadUInt(),
            Sequence = reader.ReadUInt(),
            SimulationTick = reader.ReadUInt(),
            Payload = reader.ReadBytesAndSize(),
        };

        private static void WriteRtCommandEnvelope(RuntimeWireWriter writer, RtCommandEnvelope value)
        {
            writer.WriteULong(value.SessionId);
            WriteRuntimeCommandEnvelope(writer, value.Value);
        }

        private static RtCommandEnvelope ReadRtCommandEnvelope(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Value = ReadRuntimeCommandEnvelope(reader),
        };

        private static void WriteRtCommandResult(RuntimeWireWriter writer, RtCommandResult value)
        {
            writer.WriteULong(value.SessionId);
            writer.WriteULong(value.ClientSequence);
            writer.WriteByte((byte)value.RejectCode);
        }

        private static RtCommandResult ReadRtCommandResult(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            ClientSequence = reader.ReadULong(),
            RejectCode = (RuntimeCommandRejectCode)reader.ReadByte(),
        };

        private static void WriteRtServerCommandEnvelope(RuntimeWireWriter writer, RtServerCommandEnvelope value)
        {
            writer.WriteULong(value.SessionId);
            WriteRuntimeCommandEnvelope(writer, value.Value);
        }

        private static RtServerCommandEnvelope ReadRtServerCommandEnvelope(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Value = ReadRuntimeCommandEnvelope(reader),
        };

        private static void WriteRtInputEnvelope(RuntimeWireWriter writer, RtInputEnvelope value)
        {
            writer.WriteULong(value.SessionId);
            WriteRuntimeCommandEnvelope(writer, value.Value);
        }

        private static RtInputEnvelope ReadRtInputEnvelope(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Value = ReadRuntimeCommandEnvelope(reader),
        };

        private static void WriteRtInputReceipt(RuntimeWireWriter writer, RtInputReceipt value)
        {
            writer.WriteULong(value.SessionId);
            writer.WriteRuntimeInputReceipt(value.Value);
        }

        private static RtInputReceipt ReadRtInputReceipt(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            Value = reader.ReadRuntimeInputReceipt(),
        };

        private static void WriteRtCommandJournalBatch(RuntimeWireWriter writer, RtCommandJournalBatch value)
        {
            writer.WriteULong(value.SessionId);
            writer.WriteString(value.CheckpointGroupId);
            writer.WriteString(value.CheckpointHash);
            writer.WriteULong(value.FromCursor);
            writer.WriteULong(value.ScannedThroughCursor);
            writer.WriteBoolean(value.CompletesCatchup);
            writer.WriteArray(value.Entries, WriteRuntimeCommandJournalWireEntry);
        }

        private static RtCommandJournalBatch ReadRtCommandJournalBatch(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            CheckpointGroupId = reader.ReadString(),
            CheckpointHash = reader.ReadString(),
            FromCursor = reader.ReadULong(),
            ScannedThroughCursor = reader.ReadULong(),
            CompletesCatchup = reader.ReadBoolean(),
            Entries = reader.ReadArray(ReadRuntimeCommandJournalWireEntry, RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES, 28),
        };

        private static void WriteRtCommandJournalResyncRequest(RuntimeWireWriter writer, RtCommandJournalResyncRequest value)
        {
            writer.WriteULong(value.SessionId);
            writer.WriteString(value.CheckpointGroupId);
            writer.WriteString(value.CheckpointHash);
            writer.WriteULong(value.ExpectedCursor);
            writer.WriteBoolean(value.ForceCheckpointBaseline);
        }

        private static RtCommandJournalResyncRequest ReadRtCommandJournalResyncRequest(RuntimeWireReader reader) => new()
        {
            SessionId = reader.ReadULong(),
            CheckpointGroupId = reader.ReadString(),
            CheckpointHash = reader.ReadString(),
            ExpectedCursor = reader.ReadULong(),
            ForceCheckpointBaseline = reader.ReadBoolean(),
        };

        private static void WriteRtTickInputPacket(RuntimeWireWriter writer, RtTickInputPacket value)
        {
            writer.WriteRuntimeTickInputPacket(value.Value);
        }

        private static RtTickInputPacket ReadRtTickInputPacket(RuntimeWireReader reader) => new()
        {
            Value = reader.ReadRuntimeTickInputPacket(),
        };

        private static void WriteRtTickInputOwnership(RuntimeWireWriter writer, RtTickInputOwnership value)
        {
            writer.WriteRuntimeTickInputOwnershipAck(value.Value);
        }

        private static RtTickInputOwnership ReadRtTickInputOwnership(RuntimeWireReader reader) => new()
        {
            Value = reader.ReadRuntimeTickInputOwnershipAck(),
        };

        private static void WriteRtTickInputReceipt(RuntimeWireWriter writer, RtTickInputReceipt value)
        {
            writer.WriteRuntimeTickInputReceiptEnvelope(value.Value);
        }

        private static RtTickInputReceipt ReadRtTickInputReceipt(RuntimeWireReader reader) => new()
        {
            Value = reader.ReadRuntimeTickInputReceiptEnvelope(),
        };

        private static void WriteRtTickInputRetired(RuntimeWireWriter writer, RtTickInputRetired value)
        {
            writer.WriteRuntimeTickInputBindingIdentity(value.Binding);
            writer.WriteByte((byte)value.Reason);
        }

        private static RtTickInputRetired ReadRtTickInputRetired(RuntimeWireReader reader) => new()
        {
            Binding = reader.ReadRuntimeTickInputBindingIdentity(),
            Reason = (RuntimeTickInputBindingRetirementReason)reader.ReadByte(),
        };

        private static void WriteRtCoherentSampleFragment(RuntimeWireWriter writer, RtCoherentSampleFragment value)
        {
            writer.WriteRuntimeCoherentSampleFragment(value.Value);
        }

        private static RtCoherentSampleFragment ReadRtCoherentSampleFragment(RuntimeWireReader reader) => new()
        {
            Value = reader.ReadRuntimeCoherentSampleFragment(),
        };

        private static void WriteRtApplication(RuntimeWireWriter writer, RtApplication value)
        {
            writer.WriteUShort(value.Kind);
            writer.WriteBytes(value.Payload.AsSpan());
        }

        private static RtApplication ReadRtApplication(RuntimeWireReader reader) => new()
        {
            Kind = reader.ReadUShort(),
            Payload = reader.ReadBytesSegment(reader.Remaining),
        };
    }
}
