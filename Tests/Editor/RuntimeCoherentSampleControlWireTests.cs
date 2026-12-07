#if UNITY_EDITOR
using System;
using DingoGameObjectsCMS.Protocol;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleControlWireTests
    {
        private const int StreamIdentityBytes = 4 * sizeof(ulong);
        private const int SampleIdentityBytes = StreamIdentityBytes + sizeof(ulong);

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
            bytes[RuntimeWireCodec.HEADER_BYTES + SampleIdentityBytes] = 0xff;
            Assert.Throws<FormatException>(() => Unpack<RtCoherentSampleDecoded>(bytes));
            bytes = Pack(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) });
            Array.Clear(bytes, RuntimeWireCodec.HEADER_BYTES, sizeof(ulong));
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
            TruncatedPrefixesFail(new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) });
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleDecoded)));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRetired)));
        }

        [Test]
        public void ExplicitBudgetUsesActualCmsDatagramHeader()
        {
            var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), 1);
            var message = new RtCoherentSampleDecoded { Value = new RuntimeCoherentDecodedProof(sample, new string('a', 64)) };
            var packed = Pack(message).Length;
            var budget = packed;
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
            Assert.That(RuntimeWireCodec.GetMessageId<RtCoherentSampleRecovery>(), Is.Not.EqualTo(RuntimeWireCodec.GetMessageId<RtCoherentSampleDecoded>()));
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
            Array.Clear(bytes, RuntimeWireCodec.HEADER_BYTES + StreamIdentityBytes, sizeof(ulong));
            Assert.Catch(() => Unpack<RtCoherentSampleRecovery>(bytes));
            bytes = Pack(floor);
            Array.Resize(ref bytes, bytes.Length + 1);
            Assert.Throws<FormatException>(() => Unpack<RtCoherentSampleRetirement>(bytes));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRecovery)));
            Assert.Throws<ArgumentException>(() => Pack(default(RtCoherentSampleRetirement)));
        }

        private static void TruncatedPrefixesFail<T>(T message) where T : struct
        {
            var bytes = Pack(message);
            for (var length = 0; length < bytes.Length; length++)
            {
                var reader = new RuntimeWireReader(new ArraySegment<byte>(bytes, 0, length));
                var hasHeader = RuntimeWireCodec.UnpackId(reader, out var id);
                Assert.That(hasHeader, Is.EqualTo(length >= RuntimeWireCodec.HEADER_BYTES));
                if (hasHeader)
                {
                    Assert.That(id, Is.EqualTo(RuntimeWireCodec.GetMessageId<T>()));
                    Assert.Catch(() => reader.Read<T>(), $"Truncated {typeof(T).Name}: {length}");
                }
            }
        }

        private static byte[] Pack<T>(T value) where T : struct
        {
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(value, writer);
            return writer.ToArray();
        }
        private static T Unpack<T>(byte[] bytes) where T : struct
        {
            var reader = new RuntimeWireReader(bytes);
            Assert.That(RuntimeWireCodec.UnpackId(reader, out var id), Is.True);
            Assert.That(id, Is.EqualTo(RuntimeWireCodec.GetMessageId<T>()));
            var value = reader.Read<T>();
            Assert.That(reader.Remaining, Is.Zero);
            return value;
        }
        private static T RoundTrip<T>(T value) where T : struct => Unpack<T>(Pack(value));
    }
}
#endif
