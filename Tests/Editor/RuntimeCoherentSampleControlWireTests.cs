#if UNITY_EDITOR && MIRROR
using System;
using DingoGameObjectsCMS.Mirror.Protocol;
using Mirror;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleControlWireTests
    {
        [Test]
        public void WovenControlMessagesPreserveEveryEpochAndSeparateProofKind()
        {
            var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(11, 22, 33, 44), 55);
            var hash = new string('a', 64);
            var decoded = RoundTrip(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, hash) });
            var applied = RoundTrip(new RtCoherentSampleApplied { Value = new RuntimeCoherentAppliedProof(sample, hash) });
            var retired = RoundTrip(new RtCoherentSampleRetired { Stream = sample.Stream, Reason = RuntimeCoherentSampleRetirementReason.AuthorizationChanged });
            Assert.That(decoded.Value.Sample, Is.EqualTo(sample));
            Assert.That(decoded.Value.ManifestHash, Is.EqualTo(hash));
            Assert.That(applied.Value.Sample, Is.EqualTo(sample));
            Assert.That(retired.Stream, Is.EqualTo(sample.Stream));
            Assert.That(retired.Reason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.AuthorizationChanged));
        }

        [Test]
        public void HashLengthLifetimesUnknownReasonsAndTrailingBytesAreRejected()
        {
            var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), 1);
            var bytes = Pack(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) });
            bytes[42] = 0xff;
            Assert.Catch(() => Unpack<RtCoherentSampleDecoded>(bytes));
            bytes = Pack(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) });
            Array.Clear(bytes, 2, 8);
            Assert.Catch(() => Unpack<RtCoherentSampleDecoded>(bytes));
            bytes = Pack(new RtCoherentSampleRetired { Stream = sample.Stream, Reason = RuntimeCoherentSampleRetirementReason.OwnerRetired });
            bytes[bytes.Length - 1] = 255;
            Assert.Catch(() => Unpack<RtCoherentSampleRetired>(bytes));
            bytes = Pack(new RtCoherentSampleApplied { Value = new RuntimeCoherentAppliedProof(sample, new string('a', 64)) });
            Array.Resize(ref bytes, bytes.Length + 1);
            Assert.Throws<FormatException>(() => Unpack<RtCoherentSampleApplied>(bytes));
        }

        [Test]
        public void EveryTruncatedControlPrefixFailsAndDefaultProofCannotBeWritten()
        {
            var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), 1);
            var bytes = Pack(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) });
            for (var length = 2; length < bytes.Length; length++)
            {
                var truncated = new byte[length];
                Array.Copy(bytes, truncated, length);
                Assert.Catch(() => Unpack<RtCoherentSampleDecoded>(truncated), $"Truncated length {length}");
            }
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleDecoded)));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRetired)));
        }

        [Test]
        public void ExplicitBudgetUsesActualWovenHeaderAndBatcherWithoutAnActiveTransport()
        {
            var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), 1);
            var message = new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) };
            var packed = Pack(message).Length;
            var budget = packed + Batcher.MaxMessageOverhead(packed);
            Assert.That(RuntimeCoherentSampleControlTransportBudget.FitsPacket(message, budget), Is.True);
            Assert.That(RuntimeCoherentSampleControlTransportBudget.FitsPacket(message, budget - 1), Is.False);
        }

        private static byte[] Pack<T>(T value) where T : struct, NetworkMessage
        {
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(value, writer);
            return writer.ToArray();
        }
        private static T Unpack<T>(byte[] bytes) where T : struct, NetworkMessage
        {
            using var reader = NetworkReaderPool.Get(bytes);
            Assert.That(reader.ReadUShort(), Is.EqualTo(NetworkMessageId<T>.Id));
            var value = reader.Read<T>();
            Assert.That(reader.Remaining, Is.Zero);
            return value;
        }
        private static T RoundTrip<T>(T value) where T : struct, NetworkMessage => Unpack<T>(Pack(value));
    }
}
#endif
