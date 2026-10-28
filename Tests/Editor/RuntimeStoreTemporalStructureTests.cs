using System;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStoreTemporalStructureTests
    {
        private const uint COMPONENT_TYPE = 900001;
        private World _world;
        private RuntimeStore _store;
        private GameObject _coroutineParent;

        [SetUp]
        public void SetUp()
        {
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeStoreTemporalStructureTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeStoreTemporalStructureTests));
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            RuntimeStores.SetupWorld(_world);
            _store = RuntimeStores.GetOrAddRuntimeStore("temporal-structure");
        }

        [TearDown]
        public void TearDown()
        {
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
        }

        [Test]
        public void WholeObjectIndexReplacementAndUndoPreserveGuidTopologyAndLifecycle()
        {
            var parent = Create();
            var child = Create();
            _store.AttachChild(parent.InstanceId, child.InstanceId, 0);
            _store.FlushToQuiescence();
            var parentComponent = parent.GetById(COMPONENT_TYPE) as RuntimeTemporalStructureFixture_GRC;
            var childComponent = child.GetById(COMPONENT_TYPE) as RuntimeTemporalStructureFixture_GRC;
            var owner = Claim(parent, child);
            var replacement = new GameRuntimeObject { InstanceId = parent.InstanceId, StoreId = _store.Id, Realm = _store.Realm };
            replacement.SetGuidRequired(parent.GUID);
            replacement.AddOrReplaceById(COMPONENT_TYPE, new RuntimeTemporalStructureFixture_GRC());
            var revision = _store.StoreRevision;
            var publish = _store.DirtyPublishVersion;
            using var plan = _store.PrepareTemporalStructure(owner, new[] { new RuntimeStoreTemporalObject(replacement), new RuntimeStoreTemporalObject(child, parent.InstanceId, 0, false) }, Array.Empty<RuntimeStoreTemporalComponent>());
            Assert.That(_store.TemporalOwnership.TryCloseWrites(owner), Is.True);

            plan.Apply();

            Assert.That(_store.TakeRO(parent.InstanceId), Is.SameAs(replacement));
            Assert.That(_store.TryGetId(parent.GUID, out var id), Is.True);
            Assert.That(id, Is.EqualTo(parent.InstanceId));
            Assert.That(_store.TryTakeParentRO(child.InstanceId, out var projectedParent), Is.True);
            Assert.That(projectedParent, Is.SameAs(replacement));
            Assert.That(_store.TryTakeChildren(parent.InstanceId, out var children), Is.True);
            Assert.That(children, Is.EqualTo(new[] { child.InstanceId }));
            Assert.That(parentComponent.DestroyCalls, Is.Zero);
            Assert.That(parentComponent.DisposeCalls, Is.Zero);
            Assert.That(childComponent.DestroyCalls, Is.Zero);
            Assert.That(plan.DetachedObjects, Is.EqualTo(new[] { parent }));

            plan.Undo();
            plan.Undo();
            _store.TemporalOwnership.OpenWrites(owner);

            Assert.That(_store.TakeRO(parent.InstanceId), Is.SameAs(parent));
            Assert.That(_store.TryTakeParentRO(child.InstanceId, out projectedParent), Is.True);
            Assert.That(projectedParent, Is.SameAs(parent));
            Assert.That(parentComponent.DestroyCalls, Is.Zero);
            Assert.That(parentComponent.DisposeCalls, Is.Zero);
            Assert.That(_store.StoreRevision, Is.EqualTo(revision));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(publish));
            Assert.That(_store.FlushToQuiescence(), Is.Zero);
        }

        [Test]
        public void MixedComponentReplacementAndUndoNeverDestroyOrDisposeItsBeforeImage()
        {
            var value = Create();
            var before = value.GetById(COMPONENT_TYPE) as RuntimeTemporalStructureFixture_GRC;
            var owner = new object();
            _store.TemporalOwnership.Register(owner, () => { });
            Assert.That(_store.TemporalOwnership.TryClaimPresence(owner, value.InstanceId, COMPONENT_TYPE), Is.True);
            var after = new RuntimeTemporalStructureFixture_GRC();
            using var plan = _store.PrepareTemporalStructure(owner, Array.Empty<RuntimeStoreTemporalObject>(), new[] { new RuntimeStoreTemporalComponent(value.InstanceId, COMPONENT_TYPE, after) });
            Assert.That(_store.TemporalOwnership.TryCloseWrites(owner), Is.True);

            plan.Apply();
            Assert.That(value.GetById(COMPONENT_TYPE), Is.SameAs(after));
            Assert.That(before.DestroyCalls, Is.Zero);
            Assert.That(before.DisposeCalls, Is.Zero);
            plan.Undo();
            _store.TemporalOwnership.OpenWrites(owner);

            Assert.That(value.GetById(COMPONENT_TYPE), Is.SameAs(before));
            Assert.That(before.DestroyCalls, Is.Zero);
            Assert.That(before.DisposeCalls, Is.Zero);
            Assert.That(value.ComponentsChanges, Is.Empty);
            Assert.That(value.StructureChanges, Is.Empty);
        }

        [Test]
        public void StructuralInstallAndAbortDoNotEnqueueOrdinaryHierarchyProjectionOrJournalWork()
        {
            var parent = Create();
            var child = Create();
            _store.AttachChild(parent.InstanceId, child.InstanceId, 0);
            _store.FlushToQuiescence();
            var parentEntity = parent.CreateEntity();
            child.CreateEntity();
            _world.GetExistingSystemManaged<EndSimulationEntityCommandBufferSystem>().Update();
            _store.FlushEntityHierarchy(_world.EntityManager);
            Assert.That(_world.EntityManager.GetBuffer<RuntimeChildEntity>(parentEntity).Length, Is.EqualTo(1));
            var owner = Claim(parent, child);
            var committed = 0;
            _store.CommittedBatch += _ => committed++;
            var revision = _store.StoreRevision;
            var publish = _store.DirtyPublishVersion;
            using var plan = _store.PrepareTemporalStructure(owner, new[] { new RuntimeStoreTemporalObject(child) }, Array.Empty<RuntimeStoreTemporalComponent>());
            Assert.That(_store.TemporalOwnership.TryCloseWrites(owner), Is.True);

            plan.Apply();
            _store.FlushEntityHierarchy(_world.EntityManager);

            Assert.That(_store.TryTakeParentRO(child.InstanceId, out _), Is.False);
            Assert.That(_world.EntityManager.GetBuffer<RuntimeChildEntity>(parentEntity).Length, Is.EqualTo(1), "Temporal native/projection changes belong to the prepared lifecycle participant.");
            plan.Undo();
            _store.TemporalOwnership.OpenWrites(owner);
            Assert.That(_store.FlushToQuiescence(), Is.Zero);
            _store.FlushEntityHierarchy(_world.EntityManager);
            Assert.That(_world.EntityManager.GetBuffer<RuntimeChildEntity>(parentEntity).Length, Is.EqualTo(1));
            Assert.That(committed, Is.Zero);
            Assert.That(_store.StoreRevision, Is.EqualTo(revision));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(publish));
        }

        [Test]
        public void TransientStructuralGuardRejectsUnselectedLifecycleBeforeAllocatorOrDirtyEffects()
        {
            var selected = Create();
            var independent = Create();
            var owner = Claim(selected);
            var nextId = _store.NextObjectId;
            Assert.That(_store.TemporalOwnership.TryCloseWrites(owner), Is.True);

            Assert.Throws<RuntimeStoreWriteBusyException>(() => _store.Create());
            Assert.That(_store.NextObjectId, Is.EqualTo(nextId));
            Assert.Throws<RuntimeStoreWriteBusyException>(() => independent.RemoveByTypeId(COMPONENT_TYPE));
            Assert.That(independent.GetById(COMPONENT_TYPE), Is.Not.Null);
            Assert.That(independent.StructureChanges, Is.Empty);
            Assert.That(_store.TryAdmitWrite(independent.InstanceId, COMPONENT_TYPE), Is.EqualTo(RuntimeStoreWriteResult.Success));
            _store.SetDirty(independent.InstanceId, COMPONENT_TYPE);
            Assert.That(independent.ComponentsChanges.ContainsKey(COMPONENT_TYPE), Is.True);
            _store.TemporalOwnership.OpenWrites(owner);
            Assert.That(_store.Create(), Is.Not.Null);
        }

        [Test]
        public void FailedStructuralOwnerKeepsAdmissionAndRetainedResourcesUntilItsSlotRetires()
        {
            var selected = Create();
            var independent = Create();
            var owner = Claim(selected);
            var resource = new RuntimeTemporalStructureDisposable();
            Assert.That(_store.TemporalOwnership.TryCloseWrites(owner), Is.True);
            _store.TemporalOwnership.MarkRecoveryFailed(owner);
            _store.TemporalOwnership.EndPublication(owner);
            _store.TemporalOwnership.RetainRecoveryResource(owner, resource);
            _store.TemporalOwnership.Unregister(owner);

            Assert.That(_store.TemporalOwnership.IsRecoveryFailed(owner), Is.True);
            Assert.Throws<RuntimeStoreWriteBusyException>(() => _store.Create());
            Assert.That(_store.TryAdmitWrite(independent.InstanceId, COMPONENT_TYPE), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(resource.DisposeCalls, Is.Zero);

            var replacement = new RuntimeStore(_store.Id, _store.Realm, _world);
            RuntimeStores.SetRuntimeStore(replacement);

            Assert.That(resource.DisposeCalls, Is.EqualTo(1));
            Assert.That(replacement.Create(), Is.Not.Null);
        }

        private GameRuntimeObject Create()
        {
            var value = _store.Create();
            value.AddOrReplaceById(COMPONENT_TYPE, new RuntimeTemporalStructureFixture_GRC());
            _store.SetDirty(value.InstanceId, COMPONENT_TYPE);
            _store.FlushToQuiescence();
            return value;
        }

        private object Claim(params GameRuntimeObject[] values)
        {
            var owner = new object();
            _store.TemporalOwnership.Register(owner, () => { });
            foreach (var value in values)
            {
                Assert.That(_store.TemporalOwnership.TryClaimStructure(owner, value.InstanceId), Is.True);
                Assert.That(_store.TemporalOwnership.TryClaim(owner, value.InstanceId, COMPONENT_TYPE), Is.True);
            }
            return owner;
        }
    }

    public class RuntimeTemporalStructureFixture_GRC : GameRuntimeComponent, IDisposable
    {
        public int DestroyCalls;
        public int DisposeCalls;
        public override void DestroyForRuntime(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e) => DestroyCalls++;
        public void Dispose() => DisposeCalls++;
    }

    public class RuntimeTemporalStructureDisposable : IDisposable
    {
        public int DisposeCalls;
        public void Dispose() => DisposeCalls++;
    }
}
