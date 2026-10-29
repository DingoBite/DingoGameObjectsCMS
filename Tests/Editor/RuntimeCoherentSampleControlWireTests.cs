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

        [Test]
        public void RecoveryAndRetirementControlsPreserveTheirExactNamespaceWithoutPretendingToBeProofs()
        {
            var stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            var request = RoundTrip(new RtCoherentSampleRecovery { Value = new RuntimeCoherentSampleRecoveryRequest(stream, 7, RuntimeCoherentSampleRecoveryReason.MissingBase) });
            var floor = RoundTrip(new RtCoherentSampleRetirement { Value = new RuntimeCoherentSampleRetirement(stream, 99, 7) });
            var initial = RoundTrip(new RtCoherentSampleRetirement { Value = new RuntimeCoherentSampleRetirement(stream, 0, 7) });
            Assert.That(request.Value.Stream, Is.EqualTo(stream));
            Assert.That(request.Value.RequestId, Is.EqualTo(7));
            Assert.That(request.Value.Reason, Is.EqualTo(RuntimeCoherentSampleRecoveryReason.MissingBase));
            Assert.That(floor.Value.Stream, Is.EqualTo(stream));
            Assert.That(floor.Value.RetiredThrough, Is.EqualTo(99));
            Assert.That(floor.Value.RequestId, Is.EqualTo(7));
            Assert.That(initial.Value.RetiredThrough, Is.Zero);
            Assert.That(NetworkMessageId<RtCoherentSampleRecovery>.Id, Is.Not.EqualTo(NetworkMessageId<RtCoherentSampleDecoded>.Id));
        }

        [Test]
        public void RecoveryControlsRejectTruncationUnknownReasonsZeroRequestAndTrailingBytes()
        {
            var stream = new RuntimeCoherentStreamIdentity(1, 2, 3, 4);
            var request = new RtCoherentSampleRecovery { Value = new RuntimeCoherentSampleRecoveryRequest(stream, 1, RuntimeCoherentSampleRecoveryReason.NoProgress) };
            var floor = new RtCoherentSampleRetirement { Value = new RuntimeCoherentSampleRetirement(stream, 2) };
            TruncatedPrefixesFail(request);
            TruncatedPrefixesFail(floor);
            var bytes = Pack(request);
            bytes[bytes.Length - 1] = 255;
            Assert.Catch(() => Unpack<RtCoherentSampleRecovery>(bytes));
            bytes = Pack(request);
            Array.Clear(bytes, 34, 8);
            Assert.Catch(() => Unpack<RtCoherentSampleRecovery>(bytes));
            bytes = Pack(floor);
            Array.Resize(ref bytes, bytes.Length + 1);
            Assert.Throws<FormatException>(() => Unpack<RtCoherentSampleRetirement>(bytes));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRecovery)));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRetirement)));
        }

        private static void TruncatedPrefixesFail<T>(T message) where T : struct, NetworkMessage
        {
            var bytes = Pack(message);
            for (var length = 2; length < bytes.Length; length++)
            {
                var truncated = new byte[length];
                Array.Copy(bytes, truncated, length);
                Assert.Catch(() => Unpack<T>(truncated), $"Truncated {typeof(T).Name}: {length}");
            }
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
