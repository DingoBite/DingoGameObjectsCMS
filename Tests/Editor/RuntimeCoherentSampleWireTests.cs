#if UNITY_EDITOR
using System;
using DingoGameObjectsCMS.Protocol;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleWireTests
    {
        [Test]
        public void WovenFragmentPreservesPartitionIdentityAndOwnsItsPayload()
        {
            var input = RuntimeCoherentSampleFragmenter.Split(Sample(), Hash(), new byte[] { 1, 2, 3, 4, 5 }, 3)[1];
            var output = RoundTrip(input);
            Assert.That(output.Sample, Is.EqualTo(input.Sample));
            Assert.That(output.ManifestHash, Is.EqualTo(input.ManifestHash));
            Assert.That(output.EncodedHash, Is.EqualTo(input.EncodedHash));
            Assert.That(output.TotalBytes, Is.EqualTo(5));
            Assert.That(output.FragmentBytes, Is.EqualTo(3));
            Assert.That(output.Index, Is.EqualTo(1));
            CollectionAssert.AreEqual(new byte[] { 4, 5 }, output.CopyPayload());
            var copy = output.CopyPayload();
            copy[0] = 99;
            Assert.That(output.CopyPayload()[0], Is.EqualTo(4));
        }

        [TestCase(240)]
        [TestCase(1200)]
        [TestCase(65536)]
        public void ExplicitPacketBudgetIncludesCmsDatagramHeaderAndIsMaximal(int packetBytes)
        {
            var capacity = RuntimeCoherentSampleTransportBudget.GetPayloadBudget(packetBytes);
            Assert.That(capacity, Is.GreaterThan(0));
            var fragments = RuntimeCoherentSampleTransportBudget.Split(Sample(), Hash(), new byte[capacity * 2 + 1], packetBytes);
            Assert.That(fragments.Count, Is.EqualTo(3));
            foreach (var fragment in fragments)
            {
                Assert.That(RuntimeCoherentSampleTransportBudget.Fits(fragment, packetBytes), Is.True);
                Assert.That(RoundTrip(fragment).PayloadLength, Is.EqualTo(fragment.PayloadLength));
            }
            var oversized = RuntimeCoherentSampleFragmenter.Split(Sample(), Hash(), new byte[capacity + 1], capacity + 1)[0];
            Assert.That(RuntimeCoherentSampleTransportBudget.Fits(oversized, packetBytes), Is.False);
        }

        [Test]
        public void MissingTransportAndInsufficientEnvelopeBudgetDoNotInventGameLimits()
        {
            Assert.That(RuntimeCoherentSampleTransportBudget.GetPayloadBudget(1), Is.Zero);
            Assert.That(RuntimeCoherentSampleTransportBudget.GetPayloadBudget(0), Is.Zero);
            Assert.Throws<ArgumentException>(() => RuntimeCoherentSampleTransportBudget.Split(Sample(), Hash(), new byte[] { 1 }, 1));
            Assert.That(RuntimeCoherentSampleTransportBudget.Fits(null, 1200), Is.False);
        }

        [TestCase(0, 1, 0)]
        [TestCase(3, 0, 0)]
        [TestCase(3, 4, 0)]
        [TestCase(3, 2, 2)]
        [TestCase(3, 2, -1)]
        [TestCase(65536, 1, 0)]
        public void WovenReaderRejectsInvalidPartitionsBeforePayloadAllocation(int total, int partition, int index)
        {
            Assert.Throws<FormatException>(() => Read(Raw(total, partition, index, new byte[] { 1 })));
        }

        [Test]
        public void WovenReaderRejectsMissingAndMismatchedPayloadsAndInvalidHashes()
        {
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, null)));
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, Array.Empty<byte>())));
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, new byte[] { 1, 2 })));
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, new byte[] { 1 }, "invalid")));
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, new byte[] { 1 }, declaredLength: int.MaxValue)));
            Assert.Throws<FormatException>(() => Read(Raw(3, 2, 1, Array.Empty<byte>(), declaredLength: 1)));
        }

        public static RuntimeCoherentSampleFragment RoundTrip(RuntimeCoherentSampleFragment value)
        {
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtCoherentSampleFragment { Value = value }, writer);
            return Read(writer.ToArray());
        }

        private static RuntimeCoherentSampleFragment Read(byte[] bytes)
        {
            var reader = new RuntimeWireReader(bytes);
            Assert.That(RuntimeWireCodec.UnpackId(reader, out var id), Is.True);
            Assert.That(id, Is.EqualTo(RuntimeWireCodec.GetMessageId<RtCoherentSampleFragment>()));
            var result = reader.Read<RtCoherentSampleFragment>().Value;
            Assert.That(reader.Remaining, Is.Zero);
            return result;
        }

        private static byte[] Raw(int total, int partition, int index, byte[] payload, string manifestHash = null, int? declaredLength = null)
        {
            using var writer = new RuntimeWireWriter();
            writer.WriteUShort(RuntimeWireCodec.VERSION);
            writer.WriteUShort(RuntimeWireCodec.GetMessageId<RtCoherentSampleFragment>());
            writer.WriteGuid(Guid.Empty);
            writer.WriteULong(0);
            var sample = Sample();
            writer.WriteULong(sample.Stream.SessionId);
            writer.WriteULong(sample.Stream.CohortId);
            writer.WriteULong(sample.Stream.Incarnation);
            writer.WriteULong(sample.Stream.SubscriptionEpoch);
            writer.WriteULong(sample.Sequence);
            writer.WriteString(manifestHash ?? Hash());
            writer.WriteString(Hash());
            writer.WriteInt(total);
            writer.WriteInt(partition);
            writer.WriteInt(index);
            if (declaredLength.HasValue)
            {
                writer.WriteInt(declaredLength.Value);
                writer.WriteBytes(payload, 0, payload.Length);
            }
            else
                writer.WriteBytesAndSize(payload);
            return writer.ToArray();
        }

        private static RuntimeCoherentSampleIdentity Sample() => new(new RuntimeCoherentStreamIdentity(7, 8, 9, 10), 11);
        private static string Hash() => new('a', 64);
    }
}
#endif
