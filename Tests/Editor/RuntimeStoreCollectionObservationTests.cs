using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Cause = DingoGameObjectsCMS.RuntimeObjects.Stores.RuntimeStoreCollectionChangeKind;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public sealed class RuntimeStoreCollectionObservationTests
    {
        private const int ValueTypeId = 1;

        [Test]
        public void SeedsFromCurrentStoreAndAdmitsUnknownComponentRowsAtCompletion()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var seeded = Add(store, 7);
            var initiallyUnmatched = store.Create();
            store.FlushToQuiescence();

            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            var baseline = store.Parents.V
                .Where(pair => pair.Value.TakeRO<ObservationValue_GRC>() != null)
                .ToDictionary(pair => pair.Key, pair => pair.Value.TakeRO<ObservationValue_GRC>().Value);
            Assert.That(baseline.Keys, Is.EquivalentTo(new[] { seeded.InstanceId }));
            Assert.That(baseline[seeded.InstanceId], Is.EqualTo(7));
            Assert.That(delivered, Is.Empty);

            store.TakeRW(initiallyUnmatched.InstanceId).AddOrReplace(new ObservationOther_GRC());
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            Assert.That(delivered, Is.Empty);

            var discovered = store.Create();
            store.FlushToQuiescence();
            AssertPublication(delivered, 0, store, discovered.InstanceId);
            Assert.That(delivered[0].Values[discovered.InstanceId], Is.Null);

            var component = new ObservationValue_GRC { Value = 11 };
            store.TakeRW(initiallyUnmatched.InstanceId).AddOrReplace(component);
            store.FlushToQuiescence();
            AssertPublication(delivered, 1, store, initiallyUnmatched.InstanceId);
            Assert.That(delivered[1].Components[initiallyUnmatched.InstanceId], Is.SameAs(component));

            var replacement = new ObservationValue_GRC { Value = 21 };
            store.TakeRW(initiallyUnmatched.InstanceId).AddOrReplace(replacement);
            store.FlushToQuiescence();
            AssertPublication(delivered, 2, store, initiallyUnmatched.InstanceId);
            Assert.That(delivered[2].Components[initiallyUnmatched.InstanceId], Is.SameAs(replacement));

            store.TakeRW(initiallyUnmatched.InstanceId).Remove<ObservationValue_GRC>();
            store.FlushToQuiescence();
            AssertPublication(delivered, 3, store, initiallyUnmatched.InstanceId);
            Assert.That(delivered[3].Rows[initiallyUnmatched.InstanceId], Is.SameAs(initiallyUnmatched));
            Assert.That(delivered[3].Values[initiallyUnmatched.InstanceId], Is.Null);
        }

        [Test]
        public void CoalescesTopologyAndComponentStreamsUsingFinalRows()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var previous = Add(store, 3);
            var unrelated = store.Create();
            unrelated.AddOrReplace(new ObservationOther_GRC());
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;

            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            var created = Add(store, 4);
            Write(store, created.InstanceId, 5);
            Write(store, previous.InstanceId, 8);
            Write(store, previous.InstanceId, 9);
            store.SetDirty<ObservationOther_GRC>(unrelated.InstanceId);
            Assert.That(delivered, Is.Empty);

            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            AssertPublication(delivered, 0, store, previous.InstanceId, created.InstanceId);
            Assert.That(delivered[0].Version, Is.EqualTo(before + 1));
            Assert.That(delivered[0].Values[created.InstanceId], Is.EqualTo(5));
            Assert.That(delivered[0].Values[previous.InstanceId], Is.EqualTo(9));
        }

        [Test]
        public void ReportsReparentSubtreeRemovalAndReusedNumericSlot()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var parent = store.Create();
            var original = Add(store, 3);
            var id = original.InstanceId;
            store.FlushToQuiescence();

            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            Assert.That(store.AttachChild(parent.InstanceId, id), Is.True);
            store.FlushToQuiescence();
            AssertPublication(delivered, 0, store, id);
            Assert.That(delivered[0].Parents[id], Is.SameAs(parent));

            Assert.That(store.Remove(parent.InstanceId), Is.True);
            store.FlushToQuiescence();
            AssertPublication(delivered, 1, store, parent.InstanceId, id);
            Assert.That(delivered[1].Rows[id], Is.Null);
            Assert.That(delivered[1].Rows[parent.InstanceId], Is.Null);

            var replacement = PublishAtId(store, id, 21);
            store.FlushToQuiescence();
            AssertPublication(delivered, 2, store, id);
            Assert.That(delivered[2].Rows[id], Is.SameAs(replacement));
            Assert.That(delivered[2].Rows[id], Is.Not.SameAs(original));

            Assert.That(store.Remove(id), Is.True);
            var next = PublishAtId(store, id, 34);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            AssertPublication(delivered, 3, store, id);
            Assert.That(delivered[3].Rows[id], Is.SameAs(next));
            Assert.That(delivered[3].Values[id], Is.EqualTo(34));
        }

        [Test]
        public void SubscriberWritesArePublishedInTheNextVersion()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var first = Add(store, 1);
            var second = Add(store, 2);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;
            var delivered = new List<Publication>();
            using var subscription = store.ObserveCollection(ids =>
            {
                delivered.Add(Capture(store, ids));
                if (delivered.Count == 1)
                    Write(store, second.InstanceId, 22);
            }, typeof(ObservationValue_GRC));

            Write(store, first.InstanceId, 11);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(2));
            Assert.That(delivered.Select(entry => entry.Version), Is.EqualTo(new[] { before + 1, before + 2 }));
            Assert.That(delivered[0].Ids, Is.EqualTo(new[] { first.InstanceId }));
            Assert.That(delivered[0].Values[first.InstanceId], Is.EqualTo(11));
            Assert.That(delivered[1].Ids, Is.EqualTo(new[] { second.InstanceId }));
            Assert.That(delivered[1].Values[second.InstanceId], Is.EqualTo(22));
        }

        [Test]
        public void CollectionDeliveryKeepsItsRegistrationOrderWithRegularCompletion()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var row = Add(store, 1);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;

            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            var regularReads = new List<(ulong Publication, ulong? CollectionPublication, int? Value)>();
            store.DirtyPublishCompleted += publish =>
            {
                var current = delivered.LastOrDefault();
                regularReads.Add((publish.Version, current?.Version, current?.Values[row.InstanceId]));
                if (publish.Version == before + 1)
                    Write(store, row.InstanceId, 22);
            };

            Write(store, row.InstanceId, 11);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(2));
            Assert.That(delivered, Has.Count.EqualTo(2));
            Assert.That(delivered[0].Ids, Is.EqualTo(new[] { row.InstanceId }));
            Assert.That(delivered[1].Ids, Is.EqualTo(new[] { row.InstanceId }));
            Assert.That(regularReads, Is.EqualTo(new (ulong, ulong?, int?)[] { (before + 1, before + 1, 11), (before + 2, before + 2, 22) }));
        }

        [Test]
        public void SubscriptionDuringStructureDeliveryWaitsForTheNextPublication()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var seeded = Add(store, 1);
            store.FlushToQuiescence();

            var delivered = new List<Publication>();
            long[] baseline = null;
            IDisposable subscription = null;
            store.StructureChanges += _ =>
            {
                subscription = Observe(store, delivered);
                baseline = store.Parents.V.Values.Where(row => row.TakeRO<ObservationValue_GRC>() != null).Select(row => row.InstanceId).ToArray();
            };

            try
            {
                var created = Add(store, 7);
                store.FlushToQuiescence();
                Assert.That(baseline, Is.EquivalentTo(new[] { seeded.InstanceId, created.InstanceId }));
                Assert.That(delivered, Is.Empty);

                Write(store, created.InstanceId, 9);
                store.FlushToQuiescence();
                AssertPublication(delivered, 0, store, created.InstanceId);
                Assert.That(delivered[0].Values[created.InstanceId], Is.EqualTo(9));
            }
            finally
            {
                subscription?.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReentrantDetachAndAttachCannotDeliverCapturedOldCompletion(bool reuseStore)
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var oldStore = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var newStore = reuseStore ? oldStore : scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative).Stores.GetOrAddRuntimeStore("collection");
            var oldRow = Add(oldStore, 1);
            var newRow = reuseStore ? oldRow : Add(newStore, 2);
            oldStore.FlushToQuiescence();
            if (!reuseStore)
                newStore.FlushToQuiescence();
            Assert.That(newRow.InstanceId, Is.EqualTo(oldRow.InstanceId));

            IDisposable oldSubscription = null;
            IDisposable newSubscription = null;
            var oldDeliveries = new List<Publication>();
            var newDeliveries = new List<Publication>();
            var handoffs = 0;
            using var earlier = oldStore.ObserveCollection(_ =>
            {
                handoffs++;
                oldSubscription.Dispose();
                newSubscription = Observe(newStore, newDeliveries);
            }, typeof(ObservationValue_GRC));
            using var later = oldSubscription = Observe(oldStore, oldDeliveries);

            try
            {
                Write(oldStore, oldRow.InstanceId, 11);
                oldStore.FlushToQuiescence();
                Assert.That(handoffs, Is.EqualTo(1));
                Assert.That(oldDeliveries, Is.Empty);
                Assert.That(newDeliveries, Is.Empty);
                earlier.Dispose();

                if (!reuseStore)
                {
                    Write(oldStore, oldRow.InstanceId, 12);
                    oldStore.FlushToQuiescence();
                    Assert.That(newDeliveries, Is.Empty);
                }

                Write(newStore, newRow.InstanceId, 22);
                newStore.FlushToQuiescence();
                AssertPublication(newDeliveries, 0, newStore, newRow.InstanceId);
                Assert.That(newDeliveries[0].Rows[newRow.InstanceId], Is.SameAs(newRow));
                Assert.That(newDeliveries[0].Values[newRow.InstanceId], Is.EqualTo(22));
                Assert.That(oldDeliveries, Is.Empty);
            }
            finally
            {
                newSubscription?.Dispose();
            }
        }

        [Test]
        public void StoppingLifeSuppressesLaterCapturedSubscriber()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var row = Add(store, 1);
            store.FlushToQuiescence();
            var stopped = 0;
            using var earlier = store.ObserveCollection(_ =>
            {
                stopped++;
                scope.Life.StopConsumers();
            }, typeof(ObservationValue_GRC));
            var delivered = new List<Publication>();
            using var later = Observe(store, delivered);

            Write(store, row.InstanceId, 11);
            store.FlushToQuiescence();
            Assert.That(stopped, Is.EqualTo(1));
            Assert.That(scope.Life.IsCurrent, Is.False);
            Assert.That(delivered, Is.Empty);
        }

        [Test]
        public void LocalPresentationPublicationUsesTheSameCompletedCandidateFeed()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection");
            var localRow = Add(store, 7);
            var queuedRow = Add(store, 9);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;
            var revision = store.StoreRevision;
            var nestedDirty = new ObjectComponentDirty(queuedRow.InstanceId, new ComponentDirty(ValueTypeId));
            using var nestedPublication = new RuntimeStoreLocalPublication(store, new[] { nestedDirty });
            Exception nestedFlushFailure = null;
            Exception nestedAdvanceFailure = null;
            ulong versionAfterNestedAdvance = 0;
            store.DirtyPublishCompleted += publish =>
            {
                if (publish.Version != before + 1)
                    return;

                try
                {
                    nestedPublication.Advance();
                }
                catch (Exception exception)
                {
                    nestedAdvanceFailure = exception;
                }
                versionAfterNestedAdvance = store.DirtyPublishVersion;

                Write(store, queuedRow.InstanceId, 11);
                try
                {
                    store.FlushToQuiescence();
                }
                catch (Exception exception)
                {
                    nestedFlushFailure = exception;
                }
            };
            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            var dirty = new ObjectComponentDirty(localRow.InstanceId, new ComponentDirty(ValueTypeId));
            using var publication = new RuntimeStoreLocalPublication(store, new[] { dirty, dirty });

            publication.Advance();
            Assert.That(delivered, Is.Empty);
            publication.Notify();
            Assert.That(nestedAdvanceFailure, Is.TypeOf<InvalidOperationException>());
            Assert.That(versionAfterNestedAdvance, Is.EqualTo(before + 1));
            Assert.That(nestedFlushFailure, Is.TypeOf<InvalidOperationException>());
            Assert.That(nestedFlushFailure.Message, Does.Contain("cannot synchronously flush"));
            AssertPublication(delivered, 0, store, localRow.InstanceId);
            Assert.That(delivered[0].Version, Is.EqualTo(before + 1));
            Assert.That(store.StoreRevision, Is.EqualTo(revision));

            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            AssertPublication(delivered, 1, store, queuedRow.InstanceId);
            Assert.That(delivered[1].Version, Is.EqualTo(before + 2));
            Assert.That(delivered[1].Values[queuedRow.InstanceId], Is.EqualTo(11));

            Assert.That(nestedPublication.CanAdvance, Is.True);
            nestedPublication.Advance();
            Assert.That(delivered, Has.Count.EqualTo(2));
            nestedPublication.Notify();
            AssertPublication(delivered, 2, store, queuedRow.InstanceId);
            Assert.That(delivered[2].Version, Is.EqualTo(before + 3));
        }

        [Test]
        public void FreshSubscriptionAfterAdoptionReceivesTheFirstLivePublication()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var registry = scope.Session.Stores;
            var store = registry.CreateDetachedStore("collection-adopt", StoreRealm.Server);
            var row = Add(store, 7);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(1ul));

            Assert.That(registry.SetRuntimeStore(store), Is.SameAs(store));
            Assert.That(store.DirtyPublishVersion, Is.Zero);
            Assert.That(store.TakeRO(row.InstanceId), Is.SameAs(row));

            var delivered = new List<Publication>();
            using var subscription = Observe(store, delivered);
            Assert.That(delivered, Is.Empty);
            Write(store, row.InstanceId, 11);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            AssertPublication(delivered, 0, store, row.InstanceId);
            Assert.That(delivered[0].Version, Is.EqualTo(1ul));
            Assert.That(delivered[0].Values[row.InstanceId], Is.EqualTo(11));
        }

        [Test]
        public void OrdinaryCollectionPublicationKeepsAllCausesAndLegacyIds()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection-causes");
            var parent = store.Create();
            store.CreateChild(parent.InstanceId);
            var target = Add(store, 7);
            target.AddOrReplace(new ObservationOther_GRC());
            var removedParent = store.Create();
            var removedChild = store.CreateChild(removedParent.InstanceId);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;

            var publications = new List<RuntimeStoreCollectionPublication>();
            using var causes = store.ObserveCollectionChanges(publications.Add);
            var legacy = new List<Publication>();
            using var legacyIds = Observe(store, legacy);
            Assert.That(publications, Is.Empty);
            Assert.That(store.AttachChild(parent.InstanceId, target.InstanceId), Is.True);
            Assert.That(store.MoveChild(parent.InstanceId, target.InstanceId, 0), Is.True);
            Write(store, target.InstanceId, 8);
            store.TakeRW(target.InstanceId).Remove<ObservationOther_GRC>();
            var spawned = Add(store, 22);
            Assert.That(store.Remove(removedParent.InstanceId), Is.True);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));

            Assert.That(publications, Has.Count.EqualTo(1));
            var retained = publications[0];
            Assert.That(retained.Store, Is.SameAs(store));
            Assert.That(retained.Publication.Version, Is.EqualTo(before + 1));
            Assert.That(retained.Publication.StoreGeneration, Is.EqualTo(store.StoreGeneration));
            Assert.That(retained.Publication.HasAuthoritativeMutation, Is.True);
            Assert.That(retained.Changes.Select(change => (change.Id, change.Kind)), Is.EquivalentTo(new[]
            {
                (target.InstanceId, Cause.Reparent),
                (target.InstanceId, Cause.Move),
                (target.InstanceId, Cause.ComponentRemoved),
                (target.InstanceId, Cause.ComponentValue),
                (spawned.InstanceId, Cause.Spawn),
                (spawned.InstanceId, Cause.ComponentAdded),
                (spawned.InstanceId, Cause.ComponentValue),
                (removedParent.InstanceId, Cause.Remove),
                (removedChild.InstanceId, Cause.Remove),
            }));
            Assert.That(retained.Changes.Where(change => change.Kind is Cause.ComponentAdded or Cause.ComponentRemoved or Cause.ComponentValue)
                .Select(change => (change.Id, change.Kind, change.ComponentTypeId)), Is.EquivalentTo(new[]
            {
                (target.InstanceId, Cause.ComponentRemoved, 2u),
                (target.InstanceId, Cause.ComponentValue, (uint)ValueTypeId),
                (spawned.InstanceId, Cause.ComponentAdded, (uint)ValueTypeId),
                (spawned.InstanceId, Cause.ComponentValue, (uint)ValueTypeId),
            }));
            AssertPublication(legacy, 0, store, target.InstanceId, spawned.InstanceId, removedParent.InstanceId, removedChild.InstanceId);

            var original = retained.Changes.ToArray();
            if (retained.Changes is IList<RuntimeStoreCollectionChange> list)
                Assert.Throws<NotSupportedException>(() => list[0] = default);
            Write(store, target.InstanceId, 19);
            store.FlushToQuiescence();
            Assert.That(publications, Has.Count.EqualTo(2));
            Assert.That(publications[1].Publication.Version, Is.EqualTo(before + 2));
            Assert.That(retained.Publication.Version, Is.EqualTo(before + 1));
            Assert.That(retained.Changes, Is.EqualTo(original));
        }

        [Test]
        public void LocalCollectionPublicationRetainsAllCauseRowsAfterNativeBuffersAreDisposed()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection-causes");
            var target = Add(store, 7);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;
            var revision = store.StoreRevision;
            var publications = new List<RuntimeStoreCollectionPublication>();
            using var subscription = store.ObserveCollectionChanges(publications.Add);

            var id = target.InstanceId;
            var data = new[] { new ObjectComponentDirty(id, new ComponentDirty(ValueTypeId)) };
            var topology = new[]
            {
                RuntimeStoreStructureChange.Remove(id, target.GUID, -1, 0, RemoveMode.NodeOnly_DetachChildrenToRoot, 1),
                RuntimeStoreStructureChange.Spawn(id, target.GUID, -1, 0, 2),
            };
            var presence = new[] { new ObjectStructDirty(id, new ComponentStructDirty(2u, CompStructOpKind.Add)) };
            using (var local = new RuntimeStoreLocalPublication(store, data, topology, presence))
            {
                local.Advance();
                Assert.That(publications, Is.Empty);
                local.Notify();
            }

            Assert.That(publications, Has.Count.EqualTo(1));
            var retained = publications[0];
            Assert.That(retained.Store, Is.SameAs(store));
            Assert.That(retained.Publication.Version, Is.EqualTo(before + 1));
            Assert.That(retained.Publication.Kinds.HasFlag(RuntimeStoreDirtyKinds.Presentation), Is.True);
            Assert.That(retained.Publication.HasAuthoritativeMutation, Is.False);
            Assert.That(store.StoreRevision, Is.EqualTo(revision));
            Assert.That(retained.Changes.Select(change => change.Id), Is.All.EqualTo(id));
            Assert.That(retained.Changes.Select(change => change.Kind), Is.EquivalentTo(new[]
            {
                Cause.Remove, Cause.Spawn, Cause.ComponentAdded, Cause.ComponentValue,
            }));
            Assert.That(retained.Changes.Single(change => change.Kind == Cause.ComponentAdded).ComponentTypeId, Is.EqualTo(2u));
            Assert.That(retained.Changes.Single(change => change.Kind == Cause.ComponentValue).ComponentTypeId, Is.EqualTo((uint)ValueTypeId));
        }

        [Test]
        public void CauseDeliveryKeepsCompletionOrderAndRevokesCapturedRecipients()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection-causes");
            var first = Add(store, 7);
            var second = Add(store, 9);
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;
            var deliveries = new List<(string Listener, ulong Version)>();
            var publications = new List<RuntimeStoreCollectionPublication>();
            IDisposable revoked = null;

            store.DirtyPublishCompleted += publish => deliveries.Add(("before", publish.Version));
            using var subscription = store.ObserveCollectionChanges(publication =>
            {
                deliveries.Add(("causes", publication.Publication.Version));
                publications.Add(publication);
                if (publication.Publication.Version == before + 1)
                {
                    revoked.Dispose();
                    Write(store, second.InstanceId, 23);
                }
            });
            store.DirtyPublishCompleted += publish => deliveries.Add(("after", publish.Version));
            using var stale = revoked = store.ObserveCollectionChanges(publication => deliveries.Add(("revoked", publication.Publication.Version)));

            Write(store, first.InstanceId, 11);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(2));
            Assert.That(deliveries, Is.EqualTo(new[]
            {
                ("before", before + 1), ("causes", before + 1), ("after", before + 1),
                ("before", before + 2), ("causes", before + 2), ("after", before + 2),
            }));
            Assert.That(publications[0].Changes.Select(change => (change.Id, change.Kind)), Is.EqualTo(new[] { (first.InstanceId, Cause.ComponentValue) }));
            Assert.That(publications[1].Changes.Select(change => (change.Id, change.Kind)), Is.EqualTo(new[] { (second.InstanceId, Cause.ComponentValue) }));
        }

        [Test]
        public void CauseSubscriptionDuringRawStructureStartsAtTheNextPublication()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection-causes");
            var publications = new List<RuntimeStoreCollectionPublication>();
            IDisposable subscription = null;
            store.StructureChanges += _ => subscription ??= store.ObserveCollectionChanges(publications.Add);
            try
            {
                var target = Add(store, 7);
                store.FlushToQuiescence();
                Assert.That(subscription, Is.Not.Null);
                Assert.That(publications, Is.Empty);
                var before = store.DirtyPublishVersion;

                Write(store, target.InstanceId, 11);
                store.FlushToQuiescence();
                Assert.That(publications, Has.Count.EqualTo(1));
                Assert.That(publications[0].Publication.Version, Is.EqualTo(before + 1));
                Assert.That(publications[0].Changes.Select(change => (change.Id, change.Kind)), Is.EqualTo(new[] { (target.InstanceId, Cause.ComponentValue) }));
            }
            finally
            {
                subscription?.Dispose();
            }
        }

        [Test]
        public void CollectionCaptureKeepsRawListenerOrderAndAccumulatesPerPublication()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("collection-capture");
            var target = Add(store, 7);
            target.AddOrReplace(new ObservationOther_GRC());
            store.FlushToQuiescence();
            var before = store.DirtyPublishVersion;
            var order = new List<(ulong Version, string Phase, int Value)>();
            var delivered = new List<(ulong Version, long Id, int Causes, int Captured, int Live)>();
            int ReadValue() => store.TakeRO(target.InstanceId).TakeRO<ObservationValue_GRC>().Value;
            void Record(string phase) => order.Add((store.DirtyPublishVersion, phase, ReadValue()));

            store.StructureChanges += _ => Record("earlier-structure");
            store.ComponentStructureChanges += _ => Record("earlier-shape");
            store.ComponentChanges += _ => Record("earlier-component");
            store.DirtyPublishCompleted += _ => Record("earlier-completion");
            using var subscription = store.ObserveCollectionChanges<int>((accumulated, change) =>
            {
                Record($"capture-{change.Kind}");
                return accumulated + (change.Kind == Cause.ComponentValue ? ReadValue() : 1);
            }, (publication, captured) =>
            {
                Record("deliver");
                var id = publication.Changes.Select(change => change.Id).Distinct().Single();
                delivered.Add((publication.Publication.Version, id, publication.Changes.Count, captured, ReadValue()));
            });
            store.StructureChanges += _ => Record("later-structure");
            store.ComponentStructureChanges += _ => Record("later-shape");
            store.ComponentChanges += _ =>
            {
                if (store.DirtyPublishVersion == before)
                    Write(store, target.InstanceId, 22);
                Record("later-component");
            };
            store.CommittedBatch += _ =>
            {
                if (store.DirtyPublishVersion == before)
                    Write(store, target.InstanceId, 33);
                Record("committed");
            };
            store.DirtyPublishCompleted += _ => Record("later-completion");

            Write(store, target.InstanceId, 11);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(2));
            var structural = store.Create();
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));
            store.TakeRW(target.InstanceId).Remove<ObservationOther_GRC>();
            Write(store, target.InstanceId, 55);
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(1));

            Assert.That(order, Is.EqualTo(new[]
            {
                (before, "earlier-component", 11), (before, "capture-ComponentValue", 11), (before, "later-component", 22), (before, "committed", 33),
                (before + 1, "earlier-completion", 33), (before + 1, "deliver", 33), (before + 1, "later-completion", 33),
                (before + 1, "earlier-component", 33), (before + 1, "capture-ComponentValue", 33), (before + 1, "later-component", 33), (before + 1, "committed", 33),
                (before + 2, "earlier-completion", 33), (before + 2, "deliver", 33), (before + 2, "later-completion", 33),
                (before + 2, "earlier-structure", 33), (before + 2, "capture-Spawn", 33), (before + 2, "later-structure", 33), (before + 2, "committed", 33),
                (before + 3, "earlier-completion", 33), (before + 3, "deliver", 33), (before + 3, "later-completion", 33),
                (before + 3, "earlier-shape", 55), (before + 3, "capture-ComponentRemoved", 55), (before + 3, "later-shape", 55),
                (before + 3, "earlier-component", 55), (before + 3, "capture-ComponentValue", 55), (before + 3, "later-component", 55), (before + 3, "committed", 55),
                (before + 4, "earlier-completion", 55), (before + 4, "deliver", 55), (before + 4, "later-completion", 55),
            }));
            Assert.That(delivered, Is.EqualTo(new[]
            {
                (before + 1, target.InstanceId, 1, 11, 33),
                (before + 2, target.InstanceId, 1, 33, 33),
                (before + 3, structural.InstanceId, 1, 1, 33),
                (before + 4, target.InstanceId, 2, 56, 55),
            }));
        }

        private static GameRuntimeObject Add(RuntimeStore store, int value)
        {
            var row = store.Create();
            row.AddOrReplace(new ObservationValue_GRC { Value = value });
            return row;
        }

        private static GameRuntimeObject PublishAtId(RuntimeStore store, long id, int value)
        {
            var row = new GameRuntimeObject { InstanceId = id };
            Assert.That(store.TryAddExternalObject(row), Is.True);
            store.TakeRW(id).AddOrReplace(new ObservationValue_GRC { Value = value });
            store.PublishRootExisting(id);
            return row;
        }

        private static void Write(RuntimeStore store, long id, int value) => store.TakeRW(id).TakeRW<ObservationValue_GRC>().Value = value;

        private static IDisposable Observe(RuntimeStore store, List<Publication> delivered) =>
            store.ObserveCollection(ids => delivered.Add(Capture(store, ids)), typeof(ObservationValue_GRC));

        private static Publication Capture(RuntimeStore store, IReadOnlyCollection<long> ids)
        {
            var publication = new Publication { Version = store.DirtyPublishVersion, Ids = ids.ToArray() };
            foreach (var id in ids)
            {
                store.TryTakeRO(id, out var row);
                store.TryTakeParentRO(id, out var parent);
                var component = row?.TakeRO<ObservationValue_GRC>();
                publication.Rows[id] = row;
                publication.Parents[id] = parent;
                publication.Components[id] = component;
                publication.Values[id] = component?.Value;
            }

            return publication;
        }

        private static void AssertPublication(List<Publication> delivered, int index, RuntimeStore store, params long[] ids)
        {
            Assert.That(delivered, Has.Count.EqualTo(index + 1));
            Assert.That(delivered[index].Version, Is.EqualTo(store.DirtyPublishVersion));
            Assert.That(delivered[index].Ids, Is.EquivalentTo(ids));
        }

        private static IDisposable InstallTypes() => RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
        {
            Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
            Types = new List<Entry>
            {
                new() { Id = ValueTypeId, RuntimeType = typeof(ObservationValue_GRC) },
                new() { Id = 2, RuntimeType = typeof(ObservationOther_GRC) },
            },
        });

        private sealed class Publication
        {
            public ulong Version;
            public long[] Ids;
            public readonly Dictionary<long, GameRuntimeObject> Rows = new();
            public readonly Dictionary<long, GameRuntimeObject> Parents = new();
            public readonly Dictionary<long, ObservationValue_GRC> Components = new();
            public readonly Dictionary<long, int?> Values = new();
        }
    }
}
