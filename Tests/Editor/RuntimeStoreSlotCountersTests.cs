using System;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using NUnit.Framework;
using Unity.Collections;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStoreSlotCountersTests
    {
        [Test]
        public void ConsecutiveReservationsAdvanceOnlyTheirStoreAndRealm()
        {
            var first = NewStoreId();
            var second = NewStoreId();

            RuntimeStoreSlotCounters.Reserve(first, StoreRealm.Server, out var firstEpoch, out var firstGeneration);
            RuntimeStoreSlotCounters.Reserve(first, StoreRealm.Client, out var clientEpoch, out var clientGeneration);
            RuntimeStoreSlotCounters.Reserve(second, StoreRealm.Server, out var otherEpoch, out var otherGeneration);
            RuntimeStoreSlotCounters.Reserve(first, StoreRealm.Server, out var nextEpoch, out var nextGeneration);

            Assert.That((firstEpoch, firstGeneration), Is.EqualTo((1u, 1u)));
            Assert.That((clientEpoch, clientGeneration), Is.EqualTo((1u, 1u)));
            Assert.That((otherEpoch, otherGeneration), Is.EqualTo((1u, 1u)));
            Assert.That((nextEpoch, nextGeneration), Is.EqualTo((2u, 2u)));
        }

        [Test]
        public void ReplicaEpochDoesNotAdvanceLocallyAllocatedGeneration()
        {
            var id = NewStoreId();

            var firstReplicaEpoch = RuntimeStoreSlotCounters.ReserveEpoch(id, StoreRealm.Client);
            RuntimeStoreSlotCounters.Reserve(id, StoreRealm.Client, out var localEpoch, out var localGeneration);
            var secondReplicaEpoch = RuntimeStoreSlotCounters.ReserveEpoch(id, StoreRealm.Client);
            RuntimeStoreSlotCounters.Reserve(id, StoreRealm.Client, out var nextEpoch, out var nextGeneration);

            Assert.That(firstReplicaEpoch, Is.EqualTo(1u));
            Assert.That((localEpoch, localGeneration), Is.EqualTo((2u, 1u)));
            Assert.That(secondReplicaEpoch, Is.EqualTo(3u));
            Assert.That((nextEpoch, nextGeneration), Is.EqualTo((4u, 2u)));
        }

        private static FixedString32Bytes NewStoreId() => new(Guid.NewGuid().ToString("N").Substring(0, 24));
    }
}
