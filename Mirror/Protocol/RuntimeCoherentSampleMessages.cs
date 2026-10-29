#if MIRROR
using System;
using System.Collections.Generic;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Mirror;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    [Serializable, Preserve]
    public struct RtCoherentSampleFragment : NetworkMessage { public RuntimeCoherentSampleFragment Value; }

    /// <summary>SDK framing only. Authentication, stream admission and confirmed-state proofs belong to the protocol owner.</summary>
    public static class RuntimeCoherentSampleWireSerialization
    {
        public static void WriteRuntimeCoherentSampleFragment(this NetworkWriter writer, RuntimeCoherentSampleFragment value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            writer.WriteULong(value.Sample.Stream.SessionId);
            writer.WriteULong(value.Sample.Stream.CohortId);
            writer.WriteULong(value.Sample.Stream.Incarnation);
            writer.WriteULong(value.Sample.Stream.SubscriptionEpoch);
            writer.WriteULong(value.Sample.Sequence);
            writer.WriteString(value.ManifestHash);
            writer.WriteString(value.EncodedHash);
            writer.WriteInt(value.TotalBytes);
            writer.WriteInt(value.FragmentBytes);
            writer.WriteInt(value.Index);
            writer.WriteBytesAndSize(value.CopyPayload());
        }

        public static RuntimeCoherentSampleFragment ReadRuntimeCoherentSampleFragment(this NetworkReader reader)
        {
            var stream = new RuntimeCoherentStreamIdentity(reader.ReadULong(), reader.ReadULong(), reader.ReadULong(), reader.ReadULong());
            var sample = new RuntimeCoherentSampleIdentity(stream, reader.ReadULong());
            var manifestHash = ReadHash(reader);
            var encodedHash = ReadHash(reader);
            var totalBytes = reader.ReadInt();
            var fragmentBytes = reader.ReadInt();
            var index = reader.ReadInt();
            if (totalBytes <= 0 || totalBytes > RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES || fragmentBytes <= 0 || fragmentBytes > totalBytes)
                throw new FormatException("Coherent fragment declares an invalid bounded partition.");
            var count = ((long)totalBytes + fragmentBytes - 1) / fragmentBytes;
            if (count > RuntimeCoherentSampleFragment.MAX_FRAGMENTS || index < 0 || index >= count)
                throw new FormatException("Coherent fragment index exceeds its bounded partition.");
            var expected = Math.Min(fragmentBytes, totalBytes - checked(index * fragmentBytes));
            var declared = Compression.DecompressVarUInt(reader);
            if (declared != (ulong)expected + 1 || expected > reader.Remaining)
                throw new FormatException("Coherent fragment payload differs from its declared partition.");
            var payload = reader.ReadBytesSegment(expected);
            return new RuntimeCoherentSampleFragment(sample, manifestHash, encodedHash, totalBytes, fragmentBytes, index, payload.ToArray());
        }

        private static string ReadHash(NetworkReader reader)
        {
            // Mirror strings prefix their UTF-8 byte count plus one with ushort. A hash has exactly 64 ASCII bytes.
            if (reader.ReadUShort() != 65 || reader.Remaining < 64)
                throw new FormatException("Coherent fragment requires a bounded canonical hash.");
            var bytes = reader.ReadBytesSegment(64);
            return RuntimeCoherentSampleCanonical.RequireHash(Encoding.ASCII.GetString(bytes.Array, bytes.Offset, bytes.Count), "hash");
        }
    }

    /// <summary>Partition size comes from the actual woven Mirror frame and batching overhead, not a gameplay payload constant.</summary>
    public static class RuntimeCoherentSampleTransportBudget
    {
        public static IReadOnlyList<RuntimeCoherentSampleFragment> Split(RuntimeCoherentSampleIdentity sample, string manifestHash, byte[] encoded)
        {
            if (Transport.active == null)
                throw new InvalidOperationException("Coherent sample fragmentation requires an active transport or an explicit packet budget.");
            return Split(sample, manifestHash, encoded, Transport.active.GetMaxPacketSize(Channels.Unreliable));
        }

        public static IReadOnlyList<RuntimeCoherentSampleFragment> Split(RuntimeCoherentSampleIdentity sample, string manifestHash, byte[] encoded, int transportPacketBytes)
        {
            var payloadBudget = GetPayloadBudget(transportPacketBytes);
            if (payloadBudget <= 0)
                throw new ArgumentException("The transport packet budget cannot contain one coherent sample fragment.", nameof(transportPacketBytes));
            return RuntimeCoherentSampleFragmenter.Split(sample, manifestHash, encoded, payloadBudget);
        }

        public static bool Fits(RuntimeCoherentSampleFragment fragment, int transportPacketBytes)
        {
            if (fragment == null || transportPacketBytes <= 0)
                return false;
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(new RtCoherentSampleFragment { Value = fragment }, writer);
            return FitsPacked(writer.Position, transportPacketBytes);
        }

        public static int GetPayloadBudget(int transportPacketBytes)
        {
            if (transportPacketBytes <= 0)
                return 0;
            var stream = new RuntimeCoherentStreamIdentity(1, 1, 1, 1);
            var hash = new string('0', 64);
            var probe = new RuntimeCoherentSampleFragment(new RuntimeCoherentSampleIdentity(stream, 1), hash, hash, 1, 1, 0, new byte[] { 0 });
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(new RtCoherentSampleFragment { Value = probe }, writer);
            var fixedBytes = writer.Position - probe.PayloadLength - Compression.VarUIntSize((ulong)probe.PayloadLength + 1);
            var low = 0;
            var high = Math.Min(transportPacketBytes, RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES);
            while (low < high)
            {
                var candidate = low + (high - low + 1) / 2;
                var packed = (long)fixedBytes + Compression.VarUIntSize((ulong)candidate + 1) + candidate;
                if (packed <= int.MaxValue && FitsPacked((int)packed, transportPacketBytes))
                    low = candidate;
                else
                    high = candidate - 1;
            }
            return low;
        }

        private static bool FitsPacked(int packedBytes, int transportPacketBytes) => packedBytes <= transportPacketBytes - Batcher.MaxMessageOverhead(transportPacketBytes) && (long)packedBytes + Batcher.MaxMessageOverhead(packedBytes) <= transportPacketBytes;
    }
}
#endif
