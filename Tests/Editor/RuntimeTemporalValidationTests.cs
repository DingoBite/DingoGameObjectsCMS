using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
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
        private RuntimeStore Store => _store ??= SessionScope.Session.Stores.GetOrAddRuntimeStore("temporal-validation");
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalComponentHandle _component;
        private GameRuntimeObject _live;
        private RuntimeSessionTestScope _session;
        private RuntimeSessionTestScope SessionScope => _session ??= new RuntimeSessionTestScope(
            label: nameof(RuntimeTemporalValidationTests), preserveInstalledRuntimeTypes: true);
        private GameObject _coroutineParent;
        private uint _typeId;
        private uint _ordinaryType;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            _typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _ordinaryType = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(CreateManifest());
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTemporalValidationTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            CloseSession();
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
                var revision = Store.StoreRevision;
                var publish = Store.DirtyPublishVersion;
                var version = Store.TemporalOwnership.ValidationVersion;
                Component(_live).Count = 777;
                Store.SetDirty(_live.InstanceId, _typeId);

                Assert.That(Store.TemporalOwnership.ValidationVersion, Is.GreaterThan(version));
                Assert.That(Store.StoreRevision, Is.EqualTo(revision));
                Assert.That(Store.DirtyPublishVersion, Is.EqualTo(publish));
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
                var foreignHistory = Own(new RuntimeTemporalHistory(_registry, foreignBudget, 2, 2, new RuntimeTemporalStoreSelection(Store, typeof(RuntimeSnapshotFixture_GRC))));
                Success(foreignHistory.TryEnrol<RuntimeSnapshotFixture_GRC>(Store, foreignObject.InstanceId, out _));
            }
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var revision = Store.StoreRevision;
            var publish = Store.DirtyPublishVersion;

            if (otherOwner)
            {
                Component(foreignObject).Count = 888;
                Store.SetDirty(foreignObject.InstanceId, _typeId);
            }
            else
            {
                var ordinary = (RuntimeSnapshotReadonlyFixture_GRC)_live.GetById(_ordinaryType);
                ordinary.Value = new RuntimeSnapshotReadonlyValue(888);
                Store.SetDirty(_live.InstanceId, _ordinaryType);
            }
            ReadHead(state);
            var afterIndependentWrite = state.ValidationScanCount;
            ReadHead(state);

            Assert.That(afterIndependentWrite, Is.InRange(scans, scans + 1));
            Assert.That(state.ValidationScanCount, Is.EqualTo(afterIndependentWrite));
            Assert.That(Store.StoreRevision, Is.EqualTo(revision));
            Assert.That(Store.DirtyPublishVersion, Is.EqualTo(publish));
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

            using (Store.BeginStructuralMutation())
            {
                Assert.That(Store.IsStructuralMutationInProgress, Is.True);
                Assert.That(Store.TemporalOwnership.CanCacheValidation, Is.False);
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.GreaterThan(scans));
                scans = state.ValidationScanCount;
                ReadHead(state);
                Assert.That(state.ValidationScanCount, Is.GreaterThan(scans));
                _live.AddOrReplaceById(_typeId, Value(999));

                Assert.That(Store.IsStructuralMutationInProgress, Is.True);
                Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                Assert.That(stale, Is.Null);
            }

            Assert.That(Store.IsStructuralMutationInProgress, Is.False);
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
                ReadHead(state);
                var scans = state.ValidationScanCount;
                _live.AddOrReplaceById(_typeId, Value(999));

                Assert.That(Store.TakeRO(_live.InstanceId), Is.SameAs(_live));
                Assert.That(state.TryReadHead(state.Head, out var stale), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                Assert.That(stale, Is.Null);
                Assert.That(state.ValidationScanCount, Is.EqualTo(scans + 1));
                Assert.That(Component(_live).Count, Is.EqualTo(999));
            }
            finally
            {
                _live.LinkRuntimeContext(Store, Store.World);
            }
        }

        [Test]
        public void ScopedRegistryInitializationAndRestorationEachInvalidateTheValidationCertificate()
        {
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var oldHead = state.Head;
            var oldStoreId = Store.Id;
            var registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;
            Assert.Throws<InvalidOperationException>(() => RuntimeComponentTypeRegistry.InitializeScoped(CreateManifest()));
            Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.EqualTo(registryVersion));
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));

            CloseSession();
            using (RuntimeComponentTypeRegistry.InitializeScoped(CreateManifest()))
            {
                Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.GreaterThan(registryVersion));
                Assert.That(state.TryReadHead(oldHead, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
                registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;
            }

            Assert.That(RuntimeComponentTypeRegistry.InitializationVersion, Is.GreaterThan(registryVersion));
            var nextState = CreateState();
            Assert.That(Store.Id, Is.EqualTo(oldStoreId));
            Assert.That(state.TryReadHead(oldHead, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            ReadHead(nextState);
            scans = nextState.ValidationScanCount;
            ReadHead(nextState);
            Assert.That(nextState.ValidationScanCount, Is.EqualTo(scans));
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
            var owned = new GameRuntimeObject[CALLBACKS];
            var independent = new GameRuntimeObject[CALLBACKS];
            for (var i = 0; i < CALLBACKS; i++)
            {
                owned[i] = Store.Create();
                independent[i] = new GameRuntimeObject();
            }
            var state = CreateState();
            ReadHead(state);
            var scans = state.ValidationScanCount;
            var version = Store.TemporalOwnership.ValidationVersion;

            Parallel.For(0, independent.Length, i => ((ISerializationCallbackReceiver)independent[i]).OnAfterDeserialize());
            ReadHead(state);
            Assert.That(Store.TemporalOwnership.ValidationVersion, Is.EqualTo(version));
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));

            Parallel.For(0, owned.Length, i => ((ISerializationCallbackReceiver)owned[i]).OnAfterDeserialize());

            Assert.That(Store.TemporalOwnership.ValidationVersion, Is.EqualTo(version + CALLBACKS));
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans + 1));
            scans = state.ValidationScanCount;
            ReadHead(state);
            Assert.That(state.ValidationScanCount, Is.EqualTo(scans));
            Assert.That(Component(_live).Count, Is.EqualTo(10));
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            for (var i = 0; i < CALLBACKS; i++)
            {
                Assert.That(owned[i].Components, Is.Empty);
                Assert.That(independent[i].Components, Is.Empty);
            }
        }

        [Test]
        public void LinkedMembershipDeserializationRevalidatesOnlyItsOwnSession()
        {
            var first = SessionScope.Session;
            var second = SessionScope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative, "temporal-membership-second");
            var firstStore = first.Stores.GetOrAddRuntimeStore("temporal-membership");
            var secondStore = second.Stores.GetOrAddRuntimeStore("temporal-membership");
            var firstObject = firstStore.Create();
            var secondObject = secondStore.Create();
            secondObject.AddOrReplaceById(_typeId, Value(10));
            secondStore.FlushToQuiescence();
            using var history = new RuntimeTemporalHistory(_registry, new RuntimeTemporalHistoryBudget(1_000_000, 32), 4, 4, new RuntimeTemporalStoreSelection(secondStore, typeof(RuntimeSnapshotFixture_GRC)));
            Success(history.TryEnrol<RuntimeSnapshotFixture_GRC>(secondStore, secondObject.InstanceId, out _component));
            Success(history.CaptureCompleted(7, out var capture));
            Success(history.TryCreateState(capture, out var state));
            using (state)
            {
                ReadHead(state);
                var secondScans = state.ValidationScanCount;
                var firstVersion = firstStore.TemporalOwnership.ValidationVersion;
                var secondVersion = secondStore.TemporalOwnership.ValidationVersion;

                ((ISerializationCallbackReceiver)firstObject).OnAfterDeserialize();
                ReadHead(state);

                Assert.That(firstStore.TemporalOwnership.ValidationVersion, Is.EqualTo(firstVersion + 1));
                Assert.That(secondStore.TemporalOwnership.ValidationVersion, Is.EqualTo(secondVersion));
                Assert.That(state.ValidationScanCount, Is.EqualTo(secondScans));

                ((ISerializationCallbackReceiver)secondObject).OnAfterDeserialize();
                ReadHead(state);

                Assert.That(state.ValidationScanCount, Is.EqualTo(secondScans + 1));
            }
        }

        private void CloseSession()
        {
            _session?.Dispose();
            _session = null;
            _store = null;
        }

        private RuntimeTemporalState CreateState(bool bindObject = false)
        {
            _live = CreateObject(10);
            _live.AddOrReplaceById(_ordinaryType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(70) });
            Store.FlushToQuiescence();
            _budget = new RuntimeTemporalHistoryBudget(1_000_000, 32);
            _history = Own(new RuntimeTemporalHistory(_registry, _budget, 4, 4, new RuntimeTemporalStoreSelection(Store, typeof(RuntimeSnapshotFixture_GRC))));
            Success(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(Store, _live.InstanceId, out _component));
            if (bindObject)
                Success(_history.TryBindLifecycle(Store, _live.InstanceId, new RuntimeTemporalStructureOwnerProbe(), out _));
            Success(_history.CaptureCompleted(7, out var capture));
            Success(_history.TryCreateState(capture, out var state));
            return Own(state);
        }

        private GameRuntimeObject CreateObject(int count)
        {
            var value = Store.Create();
            value.AddOrReplaceById(_typeId, Value(count));
            Store.FlushToQuiescence();
            return value;
        }

        private void Seed(RuntimeTemporalState state)
        {
            Success(state.BeginConfirmed(default, 8, new[] { new RuntimeTemporalStoreRevision(Store, 10) }, out var workspace));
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
