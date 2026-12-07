using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeSessionFixtureIsolationTests
    {
        [Test]
        public void TwoOfflineContextsOwnIndependentStoreStateAndNotifications()
        {
            var identity = new RuntimeDeterministicIdentityState(7, "isolated-offline", 0);
            using var scope = new RuntimeSessionTestScope(label: "First offline session", identity: identity);
            var first = scope.Session;
            var second = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative, "Second offline session", identity);
            var id = new FixedString32Bytes("same-offline-store");
            var firstEvents = 0;
            var secondEvents = 0;
            first.Stores.StoreLifecycleChanged += _ => firstEvents++;
            second.Stores.StoreLifecycleChanged += _ => secondEvents++;
            var firstStore = first.Stores.GetOrAddRuntimeStore(id);
            Assert.That(secondEvents, Is.Zero);
            var secondStore = second.Stores.GetOrAddRuntimeStore(id);
            Assert.That(firstEvents, Is.EqualTo(1));
            Assert.That(secondEvents, Is.EqualTo(1));
            Assert.That(firstStore.World, Is.Not.SameAs(secondStore.World));

            var firstObject = firstStore.Create();
            var firstPublishes = 0;
            var secondPublishes = 0;
            firstStore.DirtyPublishCompleted += _ => firstPublishes++;
            secondStore.DirtyPublishCompleted += _ => secondPublishes++;
            first.Stores.FlushToQuiescence(StoreRealm.Server);
            Assert.That(firstPublishes, Is.GreaterThan(0));
            Assert.That(secondPublishes, Is.Zero);
            Assert.That(secondStore.TryTakeRO(firstObject.InstanceId, out _), Is.False);

            var secondVersion = secondStore.TemporalOwnership.ValidationVersion;
            ((ISerializationCallbackReceiver)firstObject).OnAfterDeserialize();
            Assert.That(secondStore.TemporalOwnership.ValidationVersion, Is.EqualTo(secondVersion));
            var firstId = first.Identity.Next();
            Assert.That(second.Identity.State.NextSequence, Is.Zero);
            Assert.That(second.Identity.Next(), Is.EqualTo(firstId));

            first.Content.Locks.Set(id, StoreRealm.Server, first.Content.LibraryLock);
            Assert.That(second.Content.Locks.TryGet(id, StoreRealm.Server, out _), Is.False);
            first.Dispose();
            Assert.That(second.CurrentLife.IsCurrent, Is.True);
            Assert.That(second.Stores.GetRuntimeStore(id, StoreRealm.Server), Is.SameAs(secondStore));
            Assert.That(secondEvents, Is.EqualTo(1));
        }
    }
}
