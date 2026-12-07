using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Systems;
using DingoUnityExtensions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using Hash128 = UnityEngine.Hash128;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeSessionStoreLifeTests
    {
        private RuntimeSessionTestContent _testContent;

        [SetUp]
        public void SetUp()
        {
            _testContent = new RuntimeSessionTestContent();
        }

        [TearDown]
        public void TearDown()
        {
            _testContent?.Dispose();
        }

        [Test]
        public void InvalidRestoreGroupRetiresPreparedStoresAndKeepsCurrentLife()
        {
            using var world = new World(nameof(InvalidRestoreGroupRetiresPreparedStoresAndKeepsCurrentLife));
            using var context = CreateContext(world);
            var life = context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("restore-validation");
            var live = registry.GetOrAddRuntimeStore(slot);
            Assert.That(context.TryCreateStoreHandle(live, out var liveHandle), Is.True);

            var replacement = registry.PrepareRestoreStore(slot, StoreRealm.Server);
            var mixedRealm = registry.PrepareRestoreStore("restore-validation-client", StoreRealm.Client);
            var lifecycleRevision = registry.LifecycleRevision;

            Assert.Catch<InvalidOperationException>(() => registry.PublishPreparedRestoreStores(new[] { replacement, mixedRealm }, null, replaceRealm: true, beginNewLife: true));

            Assert.That(replacement.Retired, Is.True);
            Assert.That(mixedRealm.Retired, Is.True);
            Assert.That(context.CurrentLife, Is.SameAs(life));
            Assert.That(life.IsCurrent, Is.True);
            Assert.That(life.CancellationToken.IsCancellationRequested, Is.False);
            Assert.That(registry.LifecycleRevision, Is.EqualTo(lifecycleRevision));
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.SameAs(live));
            Assert.That(live.Retired, Is.False);
            Assert.That(liveHandle.TryResolve(context, out var resolved), Is.True);
            Assert.That(resolved, Is.SameAs(live));
        }

        [Test]
        public void RestoreCanOpenNextLifeAndTransferPreparedGroup()
        {
            using var world = new World(nameof(RestoreCanOpenNextLifeAndTransferPreparedGroup));
            using var context = CreateContext(world);
            var oldLife = context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("restore-transfer");
            var oldStore = registry.GetOrAddRuntimeStore(slot);
            var oldClientStore = registry.GetOrAddRuntimeStore(slot, realm: StoreRealm.Client);
            Assert.That(context.TryCreateStoreHandle(oldStore, out var oldHandle), Is.True);

            var prepared = registry.PrepareRestoreStore(slot, StoreRealm.Server);
            registry.FinalizeRestoredSnapshot(prepared, 12UL);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.SameAs(oldStore));
            Assert.That(context.TryCreateStoreHandle(prepared, out _), Is.False);
            Assert.That(oldLife.TryAddCleanup(() =>
            {
                Assert.Throws<InvalidOperationException>(() => prepared.Retire());
                Assert.Throws<InvalidOperationException>(() => prepared.Create());
            }), Is.True);

            registry.PublishPreparedRestoreStores(new[] { prepared }, null, replaceRealm: true, beginNewLife: true);

            Assert.That(context.CurrentLife.LifeGeneration, Is.EqualTo(oldLife.LifeGeneration + 1UL));
            Assert.That(oldLife.IsCurrent, Is.False);
            Assert.That(oldStore.Retired, Is.True);
            Assert.That(oldClientStore.Retired, Is.True);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Client), Is.Null);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.SameAs(prepared));
            Assert.That(prepared.Retired, Is.False);
            Assert.That(prepared.StoreRevision, Is.EqualTo(12UL));
            Assert.That(oldHandle.TryResolve(context, out _), Is.False);
            var oldLifeWithCurrentSlot = new RuntimeStoreHandle(context.SessionId, oldLife.LifeGeneration, slot, StoreRealm.Server, prepared.Epoch, prepared.StoreGeneration);
            Assert.That(oldLifeWithCurrentSlot.TryResolve(context, out _), Is.False);
            Assert.That(context.TryCreateStoreHandle(prepared, out var newHandle), Is.True);
            Assert.That(newHandle.TryResolve(context, out var resolved), Is.True);
            Assert.That(resolved, Is.SameAs(prepared));
        }

        [Test]
        public void RestoreObserverFailureLeavesTransferredGroupPublished()
        {
            using var world = new World(nameof(RestoreObserverFailureLeavesTransferredGroupPublished));
            using var context = CreateContext(world);
            var oldLife = context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("restore-observer");
            var secondSlot = new FixedString32Bytes("restore-observer-second");
            var oldStore = registry.GetOrAddRuntimeStore(slot);
            var oldSecondStore = registry.GetOrAddRuntimeStore(secondSlot);
            var prepared = registry.PrepareRestoreStore(slot, StoreRealm.Server);
            var secondPrepared = registry.PrepareRestoreStore(secondSlot, StoreRealm.Server);
            var injected = new InvalidOperationException("Intentional restore observer failure.");
            var observerSawCompleteGroup = false;
            void FailOnPublication(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stores)
            {
                if (stores.TryGetValue(slot, out var published) && ReferenceEquals(published, prepared))
                {
                    observerSawCompleteGroup = stores.TryGetValue(secondSlot, out var secondPublished) && ReferenceEquals(secondPublished, secondPrepared);
                    throw injected;
                }
            }

            registry.ServerStores.AddListener(FailOnPublication);
            try
            {
                var failure = Assert.Catch<Exception>(() => registry.PublishPreparedRestoreStores(new[] { prepared, secondPrepared }, null, replaceRealm: true, beginNewLife: true));
                Assert.That(failure.ToString(), Does.Contain(injected.Message));
            }
            finally
            {
                registry.ServerStores.RemoveListener(FailOnPublication);
            }

            Assert.That(observerSawCompleteGroup, Is.True);
            Assert.That(oldLife.IsCurrent, Is.False);
            Assert.That(context.CurrentLife.IsCurrent, Is.True);
            Assert.That(oldStore.Retired, Is.True);
            Assert.That(oldSecondStore.Retired, Is.True);
            Assert.That(prepared.Retired, Is.False);
            Assert.That(secondPrepared.Retired, Is.False);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.SameAs(prepared));
            Assert.That(registry.GetRuntimeStore(secondSlot, StoreRealm.Server), Is.SameAs(secondPrepared));
            Assert.That(context.TryCreateStoreHandle(prepared, out var handle), Is.True);
            Assert.That(handle.TryResolve(context, out _), Is.True);
        }

        [Test]
        public void OrdinaryPublicationCannotTransferStagingFromClosedLife()
        {
            using var world = new World(nameof(OrdinaryPublicationCannotTransferStagingFromClosedLife));
            using var context = CreateContext(world);
            context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("restore-late");
            var prepared = registry.PrepareRestoreStore(slot, StoreRealm.Server);
            var replica = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(replica, 7u);
            var detached = registry.CreateDetachedStore("detached-late", StoreRealm.Client);

            var currentLife = context.BeginLife();

            Assert.That(prepared.Retired, Is.True);
            Assert.That(replica.Retired, Is.True);
            Assert.That(detached.Retired, Is.True);
            Assert.Catch<InvalidOperationException>(() => registry.PublishPreparedRestoreStores(new[] { prepared }, null));
            Assert.Catch<InvalidOperationException>(() => registry.PublishPreparedReplicaStore(replica));
            Assert.That(context.CurrentLife, Is.SameAs(currentLife));
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.Null);
        }

        [Test]
        public void RetiredStoreCannotBeRegisteredOrRestored()
        {
            using var world = new World(nameof(RetiredStoreCannotBeRegisteredOrRestored));
            using var context = CreateContext(world);
            context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("restore-retired");
            var prepared = registry.PrepareRestoreStore(slot, StoreRealm.Server);
            prepared.Retire();

            Assert.Throws<InvalidOperationException>(() => prepared.Create());
            Assert.Catch<InvalidOperationException>(() => registry.SetRuntimeStore(prepared));
            Assert.Catch<InvalidOperationException>(() => registry.PublishPreparedRestoreStores(new[] { prepared }, null));
            Assert.That(prepared.Retired, Is.True);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Server), Is.Null);
        }

        [Test]
        public void AuthoritySlotKeepsIncreasingAcrossSequentialContexts()
        {
            using var firstWorld = new World("phase3-authority-first");
            using var secondWorld = new World("phase3-authority-second");
            var slot = new FixedString32Bytes("process-authority-slot");
            uint firstEpoch;
            uint firstGeneration;
            using (var first = CreateContext(firstWorld, RuntimeExecutionRole.ServerAuthoritative))
            {
                first.BeginLife();
                var store = first.Stores.GetOrAddRuntimeStore(slot);
                firstEpoch = store.Epoch;
                firstGeneration = store.StoreGeneration;
            }

            using var second = CreateContext(secondWorld, RuntimeExecutionRole.ServerAuthoritative);
            second.BeginLife();
            var secondStore = second.Stores.GetOrAddRuntimeStore(slot);
            Assert.That(secondStore.Epoch, Is.GreaterThan(firstEpoch));
            Assert.That(secondStore.StoreGeneration, Is.GreaterThan(firstGeneration));
        }

        [Test]
        public void ReplicaSessionAcceptsLowerRemoteGenerationWithNewLocalEpoch()
        {
            using var world = new World(nameof(ReplicaSessionAcceptsLowerRemoteGenerationWithNewLocalEpoch));
            using var context = CreateContext(world, RuntimeExecutionRole.ClientReplica);
            context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("process-replica-slot");
            registry.BeginReplicaSession(new[] { slot });
            var first = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(first, 23u);
            registry.PublishPreparedReplicaStore(first, StoreNetDir.None);
            Assert.That(first.StoreGeneration, Is.EqualTo(23u));
            Assert.That(context.TryCreateStoreHandle(first, out var firstHandle), Is.True);

            var rebuilt = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(rebuilt, 23u);
            registry.PublishPreparedReplicaStore(rebuilt, StoreNetDir.None);
            Assert.That(rebuilt.Epoch, Is.GreaterThan(first.Epoch));
            Assert.That(rebuilt.StoreGeneration, Is.EqualTo(first.StoreGeneration));
            Assert.That(firstHandle.TryResolve(context, out _), Is.False);

            Assert.That(registry.RemoveRuntimeStore(slot, StoreRealm.Client), Is.True);
            registry.BeginReplicaSession(new[] { slot });
            var second = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(second, 2u);
            registry.PublishPreparedReplicaStore(second, StoreNetDir.None);

            Assert.That(second.StoreGeneration, Is.EqualTo(2u));
            Assert.That(second.Epoch, Is.GreaterThan(rebuilt.Epoch));
            Assert.That(first.Retired, Is.True);
            Assert.That(firstHandle.TryResolve(context, out _), Is.False);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Client), Is.SameAs(second));
        }

        [Test]
        public void OwnedAssetInstancesUseIsolatedIdentityAndRestoreItsSequence()
        {
            using var firstWorld = new World("phase4-identity-first");
            using var secondWorld = new World("phase4-identity-second");
            var initial = new RuntimeDeterministicIdentityState(0, "scope", 0UL);
            using var first = CreateContext(firstWorld, deterministicIdentity: initial);
            using var second = CreateContext(secondWorld, deterministicIdentity: initial);
            first.BeginLife();
            second.BeginLife();
            var firstStore = first.Stores.GetOrAddRuntimeStore("identity");
            var secondStore = second.Stores.GetOrAddRuntimeStore("identity");
            var asset = new GameAssetReference(new GameAssetKey("session-store-fixture", "static", "empty", "1.0.0"));
            var supplied = Hash128.Parse("421fbea87a6b4e7da1eaaec9a5dbf3b1");

            Assert.That(GameAssetInstanceFactory.CreateForStore(firstStore, asset, supplied).InstanceGuid, Is.EqualTo(supplied));
            Assert.That(first.Identity.State.NextSequence, Is.EqualTo(0UL));
            var firstInstance = GameAssetInstanceFactory.CreateForStore(firstStore, asset);
            var saved = first.Identity.State;
            var nextInstance = GameAssetInstanceFactory.CreateForStore(firstStore, asset);
            Assert.That(firstInstance.InstanceGuid.ToString(), Is.EqualTo("b6fd666e27f7255a3353cb2f23a26221"));
            Assert.That(nextInstance.InstanceGuid.ToString(), Is.EqualTo("54a6599aa75d80a9f5102699ba585dba"));
            Assert.That(GameAssetInstanceFactory.CreateForStore(secondStore, asset).InstanceGuid, Is.EqualTo(firstInstance.InstanceGuid));

            first.Identity.Restore(saved);
            Assert.That(GameAssetInstanceFactory.CreateForStore(firstStore, asset).InstanceGuid, Is.EqualTo(nextInstance.InstanceGuid));
            Assert.That(second.Identity.State.NextSequence, Is.EqualTo(1UL));

            first.BeginLife();
            Assert.Throws<InvalidOperationException>(() => GameAssetInstanceFactory.CreateForStore(firstStore, asset));
            Assert.That(first.Identity.State.NextSequence, Is.EqualTo(2UL));
        }

        [Test]
        public void GuidFallbackDoesNotConsumeAnotherSessionIdentity()
        {
            using var world = new World("GUID fallback");
            using var deterministicWorld = new World("Deterministic identities");
            using var context = CreateContext(world);
            using var deterministic = CreateContext(deterministicWorld, deterministicIdentity: new RuntimeDeterministicIdentityState(0, "scope", 0));
            context.BeginLife();
            deterministic.BeginLife();
            var store = context.Stores.GetOrAddRuntimeStore("identity-fallback");
            var seeded = deterministic.Stores.GetOrAddRuntimeStore(store.Id);
            var asset = new GameAssetReference(RuntimeSessionTestContent.AssetKey);

            Assert.That(GameAssetInstanceFactory.CreateForStore(store, asset).InstanceGuid.isValid, Is.True);
            Assert.That(deterministic.Identity.State.NextSequence, Is.EqualTo(0UL));
            Assert.That(GameAssetInstanceFactory.CreateForStore(seeded, asset).InstanceGuid.ToString(), Is.EqualTo("b6fd666e27f7255a3353cb2f23a26221"));
            Assert.That(GameAssetInstanceFactory.CreateForStore(seeded, asset).InstanceGuid.ToString(), Is.EqualTo("54a6599aa75d80a9f5102699ba585dba"));
        }

        [Test]
        public void WorldSystemsOnlyReconcileEntitiesInTheirBoundSession()
        {
            using var firstWorld = new World("phase4-ecs-first");
            using var secondWorld = new World("phase4-ecs-second");
            using var unboundWorld = new World("phase4-ecs-unbound");
            firstWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            secondWorld.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            using var first = CreateContext(firstWorld);
            using var second = CreateContext(secondWorld);
            first.BeginLife();
            second.BeginLife();

            const string storeId = "ecs-world-shared";
            var firstStore = first.Stores.GetOrAddRuntimeStore(storeId);
            var secondStore = second.Stores.GetOrAddRuntimeStore(storeId);
            var firstObject = firstStore.Create();
            var secondObject = secondStore.Create();
            Assert.That(firstObject.InstanceId, Is.EqualTo(secondObject.InstanceId));

            var firstEntity = CreateTrackedEntity(firstWorld, firstObject.RuntimeInstance);
            var secondEntity = CreateTrackedEntity(secondWorld, secondObject.RuntimeInstance);
            var foreignEntity = CreateTrackedEntity(firstWorld, secondObject.RuntimeInstance);
            var unboundEntity = CreateTrackedEntity(unboundWorld, firstObject.RuntimeInstance);

            firstWorld.GetOrCreateSystemManaged<DestroyStaleRuntimeEntitiesSystem>().Update();
            secondWorld.GetOrCreateSystemManaged<DestroyStaleRuntimeEntitiesSystem>().Update();
            unboundWorld.GetOrCreateSystemManaged<DestroyStaleRuntimeEntitiesSystem>().Update();

            Assert.That(firstWorld.EntityManager.Exists(firstEntity), Is.True);
            Assert.That(secondWorld.EntityManager.Exists(secondEntity), Is.True);
            Assert.That(firstWorld.EntityManager.Exists(foreignEntity), Is.False);
            Assert.That(unboundWorld.EntityManager.Exists(unboundEntity), Is.True);

            firstWorld.GetOrCreateSystemManaged<RuntimeInstanceLinkerSystem>().Update();
            secondWorld.GetOrCreateSystemManaged<RuntimeInstanceLinkerSystem>().Update();

            Assert.That(firstStore.TryGetEntity(firstObject.InstanceId, out var firstLink), Is.True);
            Assert.That(firstLink, Is.EqualTo(firstEntity));
            Assert.That(secondStore.TryGetEntity(secondObject.InstanceId, out var secondLink), Is.True);
            Assert.That(secondLink, Is.EqualTo(secondEntity));
        }

        [Test]
        public void RebindingWorldReconcilesAgainWhenLifecycleRevisionRepeats()
        {
            using var world = new World(nameof(RebindingWorldReconcilesAgainWhenLifecycleRevisionRepeats));
            const string storeId = "ecs-world-rebind";
            using var first = CreateContext(world);
            first.BeginLife();
            var store = first.Stores.GetOrAddRuntimeStore(storeId);
            var oldEntity = CreateTrackedEntity(world, store.Create().RuntimeInstance);
            var system = world.GetOrCreateSystemManaged<DestroyStaleRuntimeEntitiesSystem>();
            system.Update();
            Assert.That(world.EntityManager.Exists(oldEntity), Is.True);

            Assert.Throws<InvalidOperationException>(() => CreateContext(world));
            Assert.That(RuntimeSessionWorldBinding.TryGet(world, out var owner), Is.True);
            Assert.That(owner, Is.SameAs(first));
            var priorRevision = first.Stores.LifecycleRevision;
            var prepared = first.Stores.PrepareRestoreStore("ecs-abandoned-preparation", StoreRealm.Server);
            var preparedEntity = CreateTrackedEntity(world, prepared.Create().RuntimeInstance);
            var removed = first.Stores.GetOrAddRuntimeStore("ecs-removed-before-close");
            var removedEntity = CreateTrackedEntity(world, removed.Create().RuntimeInstance);
            world.EntityManager.SetEnabled(removedEntity, false);
            Assert.That(first.Stores.RemoveRuntimeStore(removed.Id, StoreRealm.Server), Is.True);
            Assert.That(world.EntityManager.Exists(removedEntity), Is.False);
            first.Dispose();
            Assert.That(world.EntityManager.Exists(oldEntity), Is.False);
            Assert.That(world.EntityManager.Exists(preparedEntity), Is.False);

            using var second = CreateContext(world);
            second.BeginLife();
            second.Stores.GetOrAddRuntimeStore(storeId).Create();
            Assert.That(second.Stores.LifecycleRevision, Is.EqualTo(priorRevision));
            system.Update();

            Assert.That(world.EntityManager.Exists(oldEntity), Is.False);
        }

        [Test]
        public void WorldDisposedDuringStorePublicationClosesItsSessionAfterPublication()
        {
            var world = new World(nameof(WorldDisposedDuringStorePublicationClosesItsSessionAfterPublication));
            try
            {
                using var context = CreateContext(world);
                var life = context.BeginLife();
                var closeCount = 0;
                context.Closed += _ => closeCount++;
                context.Stores.StoreLifecycleChanged += change =>
                {
                    if (change.Kind == RuntimeStoreLifecycleKind.Registered)
                        world.Dispose();
                };

                var store = context.Stores.GetOrAddRuntimeStore("world-close-publish");

                Assert.That(world.IsCreated, Is.False);
                Assert.That(context.IsDisposed, Is.True);
                Assert.That(life.CancellationToken.IsCancellationRequested, Is.True);
                Assert.That(store.Retired, Is.True);
                Assert.That(closeCount, Is.EqualTo(1));
                Assert.That(RuntimeSessionDirectory.Capture().Any(info => info.SessionId == context.SessionId), Is.False);
            }
            finally
            {
                if (world.IsCreated)
                    world.Dispose();
            }
        }

        [Test]
        public void FailedWorldRebindingKeepsRegistryAndClosingRemovesProjections()
        {
            using var world = new World("Original owner");
            using var other = new World("Unused World");
            using var first = CreateContext(world);
            first.BeginLife();
            var store = first.Stores.GetOrAddRuntimeStore("during-world-binding");
            var entity = CreateTrackedEntity(world, store.Create().RuntimeInstance);

            Assert.Throws<InvalidOperationException>(() => CreateContext(world));
            Assert.That(RuntimeSessionWorldBinding.TryGetStores(world, out var registry), Is.True);
            Assert.That(registry, Is.SameAs(first.Stores));
            Assert.That(RuntimeSessionWorldBinding.TryGetStores(other, out _), Is.False);
            Assert.That(registry.GetOrAddRuntimeStore("after-rejection").World, Is.SameAs(world));

            first.Dispose();
            Assert.That(world.EntityManager.Exists(entity), Is.False);
            using var replacement = CreateContext(world);
            replacement.BeginLife();
            replacement.Stores.GetOrAddRuntimeStore(store.Id).Create();
            Assert.That(RuntimeSessionWorldBinding.TryGet(world, out var current), Is.True);
            Assert.That(current, Is.SameAs(replacement));
        }

        [Test]
        public void PreparedReplicaCannotPublishIntoAnotherSessionsWorld()
        {
            using var original = new World("Staging World");
            using var destination = new World("Unrelated World");
            using var source = CreateContext(original, RuntimeExecutionRole.ClientReplica);
            using var target = CreateContext(destination, RuntimeExecutionRole.ClientReplica);
            source.BeginLife();
            target.BeginLife();
            var store = source.Stores.PrepareReplicaStore("replica-world", 1);

            Assert.Throws<InvalidOperationException>(() => target.Stores.PublishPreparedReplicaStore(store, StoreNetDir.None));
            Assert.That(target.Stores.GetRuntimeStore(store.Id, StoreRealm.Client), Is.Null);
            Assert.That(store.World, Is.SameAs(original));
            Assert.That(source.Stores.PublishPreparedReplicaStore(store, StoreNetDir.None), Is.SameAs(store));
        }

        [Test]
        public void ExternalWorldDisposalWaitsForDirectStoreFlush()
        {
            var world = new World(nameof(ExternalWorldDisposalWaitsForDirectStoreFlush));
            try
            {
                using var context = CreateContext(world);
                var life = context.BeginLife();
                var store = context.Stores.GetOrAddRuntimeStore("external-world-flush");
                var listenerCalls = 0;
                var disposedDuringNotification = true;
                var creationRejectedDuringNotification = false;
                store.StructureChanges += _ =>
                {
                    listenerCalls++;
                    world.Dispose();
                    disposedDuringNotification = context.IsDisposed;
                    try
                    {
                        store.Create();
                    }
                    catch (ObjectDisposedException)
                    {
                        creationRejectedDuringNotification = true;
                    }
                };
                store.Create();
                store.FlushToQuiescence();
                Assert.That(listenerCalls, Is.EqualTo(1));
                Assert.That(disposedDuringNotification, Is.False);
                Assert.That(creationRejectedDuringNotification, Is.True);
                Assert.That(context.IsDisposed && store.Retired, Is.True);
                Assert.That(life.CancellationToken.IsCancellationRequested, Is.True);
            }
            finally
            {
                if (world.IsCreated)
                    world.Dispose();
            }
        }

        [Test]
        public void ExplicitRootsAndRealmLocksStayIsolatedBetweenSessions()
        {
            var root = Path.Combine(Path.GetTempPath(), nameof(ExplicitRootsAndRealmLocksStayIsolatedBetweenSessions) + "-" + Guid.NewGuid().ToString("N"));
            try
            {
                var firstBase = Path.Combine(root, "first");
                var secondBase = Path.Combine(root, "second");
                var firstAssets = Path.Combine(root, "assets-first");
                var secondAssets = Path.Combine(root, "assets-second");
                WriteAssetPackage(firstBase, "base", "421fbea87a6b4e7da1eaaec9a5dbf3b1");
                WriteAssetPackage(secondBase, "base", "421fbea87a6b4e7da1eaaec9a5dbf3b2");
                WriteAssetPackage(Path.Combine(secondAssets, "addon"), "addon", "421fbea87a6b4e7da1eaaec9a5dbf3b3");

                var codecs = new RuntimePatchCodecRegistry("explicit-root-fixture");
                Assert.Throws<FileNotFoundException>(() => new GameAssetRuntimeEnvironment(
                    codecs, RuntimeTemplatePatchCodecContext.Instance, null, Path.Combine(root, "missing"), secondAssets));
                using var firstContent = new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, null, firstBase, firstAssets);
                using var secondContent = new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, null, secondBase, secondAssets);
                using var firstWorld = new World("First explicit asset root");
                using var secondWorld = new World("Second explicit asset root");
                using var first = new RuntimeSessionContext(new RuntimeSessionOptions(RuntimeExecutionRole.OfflineAuthoritative, firstWorld, firstContent, deterministicIdentity: null));
                using var second = new RuntimeSessionContext(new RuntimeSessionOptions(RuntimeExecutionRole.ClientReplica, secondWorld, secondContent, deterministicIdentity: null));

                Assert.That(first.Content.MountedModules.Select(module => module.ModuleId), Is.EqualTo(new[] { "base" }));
                Assert.That(second.Content.MountedModules.Select(module => module.ModuleId), Is.EqualTo(new[] { "base", "addon" }));
                Assert.That(first.Content.MountedModules[0].ContentHash, Is.Not.EqualTo(second.Content.MountedModules[0].ContentHash));
                Assert.That(first.Content.ContentTypeCatalogHash, Is.EqualTo(ContentTypeCatalog.Hash));
                Assert.Throws<InvalidOperationException>(() => ContentTypeCatalog.Install(ContentTypeCatalog.Entries, ContentTypeCatalog.Hash));

                var lockName = new FixedString32Bytes("shared-content-lock");
                var firstLocks = first.Content.Locks;
                var secondLocks = second.Content.Locks;
                firstLocks.Set(lockName, StoreRealm.Server, first.Content.LibraryLock);
                secondLocks.Set(lockName, StoreRealm.Server, second.Content.LibraryLock);
                var baseKey = new GameAssetKey("base", "static", "empty", "1.0.0");
                Assert.That(firstLocks.TryResolve(lockName, StoreRealm.Server, baseKey, out var firstAsset), Is.True);
                Assert.That(secondLocks.TryResolve(lockName, StoreRealm.Server, baseKey, out var secondAsset), Is.True);
                Assert.That(firstAsset.GUID, Is.EqualTo(Hash128.Parse("421fbea87a6b4e7da1eaaec9a5dbf3b1")));
                Assert.That(secondAsset.GUID, Is.EqualTo(Hash128.Parse("421fbea87a6b4e7da1eaaec9a5dbf3b2")));
                Assert.That(firstLocks.TryGet(lockName, StoreRealm.Client, out _), Is.False);
                first.Dispose();
                Assert.Throws<ObjectDisposedException>(() => firstLocks.Set(lockName, StoreRealm.Server, null));
                Assert.That(secondLocks.TryGet(lockName, StoreRealm.Server, out var secondLock), Is.True);
                Assert.That(secondLock, Is.SameAs(second.Content.LibraryLock));
                Assert.That(firstContent.IsDisposed || secondContent.IsDisposed, Is.False);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void StartupTablesCannotBeReplacedWhileAContextIsLive()
        {
            using var world = new World(nameof(StartupTablesCannotBeReplacedWhileAContextIsLive));
            using var context = CreateContext(world);
            var serializer = RuntimePayloadSerialization.Current;
            var typeManifest = new Manifest
            {
                Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
                Types = new List<Entry>(),
            };

            Assert.Throws<InvalidOperationException>(() => RuntimePayloadSerialization.SetSerializer(serializer));
            Assert.Throws<InvalidOperationException>(() => RuntimePayloadSerialization.ResetToDefault());
            Assert.Throws<InvalidOperationException>(() => RuntimeComponentTypeRegistry.InitializeFromManifest(typeManifest));
            Assert.Throws<InvalidOperationException>(() => RuntimeComponentTypeRegistry.InitializeScoped(typeManifest));
            Assert.That(RuntimePayloadSerialization.Current, Is.SameAs(serializer));

            context.Dispose();
            RuntimePayloadSerialization.SetSerializer(serializer);
            using var temporaryTypes = RuntimeComponentTypeRegistry.InitializeScoped(typeManifest);
        }

        private static void WriteAssetPackage(string root, string module, string assetGuid)
        {
            const string document = "static/empty/empty@1.0.0.json";
            var path = Path.Combine(root, document);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var key = new GameAssetKey(module, "static", "empty", "1.0.0");
            var source = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                var guid = Hash128.Parse(assetGuid);
                source.ResetToDefault(key, guid);
                File.WriteAllText(path, source.ToJson());
                var manifest = new JObject
                {
                    ["Mod"] = module,
                    ["ManifestVersion"] = 1,
                    ["GeneratedUtc"] = "2026-11-25T00:00:00Z",
                    ["Assets"] = new JArray(new JObject
                    {
                        ["Key"] = JObject.FromObject(key, GameAssetJson.JsonSerializer),
                        ["GUID"] = assetGuid,
                        ["RelativeJsonPath"] = document,
                    }),
                };
                File.WriteAllText(Path.Combine(root, ModManifest.FILE_NAME), manifest.ToString());
            }
            finally
            {
                Object.DestroyImmediate(source);
            }
        }

        private static Entity CreateTrackedEntity(World world, RuntimeInstance instance)
        {
            var manager = world.EntityManager;
            var entity = manager.CreateEntity(ComponentType.ReadWrite<RuntimeInstance>(), ComponentType.ReadWrite<RuntimeRealm>(), ComponentType.ReadWrite<RuntimeEntityDestroyState>());
            manager.SetComponentData(entity, instance);
            manager.SetComponentData(entity, new RuntimeRealm { Realm = StoreRealm.Server });
            return entity;
        }
        [Test]
        public void AbortedReplicaPreparationKeepsPublishedGenerationAndFreesStagingKey()
        {
            using var world = new World(nameof(AbortedReplicaPreparationKeepsPublishedGenerationAndFreesStagingKey));
            using var context = CreateContext(world, RuntimeExecutionRole.ClientReplica);
            context.BeginLife();
            var registry = context.Stores;
            var slot = new FixedString32Bytes("replica-abort");
            var staging = new RuntimeReplicaStagingRealms(context);

            var active = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(active, 3);
            registry.PublishPreparedReplicaStore(active, StoreNetDir.None);

            var canceled = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(canceled, 4);
            staging.AddPreparedStore(canceled, Array.Empty<long>());
            canceled.Retire();
            Assert.That(staging.PreparedStoreCount, Is.Zero);
            Assert.That(registry.GetRuntimeStore(slot, StoreRealm.Client), Is.SameAs(active));

            var closedWithLife = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(closedWithLife, 3);
            staging.AddPreparedStore(closedWithLife, Array.Empty<long>());
            context.BeginLife();
            Assert.That(staging.PreparedStoreCount, Is.Zero);

            var newPreparation = registry.CreateDetachedStore(slot, StoreRealm.Client);
            registry.PrepareReplicaStore(newPreparation, 3);
            staging.AddPreparedStore(newPreparation, Array.Empty<long>());
            Assert.That(newPreparation.Epoch, Is.GreaterThan(closedWithLife.Epoch));
            Assert.That(staging.PreparedStoreCount, Is.EqualTo(1));
        }

        [Test]
        public void RejectedNestedRestoreRetiresItsPreparedStore()
        {
            using var world = new World(nameof(RejectedNestedRestoreRetiresItsPreparedStore));
            using var context = CreateContext(world);
            var life = context.BeginLife();
            var registry = context.Stores;
            var live = registry.GetOrAddRuntimeStore("restore-nested");
            var prepared = registry.PrepareRestoreStore(live.Id, StoreRealm.Server);
            void RejectNestedRestore(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> _)
            {
                Assert.Throws<InvalidOperationException>(() =>
                    registry.PublishPreparedRestoreStores(new[] { prepared }, null, replaceRealm: true, beginNewLife: true));
            }

            registry.ServerStores.AddListener(RejectNestedRestore);
            try
            {
                registry.GetOrAddRuntimeStore("restore-trigger");
            }
            finally
            {
                registry.ServerStores.RemoveListener(RejectNestedRestore);
            }

            Assert.That(prepared.Retired, Is.True);
            Assert.That(life.IsCurrent, Is.True);
            Assert.That(registry.GetRuntimeStore(live.Id, StoreRealm.Server), Is.SameAs(live));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReplacementBlocksOldStoreWritesBeforeBindingObservers(bool replica)
        {
            using var world = new World(nameof(ReplacementBlocksOldStoreWritesBeforeBindingObservers));
            using var context = CreateContext(world, replica ? RuntimeExecutionRole.ClientReplica : RuntimeExecutionRole.OfflineAuthoritative);
            context.BeginLife();
            var registry = context.Stores;
            var realm = replica ? StoreRealm.Client : StoreRealm.Server;
            var old = registry.GetOrAddRuntimeStore("retire-on-commit", realm: realm);
            var replacement = replica
                ? registry.CreateDetachedStore(old.Id, realm)
                : registry.PrepareRestoreStore(old.Id, realm);
            if (replica)
                registry.PrepareReplicaStore(replacement, old.StoreGeneration);

            var observed = false;
            void ObserveCommit(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stores)
            {
                observed = ReferenceEquals(stores[old.Id], replacement);
                Assert.That(old.TryAdmitWrite(RuntimeStore.STORE_ROOT_OBJECT_ID, 1), Is.EqualTo(RuntimeStoreWriteResult.Retired));
                Assert.Throws<InvalidOperationException>(() => old.Create());
            }

            var binding = replica ? registry.ClientStores : registry.ServerStores;
            binding.AddListener(ObserveCommit);
            try
            {
                if (replica)
                    registry.PublishPreparedReplicaStore(replacement, StoreNetDir.None);
                else
                    registry.PublishPreparedRestoreStores(new[] { replacement }, null);
            }
            finally
            {
                binding.RemoveListener(ObserveCommit);
            }
            Assert.That(observed, Is.True);
            Assert.That(old.Retired, Is.True);
        }

        [Test]
        public async Task LateCallbackAndTaskCannotMutateTheRestoredLife()
        {
            using var world = new World(nameof(LateCallbackAndTaskCannotMutateTheRestoredLife));
            using var context = CreateContext(world);
            var source = context.BeginLife();
            var registry = context.Stores;
            var old = registry.GetOrAddRuntimeStore("async-life-restore");
            Assert.That(context.TryCreateStoreHandle(old, out var handle), Is.True);
            var writes = 0;
            void Complete()
            {
                if (!source.IsCurrent || !handle.TryResolve(context, out var store))
                    return;
                store.Create();
                writes++;
            }

            var release = new TaskCompletionSource<bool>();
            async Task CompleteAfterRelease()
            {
                await release.Task;
                Complete();
            }
            var continuation = CompleteAfterRelease();

            var restored = registry.PrepareRestoreStore(old.Id, StoreRealm.Server);
            registry.PublishPreparedRestoreStores(new[] { restored }, null, replaceRealm: true, beginNewLife: true);
            Assert.That(source.CancellationToken.IsCancellationRequested, Is.True);
            Complete();
            release.SetResult(true);
            await continuation;

            Assert.That(writes, Is.Zero);
            Assert.That(handle.TryResolve(context, out _), Is.False);
            Assert.That(registry.GetRuntimeStore(old.Id, StoreRealm.Server), Is.SameAs(restored));
        }

        [Test]
        public void NewDomainsCloseInReverseOrderAndAggregateEveryFailure()
        {
            using var world = new World(nameof(NewDomainsCloseInReverseOrderAndAggregateEveryFailure));
            using var context = CreateContext(world);
            var life = context.BeginLife();
            var order = new List<int>();
            var firstFailure = new InvalidOperationException("First test domain");
            var lastFailure = new InvalidOperationException("Last test domain");
            context.Domains.Attach(new RecordingDomain(() =>
            {
                order.Add(1);
                throw firstFailure;
            }));
            context.Domains.Attach(new RecordingDomain(() => order.Add(2)));
            life.Domains.Attach(new RecordingDomain(() =>
            {
                order.Add(3);
                throw lastFailure;
            }));
            life.Domains.Attach(new RecordingDomain(() => order.Add(4)));

            var error = Assert.Throws<AggregateException>(context.Dispose);

            Assert.That(order, Is.EqualTo(new[] { 4, 3, 2, 1 }));
            Assert.That(error.Flatten().InnerExceptions, Is.EqualTo(new[] { lastFailure, firstFailure }));
        }

        [Test]
        public void DisposeReportsComponentFailureAndCompletesLifeAndContextCleanupInOrder()
        {
            using var world = new World(nameof(DisposeReportsComponentFailureAndCompletesLifeAndContextCleanupInOrder));
            world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            using var context = CreateContext(world);
            var life = context.BeginLife();
            var calls = new List<string>();
            var store = context.Stores.GetOrAddRuntimeStore("cleanup-order");
            var obj = store.Create();
            obj.AddOrReplaceById(1, new ThrowingComponent(calls));
            obj.AddOrReplaceById(2, new CleanupComponent(calls));
            using var cancellation = life.CancellationToken.Register(() => calls.Add("cancel"));
            life.TryAddResource(new RecordingDomain(() => calls.Add("resource-one")));
            life.TryAddResource(new RecordingDomain(() => calls.Add("resource-two")));
            life.TryAddCleanup(() => calls.Add("cleanup-one"));
            life.TryAddCleanup(() => calls.Add("cleanup-two"));
            life.TryAddUnsubscription(() => calls.Add("unsubscribe"));
            life.Domains.Attach(new RecordingDomain(() => calls.Add("life-domain")));
            context.Domains.Attach(new RecordingDomain(() => calls.Add("context-domain")));
            var sessionId = context.SessionId;
            var worldDetached = false;
            var directoryCleared = true;
            context.Closed += closed =>
            {
                worldDetached = !RuntimeSessionWorldBinding.TryGet(world, out _);
                foreach (var remaining in RuntimeSessionDirectory.Capture())
                {
                    if (remaining.SessionId == sessionId)
                        directoryCleared = false;
                }
                calls.Add("closed");
            };

            var failure = Assert.Throws<AggregateException>(() => context.Dispose());
            Assert.That(failure.Flatten().InnerExceptions.Any(error => error.Message == "injected component teardown failure"), Is.True);
            Assert.That(calls, Is.EqualTo(new[]
            {
                "cancel", "resource-two", "resource-one", "cleanup-two", "cleanup-one", "unsubscribe",
                "throwing-component", "other-component", "dispose-throwing", "dispose-other", "life-domain",
                "context-domain", "closed",
            }));
            Assert.That(worldDetached && directoryCleared, Is.True);
            Assert.That(store.Retired, Is.True);
            Assert.Throws<ObjectDisposedException>(() => store.Create());
            Assert.Throws<ObjectDisposedException>(() => context.Stores.GetOrAddRuntimeStore("after-close"));
            var count = calls.Count;
            context.Dispose();
            Assert.That(calls.Count, Is.EqualTo(count));
            TestContext.WriteLine(string.Join(" -> ", calls));
        }

        private sealed class RecordingDomain : IRuntimeSessionDomain
        {
            private readonly Action _onDispose;
            public RecordingDomain(Action onDispose) => _onDispose = onDispose;
            public void Dispose() => _onDispose();
        }

        public sealed class ThrowingComponent : GameRuntimeComponent, IDisposable
        {
            private readonly List<string> _calls;
            public ThrowingComponent() { }
            public ThrowingComponent(List<string> calls) => _calls = calls;
            public override void DestroyForRuntime(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject obj, Entity entity)
            {
                _calls.Add("throwing-component");
                throw new InvalidOperationException("injected component teardown failure");
            }
            public void Dispose() => _calls.Add("dispose-throwing");
        }

        public sealed class CleanupComponent : GameRuntimeComponent, IDisposable
        {
            private readonly List<string> _calls;
            public CleanupComponent() { }
            public CleanupComponent(List<string> calls) => _calls = calls;
            public override void DestroyForRuntime(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject obj, Entity entity) =>
                _calls.Add("other-component");
            public void Dispose() => _calls.Add("dispose-other");
        }

        private RuntimeSessionContext CreateContext(World world, RuntimeExecutionRole role = RuntimeExecutionRole.OfflineAuthoritative, RuntimeDeterministicIdentityState? deterministicIdentity = null) =>
            _testContent.CreateContext(world, role, deterministicIdentity);
    }

    internal sealed class RuntimeSessionTestContent : IDisposable
    {
        private readonly IDisposable _catalog;
        private readonly IDisposable _componentTypes;
        private readonly GameAssetRuntimeEnvironment _content;
        private readonly GameObject _scheduler;

        internal RuntimeSessionTestContent(bool preserveInstalledRuntimeTypes = false)
        {
            try
            {
                _catalog = ContentTypeCatalogTestScope.Push();
                if (!preserveInstalledRuntimeTypes || !RuntimeComponentTypeRegistry.IsInitialized)
                {
                    _componentTypes = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
                    {
                        Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
                        Types = new List<Entry>(),
                    });
                }
                _content = CreateContent();
                if (CoroutineParent.GetNoCheck() == null)
                {
                    _scheduler = new GameObject(nameof(RuntimeSessionTestContent));
                    _scheduler.AddComponent<CoroutineParent>();
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal RuntimeSessionContext CreateContext(World world, RuntimeExecutionRole role = RuntimeExecutionRole.OfflineAuthoritative, RuntimeDeterministicIdentityState? deterministicIdentity = null, string label = null) =>
            new(new RuntimeSessionOptions(role, world, _content, deterministicIdentity, label));

        public void Dispose()
        {
            try
            {
                _content?.Dispose();
            }
            finally
            {
                try
                {
                    _componentTypes?.Dispose();
                }
                finally
                {
                    try
                    {
                        _catalog?.Dispose();
                    }
                    finally
                    {
                        if (_scheduler != null)
                            Object.DestroyImmediate(_scheduler);
                    }
                }
            }
        }

        internal static GameAssetKey AssetKey => new("session-store-fixture", "static", "empty", "1.0.0");

        internal static GameAssetRuntimeEnvironment CreateContent()
        {
            const string documentPath = "static/empty/empty@1.0.0.json";
            var key = AssetKey;
            var moduleId = key.Mod;
            var guid = Hash128.Parse("421fbea87a6b4e7da1eaaec9a5dbf3b1");
            var source = ScriptableObject.CreateInstance<GameAsset>();
            GameAssetModuleContentFile file;
            try
            {
                source.ResetToDefault(key, guid);
                file = new GameAssetModuleContentFile(documentPath, "json", Encoding.UTF8.GetBytes(source.ToJson()));
            }
            finally
            {
                Object.DestroyImmediate(source);
            }

            try
            {
                var manifest = new ModManifest
                {
                    Mod = moduleId,
                    GeneratedUtc = "2026-11-25T00:00:00Z",
                    Assets = new List<ModManifestEntry> { new() { Key = key, GUID = guid, RelativeJsonPath = documentPath } },
                };
                using var snapshot = new GameAssetModuleContentSnapshot(moduleId, moduleId, manifest, new[] { file });
                var package = new ModPackage(snapshot);
                try
                {
                    var codecs = new RuntimePatchCodecRegistry("session-store-fixture");
                    return new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, new[] { package }, null);
                }
                finally
                {
                    package.ReleaseRuntimeAssets();
                }
            }
            finally
            {
                file.ReleaseStorage();
            }
        }
    }
}
