using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputContractTests
    {
        [Test]
        public void BindingIdentityIncludesEveryNetworkLifetimeAndCopiesActorReference()
        {
            var actor = new NetObjectRef(new NetStoreRef(new FixedString32Bytes("tick-input"), 1), 7);
            var binding = new RuntimeTickInputBindingIdentity(1, 2, 3, 4, actor, 5);
            var equal = new RuntimeTickInputBindingIdentity(1, 2, 3, 4, actor, 5);
            Assert.That(binding.Equals(equal), Is.True);
            Assert.That(binding.GetHashCode(), Is.EqualTo(equal.GetHashCode()));
            var replacements = new[]
            {
                new RuntimeTickInputBindingIdentity(2, 2, 3, 4, actor, 5),
                new RuntimeTickInputBindingIdentity(1, 3, 3, 4, actor, 5),
                new RuntimeTickInputBindingIdentity(1, 2, 4, 4, actor, 5),
                new RuntimeTickInputBindingIdentity(1, 2, 3, 5, actor, 5),
                new RuntimeTickInputBindingIdentity(1, 2, 3, 4, new NetObjectRef(actor.Store, 8), 5),
                new RuntimeTickInputBindingIdentity(1, 2, 3, 4, new NetObjectRef(new NetStoreRef(actor.Store.StoreId, 2), actor.ObjectId), 5),
                new RuntimeTickInputBindingIdentity(1, 2, 3, 4, actor, 6)
            };
            foreach (var replacement in replacements)
            {
                Assert.That(binding.Equals(replacement), Is.False);
                Assert.That(new RuntimeTickInputUnitIdentity(binding, 10).Equals(new RuntimeTickInputUnitIdentity(replacement, 10)), Is.False);
            }
            actor.ObjectId = 99;
            Assert.That(binding.Actor.ObjectId, Is.EqualTo(7));
        }

        [Test]
        public void DefaultIdentitiesAndZeroSequencesNeverPassContractConstruction()
        {
            var binding = Binding();
            Assert.That(default(RuntimeTickInputBindingIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputPacketIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputOriginIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputUnitIdentity).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputUnitDescriptor).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputServerAssignment).IsValid, Is.False);
            Assert.That(default(RuntimeTickInputUnitConsumption).IsValid, Is.False);
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(0, 2, 3, 4, binding.Actor, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(1, 0, 3, 4, binding.Actor, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(1, 2, 0, 4, binding.Actor, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(1, 2, 3, 0, binding.Actor, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(1, 2, 3, 4, default, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputBindingIdentity(1, 2, 3, 4, binding.Actor, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputPacketIdentity(binding, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOriginIdentity(binding, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputUnitIdentity(binding, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputPacketIdentity(default, 1));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOriginIdentity(default, 1));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputUnitIdentity(default, 1));
        }

        [Test]
        public void RepairPacketHasIndependentSequenceWhileUnitKeepsItsOriginalSnapshotAndTick()
        {
            var binding = Binding();
            var origin = new RuntimeTickInputOriginIdentity(binding, 20);
            var unit = new RuntimeTickInputUnitIdentity(binding, 31);
            var descriptor = new RuntimeTickInputUnitDescriptor(unit, origin, 4, 0);
            var first = new RuntimeTickInputPacketIdentity(binding, 100);
            var repair = new RuntimeTickInputPacketIdentity(binding, 101);
            Assert.That(first.Equals(repair), Is.False);
            Assert.That(descriptor.IsValid, Is.True);
            Assert.That(descriptor.Unit.Sequence, Is.EqualTo(31));
            Assert.That(descriptor.Origin.Sequence, Is.EqualTo(20));
            Assert.That(descriptor.ClientTick, Is.Zero);
            Assert.That(new RuntimeTickInputOriginIdentity(binding, 20).Equals(origin), Is.True);
            Assert.That(new RuntimeTickInputUnitIdentity(binding, 31).GetHashCode(), Is.EqualTo(unit.GetHashCode()));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputUnitDescriptor(unit, new RuntimeTickInputOriginIdentity(Binding(2), 20), 4, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputUnitDescriptor(unit, origin, 0, 0));
        }

        [Test]
        public void OwnershipAckRetainsExactSparseUnitsWithoutPromotingAHole()
        {
            var binding = Binding();
            var source = new ulong[] { 12, 11 };
            var ack = new RuntimeTickInputOwnershipAck(binding, 9, source);
            source[0] = 10;
            Assert.That(ack.Retains(Unit(9)), Is.True);
            Assert.That(ack.Retains(Unit(10)), Is.False);
            Assert.That(ack.Retains(Unit(11)), Is.True);
            Assert.That(ack.Retains(Unit(12)), Is.True);
            Assert.That(ack.Retains(Unit(13)), Is.False);
            Assert.That(ack.Retains(new RuntimeTickInputUnitIdentity(Binding(2), 11)), Is.False);
            Assert.That(ack.Retains(default), Is.False);
            Assert.That(ack.SparseRetainedSequences, Is.EqualTo(new ulong[] { 11, 12 }));
            Assert.Throws<NotSupportedException>(() => ((IList<ulong>)ack.SparseRetainedSequences)[0] = 10);
        }

        [Test]
        public void OwnershipAckRejectsDefaultsDuplicateAndPrefixOverlapWithoutChangingCallerOrder()
        {
            var source = new ulong[] { 12, 11 };
            _ = new RuntimeTickInputOwnershipAck(Binding(), 9, source);
            Assert.That(source, Is.EqualTo(new ulong[] { 12, 11 }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOwnershipAck(default, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOwnershipAck(Binding(), 0, new ulong[] { 0 }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOwnershipAck(Binding(), 9, new ulong[] { 9 }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputOwnershipAck(Binding(), 9, new ulong[] { 11, 11 }));
            var empty = new RuntimeTickInputOwnershipAck(Binding(), 0);
            Assert.That(empty.Retains(Unit(1)), Is.False);
            var maximum = new RuntimeTickInputOwnershipAck(Binding(), ulong.MaxValue);
            Assert.That(maximum.Retains(Unit(ulong.MaxValue)), Is.True);
        }

        [Test]
        public void AssignmentSeparatesClientTickFromCompletedServerBoundaryAndChecksClockLifetime()
        {
            var descriptor = new RuntimeTickInputUnitDescriptor(Unit(10), new RuntimeTickInputOriginIdentity(Binding(), 8), 1, 100);
            var assignment = new RuntimeTickInputServerAssignment(descriptor.Unit, 7, 8, 9, 106);
            Assert.That(descriptor.ClientTick, Is.EqualTo(100));
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 8, 9, 105)), Is.False);
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 8, 9, 106)), Is.True);
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 8, 9, 107)), Is.True);
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(6, 8, 9, 106)), Is.False);
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 7, 9, 106)), Is.False);
            Assert.That(assignment.IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 8, 8, 106)), Is.False);
            Assert.That(assignment.IsCoveredBy(default), Is.False);
            Assert.That(new RuntimeTickInputServerAssignment(Unit(1), 7, 8, 9, 0).IsCoveredBy(new RuntimeCoherentSampleBoundary(7, 8, 9, 0)), Is.True);
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputServerAssignment(default, 7, 8, 9, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputServerAssignment(Unit(1), 0, 8, 9, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputServerAssignment(Unit(1), 7, 0, 9, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputServerAssignment(Unit(1), 7, 8, 0, 0));
        }

        [Test]
        public void RejectElevenDoesNotCoverPendingTenAndLateTenCanStillBeCovered()
        {
            var rejected = RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.ValidationFailed);
            var first = new RuntimeTickInputConsumptionProof(Binding(), Sample(1), Boundary(105), 9, new[] { rejected });
            Assert.That(first.Covers(Unit(9)), Is.True);
            Assert.That(first.Covers(Unit(10)), Is.False);
            Assert.That(first.Covers(Unit(11)), Is.True);
            Assert.That(first.TryGetSparseStatus(Unit(11), out var status), Is.True);
            Assert.That(status.Disposition, Is.EqualTo(RuntimeTickInputUnitDisposition.Rejected));
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(10), 7, 8, 9, 106));
            var second = new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, new[] { rejected, consumed });
            Assert.That(second.Covers(Unit(10)), Is.True);
            Assert.That(second.Covers(Unit(11)), Is.True);
            Assert.That(second.TryGetSparseStatus(Unit(10), out status), Is.True);
            Assert.That(status.Assignment.ServerTick, Is.EqualTo(106));
            Assert.That(first.Covers(Unit(10)), Is.False, "The later proof cannot mutate an earlier retained sample.");
        }

        [Test]
        public void ConsumptionProofOwnsCanonicalStatusesAndNeverAcceptsAnotherBinding()
        {
            var ten = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(10), 7, 8, 9, 106));
            var eleven = RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.ValidationFailed);
            var source = new[] { eleven, ten };
            var proof = new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, source);
            Assert.That(source[0].Unit.Sequence, Is.EqualTo(11));
            source[0] = default;
            Assert.That(proof.SparseStatuses[0].Unit.Sequence, Is.EqualTo(10));
            Assert.That(proof.SparseStatuses[1].IsValid, Is.True);
            Assert.That(proof.Covers(new RuntimeTickInputUnitIdentity(Binding(2), 10)), Is.False);
            Assert.That(proof.Covers(default), Is.False);
            Assert.That(proof.TryGetSparseStatus(Unit(9), out _), Is.False);
            Assert.That(proof.TryGetSparseStatus(Unit(12), out _), Is.False);
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeTickInputUnitConsumption>)proof.SparseStatuses)[0] = default);
        }

        [Test]
        public void ProofHashCommitsExactScopeBoundaryStatusAndAssignmentInCanonicalOrder()
        {
            var ten = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(10), 7, 8, 9, 106));
            var eleven = RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.ValidationFailed);
            var proof = new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, new[] { ten, eleven });
            var reorder = new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, new[] { eleven, ten });
            Assert.That(reorder.ProofHash, Is.EqualTo(proof.ProofHash));
            Assert.That(new RuntimeTickInputConsumptionProof(Binding(), Sample(3), Boundary(106), 9, new[] { ten, eleven }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
            Assert.That(new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(107), 9, new[] { ten, eleven }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
            Assert.That(new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 8, new[] { ten, eleven }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
            Assert.That(new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, new[] { ten, RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.RateLimited) }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
            var earlier = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(10), 7, 8, 9, 105));
            Assert.That(new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 9, new[] { earlier, eleven }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
            var differentBinding = Binding(2);
            var differentStatus = RuntimeTickInputUnitConsumption.Rejected(new RuntimeTickInputUnitIdentity(differentBinding, 11), RuntimeCommandRejectCode.ValidationFailed);
            Assert.That(new RuntimeTickInputConsumptionProof(differentBinding, Sample(2), Boundary(106), 9, new[] { differentStatus }).ProofHash, Is.Not.EqualTo(proof.ProofHash));
        }

        [Test]
        public void ProofRejectsInvalidStatusScopeAndFalseCompletedClaims()
        {
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(10), 7, 8, 9, 106));
            var rejected = RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.ValidationFailed);
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(default, Sample(2), Boundary(106), 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), default, Boundary(106), 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), default, 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(2, 2, 3, 4), 2), Boundary(106), 0));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 0, new RuntimeTickInputUnitConsumption[] { default }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 11, new[] { rejected }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(106), 0, new[] { rejected, rejected }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(2), Sample(2), Boundary(106), 0, new[] { rejected }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), Boundary(105), 0, new[] { consumed }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), new RuntimeCoherentSampleBoundary(6, 8, 9, 106), 0, new[] { consumed }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), new RuntimeCoherentSampleBoundary(7, 7, 9, 106), 0, new[] { consumed }));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputConsumptionProof(Binding(), Sample(2), new RuntimeCoherentSampleBoundary(7, 8, 8, 106), 0, new[] { consumed }));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputUnitConsumption.Consumed(default));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputUnitConsumption.Rejected(default, RuntimeCommandRejectCode.ValidationFailed));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.None));
            Assert.Throws<ArgumentException>(() => RuntimeTickInputUnitConsumption.Rejected(Unit(11), (RuntimeCommandRejectCode)255));
        }

        [Test]
        public void ReceiptEnvelopeKeepsExactUnitAndDefensivelyOwnsExistingReceiptStores()
        {
            var store = Binding().Actor.Store;
            var receipt = new RuntimeInputReceipt(11, 9, RuntimeCommandRejectCode.ValidationFailed, new[] { new RuntimeInputStoreRevision(store, 6) });
            var envelope = new RuntimeTickInputReceiptEnvelope(Unit(11), receipt);
            receipt.Stores[0] = new RuntimeInputStoreRevision(store, 99);
            var escaped = envelope.Receipt;
            escaped.Stores[0] = new RuntimeInputStoreRevision(store, 100);
            Assert.That(envelope.Unit.Equals(Unit(11)), Is.True);
            Assert.That(envelope.Receipt.Stores[0].StoreRevision, Is.EqualTo(6));
            Assert.That(envelope.Receipt.CommittedThrough, Is.EqualTo(9));
            Assert.That(envelope.Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.ValidationFailed));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputReceiptEnvelope(Unit(10), receipt));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputReceiptEnvelope(default, receipt));
            Assert.Throws<ArgumentException>(() => new RuntimeTickInputReceiptEnvelope(Unit(11), new RuntimeInputReceipt(11, 9, (RuntimeCommandRejectCode)255, null)));
        }

        [Test]
        public void LateSuccessReceiptCanCarryALaterCommittedPrefixWithoutBecomingSampleProof()
        {
            var receipt = new RuntimeInputReceipt(10, 11, RuntimeCommandRejectCode.None, null);
            var envelope = new RuntimeTickInputReceiptEnvelope(Unit(10), receipt);
            Assert.That(envelope.Receipt.Accepted, Is.True);
            Assert.That(envelope.Receipt.CommittedThrough, Is.EqualTo(11));
            var sampleWithPendingTen = new RuntimeTickInputConsumptionProof(Binding(), Sample(1), Boundary(105), 9, new[] { RuntimeTickInputUnitConsumption.Rejected(Unit(11), RuntimeCommandRejectCode.ValidationFailed) });
            Assert.That(sampleWithPendingTen.Covers(envelope.Unit), Is.False);
            var custody = new RuntimeTickInputOwnershipAck(Binding(), 11);
            Assert.That(custody.Retains(Unit(10)), Is.True);
            Assert.That(sampleWithPendingTen.Covers(Unit(10)), Is.False);
        }

        private static RuntimeTickInputBindingIdentity Binding(ulong registrationEpoch = 4) => new(1, 2, 3, registrationEpoch, new NetObjectRef(new NetStoreRef(new FixedString32Bytes("tick-input"), 1), 7), 5);
        private static RuntimeTickInputUnitIdentity Unit(ulong sequence) => new(Binding(), sequence);
        private static RuntimeCoherentSampleIdentity Sample(ulong sequence) => new(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), sequence);
        private static RuntimeCoherentSampleBoundary Boundary(ulong completedTick) => new(7, 8, 9, completedTick);
    }
}
