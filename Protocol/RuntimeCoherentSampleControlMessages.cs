using System;
using System.Text;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Protocol
{
    [Serializable, Preserve]
    public struct RtCoherentSampleDecoded { [NonSerialized] public RuntimeCoherentDecodedProof Value; }
    [Serializable, Preserve]
    public struct RtCoherentSampleApplied { [NonSerialized] public RuntimeCoherentAppliedProof Value; }
    [Serializable, Preserve]
    public struct RtCoherentSampleRetired { [NonSerialized] public RuntimeCoherentStreamIdentity Stream; public RuntimeCoherentSampleRetirementReason Reason; }
    [Serializable, Preserve]
    public struct RtCoherentSampleRecovery { [NonSerialized] public RuntimeCoherentSampleRecoveryRequest Value; }
    [Serializable, Preserve]
    public struct RtCoherentSampleRetirement { [NonSerialized] public RuntimeCoherentSampleRetirement Value; }

    public static class RuntimeCoherentSampleControlWireSerialization
    {
        public static void WriteRtCoherentSampleRecovery(this RuntimeWireWriter writer, RtCoherentSampleRecovery message)
        {
            if (!message.Value.IsValid)
                throw new ArgumentException("Recovery requires an exact stream, positive request and known reason.");
            WriteStream(writer, message.Value.Stream);
            writer.WriteULong(message.Value.RequestId);
            writer.WriteByte((byte)message.Value.Reason);
        }
        public static RtCoherentSampleRecovery ReadRtCoherentSampleRecovery(this RuntimeWireReader reader)
        {
            var value = new RuntimeCoherentSampleRecoveryRequest(ReadStream(reader), reader.ReadULong(), (RuntimeCoherentSampleRecoveryReason)reader.ReadByte());
            if (!value.IsValid)
                throw new FormatException("Invalid coherent recovery request.");
            RequireEnd(reader);
            return new RtCoherentSampleRecovery { Value = value };
        }
        public static void WriteRtCoherentSampleRetirement(this RuntimeWireWriter writer, RtCoherentSampleRetirement message)
        {
            if (!message.Value.IsValid)
                throw new ArgumentException("Retirement requires an exact stream and a floor or recovery request.");
            WriteStream(writer, message.Value.Stream);
            writer.WriteULong(message.Value.RetiredThrough);
            writer.WriteULong(message.Value.RequestId);
        }
        public static RtCoherentSampleRetirement ReadRtCoherentSampleRetirement(this RuntimeWireReader reader)
        {
            var value = new RuntimeCoherentSampleRetirement(ReadStream(reader), reader.ReadULong(), reader.ReadULong());
            if (!value.IsValid)
                throw new FormatException("Invalid coherent retirement floor.");
            RequireEnd(reader);
            return new RtCoherentSampleRetirement { Value = value };
        }
        public static void WriteRtCoherentSampleDecoded(this RuntimeWireWriter writer, RtCoherentSampleDecoded message) => WriteProof(writer, message.Value.Sample, message.Value.ManifestHash, message.Value.IsValid);
        public static RtCoherentSampleDecoded ReadRtCoherentSampleDecoded(this RuntimeWireReader reader)
        {
            var sample = ReadSample(reader);
            var hash = ReadHash(reader);
            RequireEnd(reader);
            return new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, hash) };
        }
        public static void WriteRtCoherentSampleApplied(this RuntimeWireWriter writer, RtCoherentSampleApplied message) => WriteProof(writer, message.Value.Sample, message.Value.ManifestHash, message.Value.IsValid);
        public static RtCoherentSampleApplied ReadRtCoherentSampleApplied(this RuntimeWireReader reader)
        {
            var sample = ReadSample(reader);
            var hash = ReadHash(reader);
            RequireEnd(reader);
            return new RtCoherentSampleApplied { Value = new RuntimeCoherentAppliedProof(sample, hash) };
        }
        public static void WriteRtCoherentSampleRetired(this RuntimeWireWriter writer, RtCoherentSampleRetired message)
        {
            if (!message.Stream.IsValid || !RuntimeProtocolEnumValidation.IsDefined(message.Reason))
                throw new ArgumentException("A coherent retirement requires an exact stream and known reason.");
            WriteStream(writer, message.Stream);
            writer.WriteByte((byte)message.Reason);
        }
        public static RtCoherentSampleRetired ReadRtCoherentSampleRetired(this RuntimeWireReader reader)
        {
            var stream = ReadStream(reader);
            var reason = (RuntimeCoherentSampleRetirementReason)reader.ReadByte();
            if (!RuntimeProtocolEnumValidation.IsDefined(reason))
                throw new FormatException("A coherent retirement has an unknown reason.");
            RequireEnd(reader);
            return new RtCoherentSampleRetired { Stream = stream, Reason = reason };
        }

        private static void WriteProof(RuntimeWireWriter writer, RuntimeCoherentSampleIdentity sample, string hash, bool valid)
        {
            if (!valid)
                throw new ArgumentException("A coherent proof requires an exact sample and canonical manifest hash.");
            WriteStream(writer, sample.Stream);
            writer.WriteULong(sample.Sequence);
            writer.WriteString(RuntimeCoherentSampleCanonical.RequireHash(hash, nameof(hash)));
        }
        private static void WriteStream(RuntimeWireWriter writer, RuntimeCoherentStreamIdentity stream)
        {
            writer.WriteULong(stream.SessionId);
            writer.WriteULong(stream.CohortId);
            writer.WriteULong(stream.Incarnation);
            writer.WriteULong(stream.SubscriptionEpoch);
        }
        private static RuntimeCoherentStreamIdentity ReadStream(RuntimeWireReader reader) => new(reader.ReadULong(), reader.ReadULong(), reader.ReadULong(), reader.ReadULong());
        private static RuntimeCoherentSampleIdentity ReadSample(RuntimeWireReader reader) => new(ReadStream(reader), reader.ReadULong());
        private static string ReadHash(RuntimeWireReader reader)
        {
            if (reader.ReadUShort() != 65 || reader.Remaining < 64)
                throw new FormatException("A coherent proof requires exactly 64 hash bytes.");
            var bytes = reader.ReadBytesSegment(64);
            return RuntimeCoherentSampleCanonical.RequireHash(Encoding.ASCII.GetString(bytes.Array, bytes.Offset, bytes.Count), "hash");
        }
        private static void RequireEnd(RuntimeWireReader reader)
        {
            if (reader.Remaining != 0)
                throw new FormatException("A coherent control message contains trailing bytes.");
        }
    }

    public static class RuntimeCoherentSampleControlTransportBudget
    {
        public static bool FitsPacket<T>(T message, int maxBytes) where T : struct => maxBytes > 0 && RuntimeWireCodec.Measure(message) <= maxBytes;
    }
}