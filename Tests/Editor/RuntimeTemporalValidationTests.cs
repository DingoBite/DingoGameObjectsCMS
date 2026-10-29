using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalValidationTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _registry;
        private IDisposable _registryScope;
        private RuntimeStore _store;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalComponentHandle _component;
        private GameRuntimeObject _live;
        private World _world;
        private GameObject _coroutineParent;
        private uint _typeId;
        private uint _ordinaryType;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return _generated.CompileGeneratedCodecs();
            _registry = _generated.GetGeneratedRegistry();
            _typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _ordinaryType = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            RuntimeStores.ResetState();
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(CreateManifest());
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTemporalValidationTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _world = new World(nameof(RuntimeTemporalValidationTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore("temporal-validation");
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            _registryScope?.Dispose();
            _registryScope = null;
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void RepeatedHeadReadsReuseSuccessfulValidationWithoutRetainingReadLeases()
        {
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;

            for (var i = 0; i < 4; i++)
            {
                ReadHead(state);
            }

            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void RepeatedWorkspaceCallbacksReuseValidationAndKeepLiveAndConfirmedValuesIsolated()
        {
            var state = CreateState();
            Seed(state);
            Success(state.BeginPrediction(state.Confirmed, 9, out var workspace));
            Own(workspace);
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var calls = 0;

            for (var i = 0; i < 4; i++)
            {
                Success(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_component, value =>
                {
                    calls++;
                    value.Count++;
                    ReadHead(state);
                }));
            }

            Assert.That(calls, Is.EqualTo(4));
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
            Success(workspace.Copy<RuntimeSnapshotFixture_GRC>(_component, out var draft));
            Assert.That(draft.Count, Is.EqualTo(104));
            Assert.That(Component(_live).Count, Is.EqualTo(10));
            Success(state.TryReadConfirmed(state.Confirmed, out var confirmed));
            using (confirmed)
            {
                Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(100));
            }
        }

        [Test]
        public void SelectedDirtyBeforeFlushInvalidatesCachedStateAndPreservesAnIssuedRead()
        {
            var state = CreateState();
            Success(state.TryReadHead(state.Head, out var issued));
            using (issued)
            {
                var revision = _store.StoreRevision;
                var publish = _store.DirtyPublishVersion;
                var version = _store.TemporalOwnership.ValidationVersion;
                Component(_live).Count = 777;
                _store.SetDirty(_live.InstanceId, _typeId);

                Assert.That(_store.TemporalOwnership.ValidationVersion, Is.GreaterThan(version));
                Assert.That(_store.StoreRevision, Is.EqualTo(revision));
                Assert.That(_store.DirtyPublishVersion, Is.EqualTo(publish));
                Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                Assert.That(stale, Is.Null);
                Assert.That(issued.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
                Assert.That(Component(_live).Count, Is.EqualTo(777));
                Assert.That(_live.ComponentsChanges.ContainsKey(_typeId), Is.True);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void IndependentUnselectedOrOtherOwnerWriteKeepsSelectedStateCurrentWithAtMostOneRescan(bool otherOwner)
        {
            var foreignObject = otherOwner ? CreateObject(20) : null;
            var state = CreateState();
            if (otherOwner)
            {
                var foreignBudget = new RuntimeTemporalHistoryBudget(1_000_000, 16);
                var foreignHistory = Own(new RuntimeTemporalHistory(_registry, foreignBudget, 2, 2, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC))));
                Success(foreignHistory.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, foreignObject.InstanceId, out _));
            }
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var revision = _store.StoreRevision;
            var publish = _store.DirtyPublishVersion;

            if (otherOwner)
            {
                Component(foreignObject).Count = 888;
                _store.SetDirty(foreignObject.InstanceId, _typeId);
            }
            else
            {
                var ordinary = (RuntimeSnapshotReadonlyFixture_GRC)_live.GetById(_ordinaryType);
                ordinary.Value = new RuntimeSnapshotReadonlyValue(888);
                _store.SetDirty(_live.InstanceId, _ordinaryType);
            }
            ReadHead(state);
            var afterIndependentWrite = state.ValidationScanCount;
            ReadHead(state);

            Assert.That(afterIndependentWrite, Is.InRange(scans, scans + 1));
            Assert.That(state.ValidationScanCount, Is.EqualTo(afterIndependentWrite));
            Assert.That(_store.StoreRevision, Is.EqualTo(revision));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(publish));
            Assert.That(Component(_live).Count, Is.EqualTo(10));
            if (otherOwner)
                Assert.That(Component(foreignObject).Count, Is.EqualTo(888));
            else
                Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)_live.GetById(_ordinaryType)).Value.Number, Is.EqualTo(888));
        }

        [Test]
        public void OpenStructuralScopeNeverReusesValidationBeforeOrAfterSelectedReplacement()
        {
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;

            using (_store.BeginStructuralMutation())
            {
                Assert.That(_store.IsStructuralMutationInProgress, Is.True);
                Assert.That(_store.TemporalOwnership.CanCacheValidation, Is.False);
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.GreaterThan(scans));
                scans = state.ValidationScanCount;
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.GreaterThan(scans));
                _live.AddOrReplaceById(_typeId, Value(999));

                Assert.That(_store.IsStructuralMutationInProgress, Is.True);
                Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                Assert.That(stale, Is.Null);
            }

            Assert.That(_store.IsStructuralMutationInProgress, Is.False);
            Assert.That(Component(_live).Count, Is.EqualTo(999));
        }

        [Test]
        public void UnboundComponentReplacementInvalidatesCachedStateWithoutAStoreWriteCallback()
        {
            var state = CreateState();
            ReadHead(state);
            _live.ClearRuntimeContext();
            try
            {
                _live.AddOrReplaceById(_typeId, Value(999));

                Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
                Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                Assert.That(stale, Is.Null);
                Assert.That(Component(_live).Count, Is.EqualTo(999));
            }
            finally
            {
                _live.LinkRuntimeContext(_store, _world);
            }
        }

        [Test]
        public void ScopedRegistryInitializationAndRestorationEachInvalidateTheValidationCertificate()
        {
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;

            using (RuntimeComponentTypeRegistry.InitializeScoped(CreateManifest()))
            {
                Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.GreaterThan(registryVersion));
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.EqualTo(scans + 1));
                scans = state.ValidationScanCount;
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
                registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;
            }

            Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.GreaterThan(registryVersion));
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans + 1));
            scans = state.ValidationScanCount;
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DirectComponentOrObjectBindingRefreshCannotReuseAnEarlierSuccessfulCertificate(bool objectBinding)
        {
            var state = CreateState(objectBinding);
            ReadHead(state);
            var scans = state.ValidationScanCount;
            if (objectBinding)
                state.ObjectBindingAt(0).RefreshLive(null, 0);
            else
            {
                var binding = state.BindingAt(0);
                binding.RefreshLive(_live, Value(999), binding.Incarnation);
            }

            Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(stale, Is.Null);
            Assert.That(state.ValidationScanCount, Is.GreaterThan(scans));
            Assert.That(Component(_live).Count, Is.EqualTo(10));
        }

        [Test]
        public void SaturatedValidationVersionDisablesCachingAndNeverWrapsToAnEarlierCertificate()
        {
            var before = new RuntimeTemporalValidationVersion(ulong.MaxValue - 1);
            var saturated = before.Advance();
            var repeated = saturated.Advance().Advance();

            Assert.That(before.CanCache, Is.True);
            Assert.That(before.Value, Is.EqualTo(ulong.MaxValue - 1));
            Assert.That(saturated.Value, Is.EqualTo(ulong.MaxValue));
            Assert.That(saturated.CanCache, Is.False);
            Assert.That(repeated.Value, Is.EqualTo(ulong.MaxValue));
            Assert.That(repeated.CanCache, Is.False);
            Assert.That(default(RuntimeTemporalValidationVersion).Advance().Value, Is.EqualTo(1));
        }

        [Test]
        public void AtomicValidationVersionCountsConcurrentAdvancesAndCrossesSignedBoundaryWithoutWrapping()
        {
            const int WORKERS = 8;
            const int ADVANCES_PER_WORKER = 4096;
            long version = 0;
            Parallel.For(0, WORKERS, _ =>
            {
                for (var i = 0; i < ADVANCES_PER_WORKER; i++)
                {
                    RuntimeTemporalValidationVersion.Advance(ref version);
                }
            });

            Assert.That(RuntimeTemporalValidationVersion.Read(ref version), Is.EqualTo((ulong)(WORKERS * ADVANCES_PER_WORKER)));
            version = long.MaxValue - 1;
            RuntimeTemporalValidationVersion.Advance(ref version);
            Assert.That(RuntimeTemporalValidationVersion.Read(ref version), Is.EqualTo((ulong)long.MaxValue));
            RuntimeTemporalValidationVersion.Advance(ref version);
            Assert.That(version, Is.EqualTo(long.MinValue));
            Assert.That(RuntimeTemporalValidationVersion.Read(ref version), Is.EqualTo(1UL << 63));
            RuntimeTemporalValidationVersion.Advance(ref version);
            Assert.That(RuntimeTemporalValidationVersion.Read(ref version), Is.EqualTo((1UL << 63) + 1));

            version = -2;
            RuntimeTemporalValidationVersion.Advance(ref version);
            RuntimeTemporalValidationVersion.Advance(ref version);
            RuntimeTemporalValidationVersion.Advance(ref version);
            Assert.That(version, Is.EqualTo(-1));
            Assert.That(RuntimeTemporalValidationVersion.Read(ref version), Is.EqualTo(ulong.MaxValue));
            Assert.That(new RuntimeTemporalValidationVersion(RuntimeTemporalValidationVersion.Read(ref version)).CanCache, Is.False);
        }

        [Test]
        public void ConcurrentUnboundDeserializeCallbacksInvalidateSelectedValidationOnceWithoutMutatingLiveState()
        {
            const int CALLBACKS = 256;
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var version = GameRuntimeObject.TemporalMembershipVersion;
            var independent = new GameRuntimeObject[CALLBACKS];
            for (var i = 0; i < independent.Length; i++)
            {
                independent[i] = new GameRuntimeObject();
            }

            // Each worker owns its object. Only the derived global certificate is shared with the live owner.
            Parallel.For(0, independent.Length, i => ((ISerializationCallbackReceiver)independent[i]).OnAfterDeserialize());

            Assert.That(GameRuntimeObject.TemporalMembershipVersion, Is.GreaterThanOrEqualTo(version + CALLBACKS));
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans + 1));
            scans = state.ValidationScanCount;
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
            Assert.That(Component(_live).Count, Is.EqualTo(10));
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            for (var i = 0; i < independent.Length; i++)
            {
                Assert.That(independent[i].Components, Is.Empty);
            }
        }

        private RuntimeTemporalState CreateState(bool bindObject = false)
        {
            _live = CreateObject(10);
            _live.AddOrReplaceById(_ordinaryType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(70) });
            _store.FlushToQuiescence();
            _budget = new RuntimeTemporalHistoryBudget(1_000_000, 32);
            _history = Own(new RuntimeTemporalHistory(_registry, _budget, 4, 4, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC))));
            Success(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, _live.InstanceId, out _component));
            if (bindObject)
                Success(_history.TryBindLifecycle(_store, _live.InstanceId, new RuntimeTemporalStructureOwnerProbe(), out _));
            Success(_history.CaptureCompleted(7, out var capture));
            Success(_history.TryCreateState(capture, out var state));
            return Own(state);
        }

        private GameRuntimeObject CreateObject(int count)
        {
            var value = _store.Create();
            value.AddOrReplaceById(_typeId, Value(count));
            _store.FlushToQuiescence();
            return value;
        }

        private void Seed(RuntimeTemporalState state)
        {
            Success(state.BeginConfirmed(default, 8, new[] { new RuntimeTemporalStoreRevision(_store, 10) }, out var workspace));
            Own(workspace);
            Success(workspace.Set(_component, Value(100)));
            Success(workspace.CommitConfirmed(out _));
        }

        private void ReadHead(RuntimeTemporalState state)
        {
            Success(state.TryReadHead(state.Head, out var lease));
            using (lease)
            {
                Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
            }
        }

        private Manifest CreateManifest() => new() { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(checked((int)_typeId), typeof(RuntimeSnapshotFixture_GRC)), RuntimeComponentTypeRegistry.CreateEntry(checked((int)_ordinaryType), typeof(RuntimeSnapshotReadonlyFixture_GRC)) }, ReservedIds = new List<int>() };

        private T Own<T>(T value) where T : IDisposable
        {
            _owned.Add(value);
            return value;
        }

        private static RuntimeSnapshotFixture_GRC Component(GameRuntimeObject value) => (RuntimeSnapshotFixture_GRC)value.GetById(typeof(RuntimeSnapshotFixture_GRC).GetId());
        private static RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { 5, 7 }, Indices = new[] { 11, 13 }, Nested = new RuntimeSnapshotNestedValue { Value = 19, Entries = new List<int> { 17 } } };
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}
