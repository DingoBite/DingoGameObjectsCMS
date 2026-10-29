#if MIRROR
using System;
using System.Collections.Generic;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Mirror;
using Unity.Collections;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    [Serializable, Preserve]
    public struct RtTickInputPacket : NetworkMessage { public RuntimeTickInputPacket Value; }
    [Serializable, Preserve]
    public struct RtTickInputOwnership : NetworkMessage { public RuntimeTickInputOwnershipAck Value; }
    [Serializable, Preserve]
    public struct RtTickInputReceipt : NetworkMessage { public RuntimeTickInputReceiptEnvelope Value; }
    [Serializable, Preserve]
    public struct RtTickInputRetired : NetworkMessage { public RuntimeTickInputBindingIdentity Binding; public RuntimeTickInputBindingRetirementReason Reason; }

    /// <summary>Custom Mirror readers check bounded frame lengths before copying or allocating nested protocol values.</summary>
    public static class RuntimeTickInputWireSerialization
    {
        public static void WriteRuntimeTickInputPacket(this NetworkWriter writer, RuntimeTickInputPacket value) => writer.WriteBytesAndSize(RuntimeTickInputPacketCodec.Encode(value));
        public static RuntimeTickInputPacket ReadRuntimeTickInputPacket(this NetworkReader reader) => RuntimeTickInputPacketCodec.Decode(ReadFrame(reader));

        public static void WriteRuntimeTickInputBindingIdentity(this NetworkWriter writer, RuntimeTickInputBindingIdentity value)
        {
            using var frame = new CanonicalPatchBinaryWriter();
            RuntimeTickInputCanonical.WriteBinding(frame, value);
            writer.WriteBytesAndSize(frame.ToArray());
        }

        public static RuntimeTickInputBindingIdentity ReadRuntimeTickInputBindingIdentity(this NetworkReader reader)
        {
            var frame = new CanonicalPatchBinaryReader(ReadFrame(reader));
            var result = RuntimeTickInputPacketCodec.ReadBinding(frame);
            frame.RequireEnd();
            return result;
        }

        public static void WriteRuntimeTickInputOwnershipAck(this NetworkWriter writer, RuntimeTickInputOwnershipAck value)
        {
            if (value == null || value.SparseRetainedSequences.Count > RuntimeTickInputPacketCodec.MAX_UNITS)
                throw new ArgumentException("Ownership ACK exceeds the bounded sparse window.");
            using var frame = new CanonicalPatchBinaryWriter();
            RuntimeTickInputCanonical.WriteBinding(frame, value.Binding);
            frame.WriteUInt64(value.RetainedThrough);
            frame.WriteInt32(value.SparseRetainedSequences.Count);
            foreach (var sequence in value.SparseRetainedSequences)
            {
                frame.WriteUInt64(sequence);
            }
            writer.WriteBytesAndSize(frame.ToArray());
        }

        public static RuntimeTickInputOwnershipAck ReadRuntimeTickInputOwnershipAck(this NetworkReader reader)
        {
            var frame = new CanonicalPatchBinaryReader(ReadFrame(reader));
            var binding = RuntimeTickInputPacketCodec.ReadBinding(frame);
            var through = frame.ReadUInt64();
            var count = ReadOptionalCount(frame, RuntimeTickInputPacketCodec.MAX_UNITS, 8);
            var sparse = new ulong[count];
            for (var i = 0; i < sparse.Length; i++)
            {
                sparse[i] = frame.ReadUInt64();
            }
            frame.RequireEnd();
            return new RuntimeTickInputOwnershipAck(binding, through, sparse);
        }

        public static void WriteRuntimeTickInputReceiptEnvelope(this NetworkWriter writer, RuntimeTickInputReceiptEnvelope value)
        {
            if (value == null || value.Receipt.Stores.Length > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES)
                throw new ArgumentException("Input receipt exceeds the bounded Store dependency count.");
            var receipt = value.Receipt;
            using var frame = new CanonicalPatchBinaryWriter();
            RuntimeTickInputCanonical.WriteBinding(frame, value.Unit.Binding);
            frame.WriteUInt64(value.Unit.Sequence);
            frame.WriteUInt64(receipt.CommittedThrough);
            frame.WriteByte((byte)receipt.RejectCode);
            frame.WriteInt32(receipt.Stores.Length);
            foreach (var store in receipt.Stores)
            {
                RuntimeCoherentSampleCanonical.WriteStore(frame, store.Store);
                frame.WriteUInt64(store.StoreRevision);
            }
            writer.WriteBytesAndSize(frame.ToArray());
        }

        public static RuntimeTickInputReceiptEnvelope ReadRuntimeTickInputReceiptEnvelope(this NetworkReader reader)
        {
            var frame = new CanonicalPatchBinaryReader(ReadFrame(reader));
            var binding = RuntimeTickInputPacketCodec.ReadBinding(frame);
            var sequence = frame.ReadUInt64();
            var committed = frame.ReadUInt64();
            var code = (RuntimeCommandRejectCode)frame.ReadByte();
            var count = ReadOptionalCount(frame, RuntimeProtocol.MAX_INPUT_RECEIPT_STORES, 17);
            var stores = new RuntimeInputStoreRevision[count];
            var references = new HashSet<NetStoreRef>();
            for (var i = 0; i < stores.Length; i++)
            {
                var name = frame.ReadBytes(29, "receipt Store identity");
                if (name == null)
                    throw new FormatException("Receipt Store identity is missing.");
                var store = new NetStoreRef(new FixedString32Bytes(new UTF8Encoding(false, true).GetString(name)), frame.ReadUInt32());
                if (!store.IsValid || !references.Add(store))
                    throw new FormatException("Receipt requires valid unique Store generations.");
                stores[i] = new RuntimeInputStoreRevision(store, frame.ReadUInt64());
            }
            frame.RequireEnd();
            if (code != RuntimeCommandRejectCode.None && (stores.Length != 0 || committed != 0))
                throw new FormatException("Rejected input cannot advertise a successful publication barrier.");
            return new RuntimeTickInputReceiptEnvelope(new RuntimeTickInputUnitIdentity(binding, sequence), new RuntimeInputReceipt(sequence, committed, code, stores));
        }

        private static byte[] ReadFrame(NetworkReader reader)
        {
            var segment = reader.ReadArraySegmentAndSize();
            if (segment.Array == null || segment.Count == 0 || segment.Count > RuntimeTickInputPacketCodec.MAX_BYTES)
                throw new FormatException("Tick Input requires a bounded non-empty SDK frame.");
            return segment.ToArray();
        }

        private static int ReadOptionalCount(CanonicalPatchBinaryReader reader, int maximum, int minimumElementBytes)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > maximum || count > (reader.Length - reader.Position) / minimumElementBytes)
                throw new FormatException("Tick Input control count exceeds the bounded available data.");
            return count;
        }
    }

    public static class RuntimeTickInputTransportBudget
    {
        public static bool Fits(RuntimeTickInputPacket packet)
        {
            return Transport.active != null && Fits(packet, Transport.active.GetMaxPacketSize(Channels.Unreliable));
        }

        public static bool Fits(RuntimeTickInputPacket packet, int transportPacketBytes)
        {
            if (packet == null || transportPacketBytes <= 0)
                return false;
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(new RtTickInputPacket { Value = packet }, writer);
            return writer.Position <= transportPacketBytes - Batcher.MaxMessageOverhead(transportPacketBytes) && writer.Position + Batcher.MaxMessageOverhead(writer.Position) <= transportPacketBytes;
        }

        public static bool FitsControl<T>(T message, int channel) where T : struct, NetworkMessage
        {
            if (Transport.active == null)
                return false;
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(message, writer);
            return writer.Position <= NetworkMessages.MaxMessageSize(channel);
        }
    }
}
#endif
