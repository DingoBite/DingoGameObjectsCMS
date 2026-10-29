using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputPacketCodecTests
    {
        private const int HEADER_FIXED_BYTES = 92;
        private const int ORIGIN_FIXED_BYTES = 40;
        private const int UNIT_BYTES = 20;

        [TestCase("d")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaé")]
        public void ProspectiveUnitSizeMatchesActualFirstExistingAndNewOriginPackets(string storeId)
        {
            var binding = Binding(storeId);
            var whole = Origin(binding, 1, 0, new byte[] { 3, 4, 5 }, Unit(binding, 1, 1, 1, 0), Unit(binding, 1, 2, 2, 0));
            var partial = whole.WithUnits(new[] { whole.Units[0] });
            var first = Packet(binding, 1, 3, 2, partial);
            Assert.That(RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(null, partial.Origin, partial.PayloadLength), Is.EqualTo(RuntimeTickInputPacketCodec.Encode(first).Length));
            var completed = Packet(binding, 1, 3, 2, whole);
            Assert.That(RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(first, whole.Origin, whole.PayloadLength), Is.EqualTo(RuntimeTickInputPacketCodec.Encode(completed).Length));
            var second = Origin(binding, 2, 0, new byte[17], Unit(binding, 2, 3, 1, 0));
            var combined = Packet(binding, 1, 3, 2, partial, second);
            Assert.That(RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(first, second.Origin, second.PayloadLength), Is.EqualTo(RuntimeTickInputPacketCodec.Encode(combined).Length));
            Assert.That(first.Origins.Count, Is.EqualTo(1));
            Assert.That(first.Origins[0].Units.Count, Is.EqualTo(1));
        }

        [Test]
        public void ProspectiveSizeReportsExactProtocolBoundaryWithoutBypassingConstructorLimits()
        {
            var binding = Binding("d");
            var first = Origin(binding, 1, 0, new byte[RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES], Unit(binding, 1, 1, 1, 0));
            var payloadLength = RuntimeTickInputPacketCodec.MAX_BYTES - HEADER_FIXED_BYTES - 1 - 2 * (ORIGIN_FIXED_BYTES + UNIT_BYTES) - first.PayloadLength;
            var second = Origin(binding, 2, 0, new byte[payloadLength], Unit(binding, 2, 2, 1, 0));
            var initial = Packet(binding, 1, 3, 0, first);
            var full = Packet(binding, 1, 3, 0, first, second);
            Assert.That(RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(initial, second.Origin, second.PayloadLength), Is.EqualTo(RuntimeTickInputPacketCodec.MAX_BYTES));
            Assert.That(RuntimeTickInputPacketCodec.Encode(full).Length, Is.EqualTo(RuntimeTickInputPacketCodec.MAX_BYTES));
            var third = Origin(binding, 3, 0, Array.Empty<byte>(), Unit(binding, 3, 3, 1, 0));
            Assert.That(RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(full, third.Origin, third.PayloadLength), Is.GreaterThan(RuntimeTickInputPacketCodec.MAX_BYTES));
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 3, 0, first, second, third));
        }

        [Test]
        public void ProspectiveSizeRejectsForeignBindingAndChangedOriginalPayloadLength()
        {
            var binding = Binding();
            var origin = Origin(binding, 1, 0, new byte[] { 1 }, Unit(binding, 1, 1, 1, 0));
            var packet = Packet(binding, 1, 1, 0, origin);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(packet, new RuntimeTickInputOriginIdentity(Binding("other"), 2), 1));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(packet, origin.Origin, 2));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(null, origin.Origin, -1));
        }

        [Test]
        public void CarriedUnitVariantsKeepOwnedPayloadAndEarlierPacketsIndependent()
        {
            var binding = Binding();
            var payload = new byte[] { 1, 2, 3 };
            var first = Unit(binding, 1, 1, 1, 9);
            var second = Unit(binding, 1, 2, 2, 9, 1);
            var original = Origin(binding, 1, 9, payload, first, second);
            var earlier = Packet(binding, 1, 2, 2, original);
            var before = RuntimeTickInputPacketCodec.Encode(earlier);
            var selected = new[] { second };
            var repaired = original.WithUnits(selected);
            var restored = repaired.WithUnits(new[] { first, second });
            payload[0] = 77;
            selected[0] = default;
            original.Payload[0] = 88;
            repaired.Payload[0] = 99;
            CollectionAssert.AreEqual(before, RuntimeTickInputPacketCodec.Encode(earlier));
            CollectionAssert.AreEqual(before, RuntimeTickInputPacketCodec.Encode(Packet(binding, 1, 2, 2, restored)));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, repaired.Payload);
            Assert.That(repaired.Units[0].Descriptor.Unit, Is.EqualTo(second.Descriptor.Unit));
            Assert.That(repaired.FirstUnitSequence, Is.EqualTo(1));
            Assert.That(repaired.LastUnitSequence, Is.EqualTo(2));
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeTickInputWireUnit>)repaired.Units)[0] = default);
        }

        [TestCase("origin")]
        [TestCase("tick")]
        [TestCase("range")]
        [TestCase("group")]
        [TestCase("sequence")]
        public void CarriedUnitVariantsValidateProvenanceRangeAndUniqueness(string violation)
        {
            var binding = Binding();
            var first = Unit(binding, 1, 1, 1, 9);
            var original = Origin(binding, 1, 9, new byte[] { 42 }, first, Unit(binding, 1, 2, 2, 9));
            var invalid = violation switch
            {
                "origin" => new[] { Unit(binding, 2, 2, 2, 9) },
                "tick" => new[] { Unit(binding, 1, 2, 2, 10) },
                "range" => new[] { Unit(binding, 1, 3, 2, 9) },
                "group" => new[] { first, Unit(binding, 1, 2, 1, 9) },
                _ => new[] { first, Unit(binding, 1, 1, 2, 9) }
            };
            Assert.Throws<ArgumentException>(() => original.WithUnits(invalid));
            Assert.That(original.Units.Count, Is.EqualTo(2));
            CollectionAssert.AreEqual(new byte[] { 42 }, original.Payload);
        }

        [Test]
        public void PayloadWriterPreservesLengthFramingAndNeverExposesSharedBytes()
        {
            var binding = Binding();
            var original = Origin(binding, 1, 0, new byte[] { 3, 4 }, Unit(binding, 1, 1, 1, 0));
            var carried = original.WithUnits(original.Units);
            using var writer = new CanonicalPatchBinaryWriter();
            carried.WritePayloadTo(writer);
            var encoded = writer.ToArray();
            var reader = new CanonicalPatchBinaryReader(encoded);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, reader.ReadBytes(2, "test"));
            reader.RequireEnd();
            encoded[encoded.Length - 1] = 99;
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, original.Payload);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, carried.Payload);
            Assert.Throws<ArgumentNullException>(() => carried.WritePayloadTo(null));
        }

        [Test]
        public void RoundTripPreservesPacketOriginUnitAndRequiredPredecessorNamespaces()
        {
            var binding = Binding();
            var first = Origin(binding, 7, 0, new byte[] { 9, 8, 7 }, Unit(binding, 7, 10, 1, 0), Unit(binding, 7, 11, 2, 0, 8));
            var second = Origin(binding, 8, 1, new byte[] { 6 }, Unit(binding, 8, 12, 2, 1, 11));
            var packet = Packet(binding, 99, 12, 12, first, second);
            var bytes = RuntimeTickInputPacketCodec.Encode(packet);
            var decoded = RuntimeTickInputPacketCodec.Decode(bytes);
            Assert.That(decoded.Identity, Is.EqualTo(packet.Identity));
            Assert.That(decoded.CommandTypeId, Is.EqualTo(1));
            Assert.That(decoded.ProducedThrough, Is.EqualTo(12));
            Assert.That(decoded.RequiredFrontier, Is.EqualTo(12));
            Assert.That(decoded.Origins.Count, Is.EqualTo(2));
            Assert.That(decoded.Origins[0].Origin.Sequence, Is.EqualTo(7));
            Assert.That(decoded.Origins[0].ClientTick, Is.Zero);
            Assert.That(decoded.Origins[0].Units[1].Descriptor.Unit.Sequence, Is.EqualTo(11));
            Assert.That(decoded.Origins[0].Units[1].PreviousRequiredUnitSequence, Is.EqualTo(8));
            Assert.That(decoded.Origins[1].Units[0].PreviousRequiredUnitSequence, Is.EqualTo(11));
            CollectionAssert.AreEqual(first.Payload, decoded.Origins[0].Payload);
            CollectionAssert.AreEqual(bytes, RuntimeTickInputPacketCodec.Encode(decoded));
        }

        [TestCase("d")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaé")]
        public void MeasuredBytesMatchActualEncodingIncludingMaximumUtf8StoreIdentity(string storeId)
        {
            var binding = Binding(storeId);
            var origin = Origin(binding, 1, 0, new byte[] { 5, 6 }, Unit(binding, 1, 1, 1, 0), Unit(binding, 1, 2, 2, 0));
            var packet = Packet(binding, 1, 2, 2, origin);
            var bytes = RuntimeTickInputPacketCodec.Encode(packet);
            var expected = HEADER_FIXED_BYTES + Encoding.UTF8.GetByteCount(storeId) + ORIGIN_FIXED_BYTES + 2 + 2 * UNIT_BYTES;
            Assert.That(bytes.Length, Is.EqualTo(expected));
            Assert.That(packet.EncodedBytes, Is.EqualTo(expected));
            Assert.That(RuntimeTickInputPacketCodec.Measure(packet), Is.EqualTo(expected));
            Assert.That(RuntimeTickInputPacketCodec.Decode(bytes).Identity.Binding.Actor.Store.StoreId.ToString(), Is.EqualTo(storeId));
            if (storeId.Length > 1)
                Assert.That(Encoding.UTF8.GetByteCount(storeId), Is.EqualTo(29));
        }

        [Test]
        public void CallerMutationAndReturnedPayloadMutationCannotAlterBufferedOrDecodedOrigin()
        {
            var binding = Binding();
            var payload = new byte[] { 1, 2, 3 };
            var units = new[] { Unit(binding, 1, 1, 1, 0) };
            var origin = Origin(binding, 1, 0, payload, units);
            var origins = new[] { origin };
            var packet = Packet(binding, 1, 1, 0, origins);
            var before = RuntimeTickInputPacketCodec.Encode(packet);
            payload[0] = 99;
            units[0] = default;
            origins[0] = null;
            var exposed = origin.Payload;
            exposed[0] = 88;
            CollectionAssert.AreEqual(before, RuntimeTickInputPacketCodec.Encode(packet));
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeTickInputWireUnit>)origin.Units)[0] = default);
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeTickInputOriginBundle>)packet.Origins)[0] = null);
            var decoded = RuntimeTickInputPacketCodec.Decode(before);
            before[before.Length - 1] ^= 0xff;
            Assert.That(decoded.Origins[0].Payload[0], Is.EqualTo(1));
            Assert.That(decoded.Origins[0].Units[0].PreviousRequiredUnitSequence, Is.Zero);
        }

        [Test]
        public void OriginalTypedTwoTapTraceSurvivesNewPacketWithoutChangingUnitOrAimProvenance()
        {
            var registry = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var context = new RuntimeCommandSchemaTestContext();
            var binding = Binding();
            var command = new GameRuntimeCommand();
            var source = new RuntimeInputConsumptionTestCommand { Actor = 1, Motion = new RuntimeInputConsumptionTestMotion { Axes = 3, Look = 5 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, 31, 100), new(RuntimeInputConsumptionTestTransitionKind.Release, 32, 100), new(RuntimeInputConsumptionTestTransitionKind.Press, 41, 101), new(RuntimeInputConsumptionTestTransitionKind.Release, 42, 101) } };
            command.AddOrReplace(source);
            var payload = registry.Encode(command, context, out var typeId);
            var original = Origin(binding, 1, 101, payload, Unit(binding, 1, 1, 1, 101), Unit(binding, 1, 2, 2, 101));
            var packet = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 1), typeId, 2, 2, new[] { original });
            source.Motion = default;
            source.Transitions.Clear();
            var repair = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 5), typeId, 2, 2, new[] { new RuntimeTickInputOriginBundle(original.Origin, 101, original.Payload, new[] { original.Units[1] }, original.FirstUnitSequence, original.LastUnitSequence) });
            var firstDecoded = RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(packet));
            var repaired = RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(repair));
            Assert.That(repaired.Origins[0].Units.Count, Is.EqualTo(1));
            Assert.That(repaired.Origins[0].FirstUnitSequence, Is.EqualTo(1));
            Assert.That(repaired.Origins[0].LastUnitSequence, Is.EqualTo(2));
            Assert.That(repaired.Origins[0].Units[0].Descriptor.Unit, Is.EqualTo(firstDecoded.Origins[0].Units[1].Descriptor.Unit));
            var restored = registry.Decode(typeId, repaired.Origins[0].Payload, context).Get<RuntimeInputConsumptionTestCommand>();
            Assert.That(restored.Motion.Axes, Is.EqualTo(3));
            Assert.That(restored.Transitions.Count, Is.EqualTo(4));
            for (var i = 0; i < restored.Transitions.Count; i++)
            {
                Assert.That(restored.Transitions[i].Kind, Is.EqualTo(i % 2 == 0 ? RuntimeInputConsumptionTestTransitionKind.Press : RuntimeInputConsumptionTestTransitionKind.Release));
                Assert.That(restored.Transitions[i].Aim, Is.EqualTo(new[] { 31, 32, 41, 42 }[i]));
                Assert.That(restored.Transitions[i].OriginalTick, Is.EqualTo(i < 2 ? 100UL : 101UL));
            }
            Assert.That(restored.Executor, Is.Null);
        }

        [Test]
        public void FieldlessTypedOccurrenceRoundTripsAnEmptyCanonicalCommandPayload()
        {
            var registry = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            var context = new RuntimeCommandSchemaTestContext();
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputConsumptionSignalTestCommand());
            var payload = registry.Encode(command, context, out var typeId);
            Assert.That(payload, Is.Empty);
            var binding = Binding();
            var packet = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 1), typeId, 1, 1, new[] { Origin(binding, 1, 0, payload, Unit(binding, 1, 1, 1, 0)) });
            var decoded = RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(packet));
            Assert.That(decoded.Origins[0].Payload, Is.Empty);
            Assert.That(registry.Decode(typeId, decoded.Origins[0].Payload, context).Get<RuntimeInputConsumptionSignalTestCommand>().Executor, Is.Null);
        }

        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(int.MaxValue)]
        [TestCase(257)]
        public void MalformedOriginCountsRejectBeforeAllocatingRequestedArrays(int count)
        {
            var bytes = Bytes();
            WriteInt32(bytes, HEADER_FIXED_BYTES + 1 - 4, count);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(int.MaxValue)]
        [TestCase(1025)]
        public void MalformedUnitCountsRejectBeforeAllocatingRequestedArrays(int count)
        {
            var bytes = Bytes();
            WriteInt32(bytes, HEADER_FIXED_BYTES + 1 + 36 + 1, count);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void EveryTruncatedPrefixAndTrailingBytesRejectWithoutPublishingAPartialPacket()
        {
            var bytes = Bytes();
            for (var length = 0; length < bytes.Length; length++)
            {
                var prefix = new byte[length];
                Buffer.BlockCopy(bytes, 0, prefix, 0, length);
                Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(prefix), $"Truncated length {length}.");
            }
            var trailing = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, trailing, 0, bytes.Length);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(trailing));
        }

        [Test]
        public void InvalidUtf8StoreIdentityAndOversizedOrNullPayloadLengthsReject()
        {
            var bytes = Bytes();
            bytes[40] = 0xc0;
            Assert.Throws<DecoderFallbackException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteInt32(bytes, 36, 30);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteInt32(bytes, HEADER_FIXED_BYTES + 1 + 32, RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES + 1);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteInt32(bytes, HEADER_FIXED_BYTES + 1 + 32, -1);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [TestCase(4)]
        [TestCase(12)]
        [TestCase(20)]
        [TestCase(28)]
        [TestCase(53)]
        [TestCase(61)]
        public void MalformedZeroLifetimeOrPacketSequenceCannotBecomeAValidIdentity(int offset)
        {
            var bytes = Bytes();
            WriteUInt64(bytes, offset, 0);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void UnknownFormatAndInconsistentProducedOrRequiredFrontiersReject()
        {
            var bytes = Bytes();
            WriteInt32(bytes, 0, 999);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteUInt64(bytes, 73, 0);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteUInt64(bytes, 81, 2);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void SameOrFutureRequiredPredecessorAndMalformedUnitIdentityReject()
        {
            var bytes = Bytes();
            var unitOffset = HEADER_FIXED_BYTES + 1 + ORIGIN_FIXED_BYTES + 1;
            WriteUInt64(bytes, unitOffset + 12, 1);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteUInt64(bytes, unitOffset, 0);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteInt32(bytes, unitOffset + 8, 0);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void ContradictoryBundleProvenanceDuplicateGroupsAndDuplicatePacketUnitsReject()
        {
            var binding = Binding();
            var unit = Unit(binding, 1, 1, 1, 0);
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 1, new byte[0], unit));
            Assert.Throws<ArgumentException>(() => Origin(binding, 2, 0, new byte[0], unit));
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 0, new byte[0], default(RuntimeTickInputWireUnit)));
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 0, new byte[0], unit, Unit(binding, 1, 2, 1, 0)));
            var origin = Origin(binding, 1, 0, new byte[0], unit);
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 1, 0, origin, origin));
            var duplicateUnit = Origin(binding, 2, 0, new byte[0], Unit(binding, 2, 1, 1, 0));
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 1, 0, origin, duplicateUnit));
            var foreign = Binding("foreign");
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 1, 0, Origin(foreign, 1, 0, new byte[0], Unit(foreign, 1, 1, 1, 0))));
        }

        [Test]
        public void DuplicateOriginOrUnitIdsInReceivedFrameCannotSilentlyOverwriteEarlierRecords()
        {
            var binding = Binding();
            var first = Origin(binding, 1, 0, new byte[] { 1 }, Unit(binding, 1, 1, 1, 0));
            var second = Origin(binding, 2, 0, new byte[] { 2 }, Unit(binding, 2, 2, 1, 0));
            var packet = Packet(binding, 1, 2, 0, first, second);
            var secondOffset = HEADER_FIXED_BYTES + 1 + ORIGIN_FIXED_BYTES + 1 + UNIT_BYTES;
            var bytes = RuntimeTickInputPacketCodec.Encode(packet);
            WriteUInt64(bytes, secondOffset, 1);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = RuntimeTickInputPacketCodec.Encode(packet);
            WriteUInt64(bytes, secondOffset + ORIGIN_FIXED_BYTES + 1, 1);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void ExactMaximumProtocolBytesRoundTripAndOneAdditionalByteRejects()
        {
            var binding = Binding();
            var firstPayload = new byte[RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES];
            var remaining = RuntimeTickInputPacketCodec.MAX_BYTES - HEADER_FIXED_BYTES - 1 - 2 * (ORIGIN_FIXED_BYTES + UNIT_BYTES) - firstPayload.Length;
            var secondPayload = new byte[remaining];
            var first = Origin(binding, 1, 0, firstPayload, Unit(binding, 1, 1, 1, 0));
            var second = Origin(binding, 2, 0, secondPayload, Unit(binding, 2, 2, 1, 0));
            var packet = Packet(binding, 1, 2, 0, first, second);
            var bytes = RuntimeTickInputPacketCodec.Encode(packet);
            Assert.That(bytes.Length, Is.EqualTo(RuntimeTickInputPacketCodec.MAX_BYTES));
            Assert.That(RuntimeTickInputPacketCodec.Decode(bytes).EncodedBytes, Is.EqualTo(bytes.Length));
            var tooLarge = new byte[RuntimeTickInputPacketCodec.MAX_BYTES + 1];
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(tooLarge));
            second = Origin(binding, 2, 0, new byte[remaining + 1], Unit(binding, 2, 2, 1, 0));
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 2, 0, first, second));
        }

        [Test]
        public void OriginAndPacketBoundariesRejectEmptyOrOverLimitCollections()
        {
            var binding = Binding();
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 0, Array.Empty<byte>()));
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 0, new byte[RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES + 1], Unit(binding, 1, 1, 1, 0)));
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 1, 0));
            var origins = new RuntimeTickInputOriginBundle[RuntimeTickInputPacketCodec.MAX_ORIGINS + 1];
            for (var i = 0; i < origins.Length; i++)
            {
                var sequence = (ulong)i + 1;
                origins[i] = Origin(binding, sequence, 0, Array.Empty<byte>(), Unit(binding, sequence, sequence, 1, 0));
            }
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, (ulong)origins.Length, 0, origins));
            var maximum = new RuntimeTickInputOriginBundle[RuntimeTickInputPacketCodec.MAX_ORIGINS];
            Array.Copy(origins, maximum, maximum.Length);
            var packet = Packet(binding, 1, (ulong)maximum.Length, 0, maximum);
            Assert.That(RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(packet)).Origins.Count, Is.EqualTo(maximum.Length));
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(null));
            Assert.Throws<ArgumentNullException>(() => RuntimeTickInputPacketCodec.Encode(null));
        }

        [Test]
        public void TotalUnitBudgetIsEnforcedAcrossOriginsWithoutRestrictingOneAtomicGroup()
        {
            var binding = Binding();
            var origins = new RuntimeTickInputOriginBundle[2];
            for (var i = 0; i < origins.Length; i++)
            {
                var units = new RuntimeTickInputWireUnit[RuntimeTickInputPacketCodec.MAX_UNITS / 2];
                for (var j = 0; j < units.Length; j++)
                {
                    var sequence = (ulong)(i * units.Length + j + 1);
                    units[j] = Unit(binding, (ulong)i + 1, sequence, (uint)j + 1, 0);
                }
                origins[i] = Origin(binding, (ulong)i + 1, 0, Array.Empty<byte>(), units);
            }
            var packet = Packet(binding, 1, RuntimeTickInputPacketCodec.MAX_UNITS, 0, origins);
            var decoded = RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(packet));
            Assert.That(decoded.Origins[0].Units.Count + decoded.Origins[1].Units.Count, Is.EqualTo(RuntimeTickInputPacketCodec.MAX_UNITS));
            var third = Origin(binding, 3, 0, Array.Empty<byte>(), Unit(binding, 3, RuntimeTickInputPacketCodec.MAX_UNITS + 1, 1, 0));
            Assert.Throws<ArgumentException>(() => Packet(binding, 2, RuntimeTickInputPacketCodec.MAX_UNITS + 1, 0, origins[0], origins[1], third));
        }

        [Test]
        public void PartialRepairKeepsIssuedRangeAndDisjointCarriedUnitsCannotHideOverlappingAllocations()
        {
            var binding = Binding();
            var first = new RuntimeTickInputOriginBundle(new RuntimeTickInputOriginIdentity(binding, 1), 0, Array.Empty<byte>(), new[] { Unit(binding, 1, 1, 1, 0) }, 1, 3);
            var overlapping = new RuntimeTickInputOriginBundle(new RuntimeTickInputOriginIdentity(binding, 2), 0, Array.Empty<byte>(), new[] { Unit(binding, 2, 4, 1, 0) }, 3, 4);
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 4, 0, first, overlapping));
            Assert.Throws<ArgumentException>(() => Packet(binding, 1, 2, 0, first));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOriginBundle(first.Origin, 0, Array.Empty<byte>(), first.Units, 2, 3));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOriginBundle(first.Origin, 0, Array.Empty<byte>(), first.Units, 1, RuntimeTickInputPacketCodec.MAX_UNITS + 1));
            var after = new RuntimeTickInputOriginBundle(new RuntimeTickInputOriginIdentity(binding, 2), 0, Array.Empty<byte>(), new[] { Unit(binding, 2, 4, 1, 0) }, 4, 4);
            var decoded = RuntimeTickInputPacketCodec.Decode(RuntimeTickInputPacketCodec.Encode(Packet(binding, 1, 4, 0, first, after)));
            Assert.That(decoded.Origins[0].LastUnitSequence, Is.EqualTo(3));
            Assert.That(decoded.Origins[1].FirstUnitSequence, Is.EqualTo(4));
        }

        [Test]
        public void WireCannotUseZeroRangeAsConstructorInferenceOrTruncateAnIssuedRangeAroundCarriedUnit()
        {
            var bytes = Bytes();
            WriteUInt64(bytes, HEADER_FIXED_BYTES + 1 + 16, 0);
            WriteUInt64(bytes, HEADER_FIXED_BYTES + 1 + 24, 0);
            Assert.Throws<FormatException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
            bytes = Bytes();
            WriteUInt64(bytes, HEADER_FIXED_BYTES + 1 + 16, 2);
            WriteUInt64(bytes, HEADER_FIXED_BYTES + 1 + 24, 2);
            Assert.Throws<ArgumentException>(() => RuntimeTickInputPacketCodec.Decode(bytes));
        }

        [Test]
        public void SingleOriginCarriesFullUnitBudgetAndStillRejectsDuplicateAndForeignUnits()
        {
            var binding = Binding();
            var units = new RuntimeTickInputWireUnit[RuntimeTickInputPacketCodec.MAX_UNITS];
            for (var i = 0; i < units.Length; i++)
            {
                units[i] = Unit(binding, 1, (ulong)i + 1, (uint)i + 1, 7);
            }
            var origin = Origin(binding, 1, 7, Array.Empty<byte>(), units);
            var packet = Packet(binding, 1, (ulong)units.Length, 0, origin);
            var encoded = RuntimeTickInputPacketCodec.Encode(packet);
            var decoded = RuntimeTickInputPacketCodec.Decode(encoded);
            Assert.That(decoded.Origins.Count, Is.EqualTo(1));
            Assert.That(decoded.Origins[0].Units.Count, Is.EqualTo(units.Length));
            CollectionAssert.AreEqual(encoded, RuntimeTickInputPacketCodec.Encode(decoded));
            Assert.Throws<ArgumentException>(() => Packet(binding, 2, (ulong)units.Length - 1, 0, origin));
            Assert.Throws<ArgumentException>(() => Packet(Binding("foreign"), 2, (ulong)units.Length, 0, origin));
            units[1] = units[0];
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 7, Array.Empty<byte>(), units));
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 7, Array.Empty<byte>(), Unit(binding, 2, 1, 1, 7)));
            Assert.Throws<ArgumentException>(() => Origin(binding, 1, 7, Array.Empty<byte>(), Unit(binding, 1, 1, 1, 8)));
        }

        private static RuntimeTickInputBindingIdentity Binding(string store = "d") => new(1, 2, 3, 4, new NetObjectRef(new NetStoreRef(new FixedString32Bytes(store), 1), 1), 5);
        private static RuntimeTickInputWireUnit Unit(RuntimeTickInputBindingIdentity binding, ulong origin, ulong sequence, uint group, ulong tick, ulong previousRequired = 0) => new(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(binding, sequence), new RuntimeTickInputOriginIdentity(binding, origin), group, tick), previousRequired);
        private static RuntimeTickInputOriginBundle Origin(RuntimeTickInputBindingIdentity binding, ulong origin, ulong tick, byte[] payload, params RuntimeTickInputWireUnit[] units) => new(new RuntimeTickInputOriginIdentity(binding, origin), tick, payload, units);
        private static RuntimeTickInputPacket Packet(RuntimeTickInputBindingIdentity binding, ulong packet, ulong produced, ulong required, params RuntimeTickInputOriginBundle[] origins) => new(new RuntimeTickInputPacketIdentity(binding, packet), 1, produced, required, origins);
        private static byte[] Bytes()
        {
            var binding = Binding();
            return RuntimeTickInputPacketCodec.Encode(Packet(binding, 1, 1, 0, Origin(binding, 1, 0, new byte[] { 1 }, Unit(binding, 1, 1, 1, 0))));
        }
        private static void WriteInt32(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, sizeof(int)), value);
        private static void WriteUInt64(byte[] bytes, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset, sizeof(ulong)), value);
    }
}
