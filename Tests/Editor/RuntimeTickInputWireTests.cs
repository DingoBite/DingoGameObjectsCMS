#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Mirror;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputWireTests
    {
        [Test]
        public void ActualWovenPacketRoundTripPreservesEpochsPartialOriginRangeAndGeneratedCommandBytes()
        {
            var binding = Binding();
            var origin = new RuntimeTickInputOriginIdentity(binding, 7);
            var unit = new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(binding, 11), origin, 2, 0), 8);
            var bundle = new RuntimeTickInputOriginBundle(origin, 0, new byte[] { 0, 1, 2 }, new[] { unit }, 10, 11);
            var packet = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 5), 1, 11, 11, new[] { bundle });
            var restored = RoundTrip(new RtTickInputPacket { Value = packet }).Value;
            Assert.That(restored.Identity, Is.EqualTo(packet.Identity));
            Assert.That(restored.Origins[0].FirstUnitSequence, Is.EqualTo(10));
            Assert.That(restored.Origins[0].LastUnitSequence, Is.EqualTo(11));
            Assert.That(restored.Origins[0].Units[0].Descriptor.Unit.Binding, Is.EqualTo(binding));
            Assert.That(restored.Origins[0].Units[0].PreviousRequiredUnitSequence, Is.EqualTo(8));
            CollectionAssert.AreEqual(bundle.Payload, restored.Origins[0].Payload);
        }

        [Test]
        public void ActualWovenOwnershipAckPreservesSparseCustodyWithoutConvertingToTerminalProof()
        {
            var ack = new RuntimeTickInputOwnershipAck(Binding(), 2, new ulong[] { 9, 4 });
            var restored = RoundTrip(new RtTickInputOwnership { Value = ack }).Value;
            Assert.That(restored.Binding, Is.EqualTo(ack.Binding));
            Assert.That(restored.RetainedThrough, Is.EqualTo(2));
            CollectionAssert.AreEqual(new ulong[] { 4, 9 }, restored.SparseRetainedSequences);
            Assert.That(restored.Retains(new RuntimeTickInputUnitIdentity(Binding(), 3)), Is.False);
            Assert.That(restored.Retains(new RuntimeTickInputUnitIdentity(Binding(registrationEpoch: 8), 4)), Is.False);
        }

        [Test]
        public void ActualWovenSuccessReceiptCanFinishUnitElevenWhileItsCumulativePrefixIsStillZero()
        {
            var binding = Binding();
            var unit = new RuntimeTickInputUnitIdentity(binding, 11);
            var store = new NetStoreRef(new FixedString32Bytes("domain"), 3);
            var original = new RuntimeTickInputReceiptEnvelope(unit, new RuntimeInputReceipt(11, 0, RuntimeCommandRejectCode.None, new[] { new RuntimeInputStoreRevision(store, 0) }));
            var restored = RoundTrip(new RtTickInputReceipt { Value = original }).Value;
            Assert.That(restored.Unit, Is.EqualTo(unit));
            Assert.That(restored.Receipt.Accepted, Is.True);
            Assert.That(restored.Receipt.CommittedThrough, Is.Zero);
            Assert.That(restored.Receipt.Stores[0].Store, Is.EqualTo(store));
            Assert.That(restored.Receipt.Stores[0].StoreRevision, Is.Zero);
            var exposed = restored.Receipt.Stores;
            exposed[0] = default;
            Assert.That(restored.Receipt.Stores[0].Store.IsValid, Is.True);
        }

        [Test]
        public void ActualWovenRejectAndRetiredControlKeepExactUnitAndRegistrationEpoch()
        {
            var binding = Binding();
            var rejection = new RuntimeTickInputReceiptEnvelope(new RuntimeTickInputUnitIdentity(binding, 11), new RuntimeInputReceipt(11, 0, RuntimeCommandRejectCode.ValidationFailed, null));
            var receipt = RoundTrip(new RtTickInputReceipt { Value = rejection }).Value;
            Assert.That(receipt.Unit.Sequence, Is.EqualTo(11));
            Assert.That(receipt.Receipt.Accepted, Is.False);
            Assert.That(receipt.Receipt.Stores, Is.Empty);
            var retired = RoundTrip(new RtTickInputRetired { Binding = binding, Reason = RuntimeTickInputBindingRetirementReason.RepairExpired });
            Assert.That(retired.Binding, Is.EqualTo(binding));
            Assert.That(retired.Binding, Is.Not.EqualTo(Binding(registrationEpoch: 8)));
            Assert.That(retired.Reason, Is.EqualTo(RuntimeTickInputBindingRetirementReason.RepairExpired));
        }

        [Test]
        public void WovenReadersRejectMissingEmptyAndOversizedInnerFramesBeforeNestedAllocation()
        {
            foreach (var frame in new byte[][] { null, Array.Empty<byte>(), new byte[RuntimeTickInputPacketCodec.MAX_BYTES + 1] })
            {
                Assert.Throws<FormatException>(() => Read<RtTickInputPacket>(PackedFrame<RtTickInputPacket>(frame)));
                Assert.Throws<FormatException>(() => Read<RtTickInputOwnership>(PackedFrame<RtTickInputOwnership>(frame)));
                Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(frame)));
            }
        }

        [Test]
        public void WovenControlReadersRejectNegativeHugeAndTruncatedSparseOrStoreCounts()
        {
            foreach (var count in new[] { -1, int.MaxValue, RuntimeTickInputPacketCodec.MAX_UNITS + 1, 1 })
            {
                using var ownership = new CanonicalPatchBinaryWriter();
                RuntimeTickInputCanonical.WriteBinding(ownership, Binding());
                ownership.WriteUInt64(0);
                ownership.WriteInt32(count);
                Assert.Throws<FormatException>(() => Read<RtTickInputOwnership>(PackedFrame<RtTickInputOwnership>(ownership.ToArray())));
                using var receipt = new CanonicalPatchBinaryWriter();
                RuntimeTickInputCanonical.WriteBinding(receipt, Binding());
                receipt.WriteUInt64(11);
                receipt.WriteUInt64(0);
                receipt.WriteByte((byte)RuntimeCommandRejectCode.None);
                receipt.WriteInt32(count);
                Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(receipt.ToArray())));
            }
        }

        [Test]
        public void WovenReceiptReaderRejectsDuplicateInvalidStoresAndRejectsForgedSuccessfulBarrier()
        {
            var validStore = new NetStoreRef(new FixedString32Bytes("domain"), 1);
            var dependency = new RuntimeInputStoreRevision(validStore, 0);
            Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(ReceiptFrame(RuntimeCommandRejectCode.None, 0, dependency, dependency))));
            Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(ReceiptFrame(RuntimeCommandRejectCode.None, 0, new RuntimeInputStoreRevision(new NetStoreRef(validStore.StoreId, 0), 0)))));
            Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(ReceiptFrame(RuntimeCommandRejectCode.ValidationFailed, 1))));
            Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(ReceiptFrame(RuntimeCommandRejectCode.ValidationFailed, 0, dependency))));
            Assert.Throws<ArgumentException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(ReceiptFrame((RuntimeCommandRejectCode)255, 0))));
        }

        [Test]
        public void WovenReadersRejectInnerTrailingBytesRatherThanAcceptingKnownPrefix()
        {
            var frame = RuntimeTickInputPacketCodec.Encode(Packet());
            var trailing = new byte[frame.Length + 1];
            Buffer.BlockCopy(frame, 0, trailing, 0, frame.Length);
            Assert.Throws<FormatException>(() => Read<RtTickInputPacket>(PackedFrame<RtTickInputPacket>(trailing)));
            var receipt = ReceiptFrame(RuntimeCommandRejectCode.None, 0);
            trailing = new byte[receipt.Length + 1];
            Buffer.BlockCopy(receipt, 0, trailing, 0, receipt.Length);
            Assert.Throws<FormatException>(() => Read<RtTickInputReceipt>(PackedFrame<RtTickInputReceipt>(trailing)));
            using var ownership = new CanonicalPatchBinaryWriter();
            RuntimeTickInputCanonical.WriteBinding(ownership, Binding());
            ownership.WriteUInt64(0);
            ownership.WriteInt32(0);
            ownership.WriteByte(1);
            Assert.Throws<FormatException>(() => Read<RtTickInputOwnership>(PackedFrame<RtTickInputOwnership>(ownership.ToArray())));
        }

        [Test]
        public void WovenPacketFrameRejectsDefaultBindingLifetimeAndOversizedOutboundControlLists()
        {
            var frame = RuntimeTickInputPacketCodec.Encode(Packet());
            Array.Clear(frame, sizeof(uint), sizeof(ulong));
            Assert.Throws<ArgumentException>(() => Read<RtTickInputPacket>(PackedFrame<RtTickInputPacket>(frame)));
            var sparse = new ulong[RuntimeTickInputPacketCodec.MAX_UNITS + 1];
            for (var i = 0; i < sparse.Length; i++)
            {
                sparse[i] = (ulong)i + 1;
            }
            var ownership = new RtTickInputOwnership { Value = new RuntimeTickInputOwnershipAck(Binding(), 0, sparse) };
            Assert.Throws<ArgumentException>(() => RoundTrip(ownership));
            var stores = new RuntimeInputStoreRevision[RuntimeProtocol.MAX_INPUT_RECEIPT_STORES + 1];
            var receipt = new RtTickInputReceipt { Value = new RuntimeTickInputReceiptEnvelope(new RuntimeTickInputUnitIdentity(Binding(), 1), new RuntimeInputReceipt(1, 0, RuntimeCommandRejectCode.None, stores)) };
            Assert.Throws<ArgumentException>(() => RoundTrip(receipt));
        }

        [Test]
        public void ExplicitTransportBudgetIncludesWovenMessageHeaderLengthPrefixAndBatchOverheadWithoutActiveTransport()
        {
            var previous = Transport.active;
            try
            {
                Transport.active = null;
                var packet = Packet();
                using var writer = NetworkWriterPool.Get();
                NetworkMessages.Pack(new RtTickInputPacket { Value = packet }, writer);
                Assert.That(writer.Position, Is.GreaterThan(packet.EncodedBytes + NetworkMessages.IdSize), "The SDK frame is also length-prefixed by its custom Mirror writer.");
                var exact = writer.Position + Batcher.MaxMessageOverhead(writer.Position);
                Assert.That(RuntimeTickInputTransportBudget.Fits(packet, exact), Is.True);
                Assert.That(RuntimeTickInputTransportBudget.Fits(packet, exact - 1), Is.False);
                Assert.That(RuntimeTickInputTransportBudget.Fits(packet, 0), Is.False);
                Assert.That(RuntimeTickInputTransportBudget.Fits(null, exact), Is.False);
                Assert.That(RuntimeTickInputTransportBudget.Fits(packet), Is.False);
            }
            finally
            {
                Transport.active = previous;
            }
        }

        private static RuntimeTickInputBindingIdentity Binding(ulong registrationEpoch = 4) => new(1, 2, 3, registrationEpoch, new NetObjectRef(new NetStoreRef(new FixedString32Bytes("d"), 1), 1), 5);

        private static RuntimeTickInputPacket Packet()
        {
            var binding = Binding();
            var origin = new RuntimeTickInputOriginIdentity(binding, 1);
            var unit = new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(binding, 1), origin, 1, 0), 0);
            return new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 1), 1, 1, 0, new[] { new RuntimeTickInputOriginBundle(origin, 0, new byte[] { 7 }, new[] { unit }) });
        }

        private static byte[] ReceiptFrame(RuntimeCommandRejectCode code, ulong committed, params RuntimeInputStoreRevision[] stores)
        {
            using var frame = new CanonicalPatchBinaryWriter();
            RuntimeTickInputCanonical.WriteBinding(frame, Binding());
            frame.WriteUInt64(11);
            frame.WriteUInt64(committed);
            frame.WriteByte((byte)code);
            frame.WriteInt32(stores.Length);
            foreach (var store in stores)
            {
                RuntimeCoherentSampleCanonical.WriteStore(frame, store.Store);
                frame.WriteUInt64(store.StoreRevision);
            }
            return frame.ToArray();
        }

        private static T RoundTrip<T>(T message) where T : struct, NetworkMessage
        {
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(message, writer);
            return Read<T>(writer.ToArray());
        }

        private static byte[] PackedFrame<T>(byte[] frame) where T : struct, NetworkMessage
        {
            using var writer = NetworkWriterPool.Get();
            writer.WriteUShort(NetworkMessageId<T>.Id);
            writer.WriteBytesAndSize(frame);
            return writer.ToArray();
        }

        private static T Read<T>(byte[] bytes) where T : struct, NetworkMessage
        {
            var reader = new NetworkReader(bytes);
            Assert.That(reader.ReadUShort(), Is.EqualTo(NetworkMessageId<T>.Id));
            var value = reader.Read<T>();
            Assert.That(reader.Remaining, Is.Zero);
            return value;
        }
    }
}
#endif
