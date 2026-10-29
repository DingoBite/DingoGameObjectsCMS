using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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
    public class RuntimeTemporalHistoryTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generatedFixture = new();
        private readonly List<RuntimeTemporalHistory> _histories = new();
        private readonly List<RuntimeTemporalReadLease> _leases = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeStore _firstStore;
        private RuntimeStore _secondStore;
        private World _world;
        private GameObject _ownedCoroutineParent;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return _generatedFixture.CompileGeneratedCodecs();
            _registry = _generatedFixture.GetGeneratedRegistry();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeTemporalHistoryTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeTemporalHistoryTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _firstStore = RuntimeStores.GetOrAddRuntimeStore("temporal-first");
            _secondStore = RuntimeStores.GetOrAddRuntimeStore("temporal-second");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var lease in _leases)
            {
                lease.Dispose();
            }
            _leases.Clear();
            foreach (var history in _histories)
            {
                history.Dispose();
            }
            _histories.Clear();
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_ownedCoroutineParent != null)
                Object.DestroyImmediate(_ownedCoroutineParent);
            _ownedCoroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generatedFixture.ReleaseCompilerFiles();

        [TestCase(0, 8)]
        [TestCase(-1, 8)]
        [TestCase(2, 0)]
        [TestCase(2, -1)]
        public void InvalidCapacityOrBindingLimitCannotReserveOwnerBudget(int capacity, int maxBindings)
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeTemporalHistory(_registry, budget, capacity, maxBindings, Select(_firstStore)));
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void ExplicitEnrolmentCapturesSelectedComponentsAcrossDomainStoresOnly()
        {
            var first = CreateObject(_firstStore, 11);
            var second = CreateObject(_secondStore, 23);
            var unselected = CreateObject(_firstStore, 37);
            var history = CreateHistory();
            var firstHandle = Enrol(history, _firstStore, first);
            var secondHandle = Enrol(history, _secondStore, second);
            var capture = Capture(history, 100);
            var lease = Read(history, capture);

            Assert.That(lease.ComponentCount, Is.EqualTo(2));
            Assert.That(lease.StoreCount, Is.EqualTo(2));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(firstHandle).Count, Is.EqualTo(11));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(secondHandle).Count, Is.EqualTo(23));
            var handles = Enumerable.Range(0, lease.ComponentCount).Select(lease.TakeComponent).ToArray();
            Assert.That(handles, Is.EquivalentTo(new[] { firstHandle, secondHandle }));
            Assert.That(handles.Any(value => value.ObjectId == unselected.InstanceId && value.StoreId.Equals(_firstStore.Id)), Is.False);
            Assert.That(firstHandle.ComponentTypeId, Is.EqualTo(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId));
            Assert.That(firstHandle.StoreGeneration, Is.EqualTo(_firstStore.StoreGeneration));
            Assert.That(firstHandle.Epoch, Is.EqualTo(_firstStore.Epoch));
        }

        [Test]
        public void CaptureMetadataFreezesEachStoresRevisionAndDirtyPublishVersion()
        {
            var first = CreateObject(_firstStore, 41);
            var second = CreateObject(_secondStore, 43);
            var history = CreateHistory();
            Enrol(history, _firstStore, first);
            Enrol(history, _secondStore, second);
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var lease = Read(history, Capture(history, 10));
            _firstStore.SetDirty(first.InstanceId, _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId);
            _firstStore.FlushToQuiescence();

            for (var index = 0; index < lease.StoreCount; index++)
            {
                var metadata = lease.TakeStore(index);
                var isFirst = metadata.StoreId.Equals(_firstStore.Id);
                var store = isFirst ? _firstStore : _secondStore;
                Assert.That(metadata.Realm, Is.EqualTo(store.Realm));
                Assert.That(metadata.Epoch, Is.EqualTo(store.Epoch));
                Assert.That(metadata.StoreGeneration, Is.EqualTo(store.StoreGeneration));
                Assert.That(metadata.StoreRevision, Is.EqualTo(isFirst ? firstRevision : secondRevision));
                Assert.That(metadata.DirtyPublishVersion, Is.EqualTo(isFirst ? firstPublish : secondPublish));
            }
        }

        [Test]
        public void RepeatedEarlierAndNoOpBoundariesRemainDistinctWithoutStoreMutation()
        {
            var runtimeObject = CreateObject(_firstStore, 47);
            var history = CreateHistory(capacity: 4);
            var component = Enrol(history, _firstStore, runtimeObject);
            var revision = _firstStore.StoreRevision;
            var publish = _firstStore.DirtyPublishVersion;
            var first = Capture(history, 10);
            var repeated = Capture(history, 10);
            var earlier = Capture(history, 9);
            var next = Capture(history, 11);

            Assert.That(first.Boundary, Is.EqualTo(10));
            Assert.That(repeated.Boundary, Is.EqualTo(10));
            Assert.That(earlier.Boundary, Is.EqualTo(9));
            Assert.That(first, Is.Not.EqualTo(repeated));
            Assert.That(repeated.CaptureId, Is.GreaterThan(first.CaptureId));
            Assert.That(next.CaptureId, Is.GreaterThan(earlier.CaptureId));
            foreach (var capture in new[] { first, repeated, earlier, next })
            {
                Assert.That(Read(history, capture).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(47));
            }
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(revision));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(publish));
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
        }

        [Test]
        public void HistoricalCopiesDoNotAliasLiveCollectionsOrEachOther()
        {
            var runtimeObject = CreateObject(_firstStore, 53);
            var live = Component(runtimeObject);
            var history = CreateHistory();
            var component = Enrol(history, _firstStore, runtimeObject);
            var lease = Read(history, Capture(history, 1));
            live.Numbers[0] = -1;
            live.Indices[0] = -2;
            live.Nested.Entries[0] = -3;
            live.Patch.Components[0].Payload[0] = 199;
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);
            var first = lease.Copy<RuntimeSnapshotFixture_GRC>(component);
            first.Numbers[0] = -11;
            first.Indices[0] = -12;
            first.Nested.Entries[0] = -13;
            first.Patch.Components[0].Payload[0] = 197;
            var second = (RuntimeSnapshotFixture_GRC)lease.CopyComponent(0);

            Assert.That(second.Numbers, Is.EqualTo(new[] { 5, 7 }));
            Assert.That(second.Indices, Is.EqualTo(new[] { 11, 13 }));
            Assert.That(second.Nested.Entries, Is.EqualTo(new[] { 17 }));
            Assert.That(second.Patch.Components[0].Payload, Is.EqualTo(new byte[] { 23 }));
            Assert.That(second.RuntimeStamp, Is.Zero);
            Assert.That(second.Callback, Is.Null);
        }

        [Test]
        public void RingWrapRetiresLookupButPinnedLeaseKeepsOriginalValues()
        {
            var runtimeObject = CreateObject(_firstStore, 59);
            var history = CreateHistory(capacity: 2);
            var component = Enrol(history, _firstStore, runtimeObject);
            var first = Capture(history, 1);
            var pinned = Read(history, first);
            Component(runtimeObject).Count = 61;
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);
            var second = Capture(history, 2);
            Component(runtimeObject).Count = 67;
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);
            var third = Capture(history, 3);

            Assert.That(history.Count, Is.EqualTo(2));
            Assert.That(history.TryRead(first, out var unavailable), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(unavailable, Is.Null);
            Assert.That(pinned.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(59));
            Assert.That(Read(history, second).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(61));
            Assert.That(Read(history, third).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(67));
        }

        [Test]
        public void ResetPreservesEnrolmentAndPinsButChangesLookupGeneration()
        {
            var runtimeObject = CreateObject(_firstStore, 71);
            var history = CreateHistory();
            var component = Enrol(history, _firstStore, runtimeObject);
            var oldCapture = Capture(history, 5);
            var oldLease = Read(history, oldCapture);
            var generation = history.HistoryGeneration;
            history.Reset();

            Assert.That(history.Count, Is.Zero);
            Assert.That(history.HistoryGeneration, Is.GreaterThan(generation));
            Assert.That(history.TryRead(oldCapture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(71));
            Component(runtimeObject).Count = 73;
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);
            var replacement = Capture(history, 5);
            Assert.That(replacement, Is.Not.EqualTo(oldCapture));
            Assert.That(replacement.CaptureId, Is.GreaterThan(oldCapture.CaptureId));
            Assert.That(Read(history, replacement).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(73));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(71));
        }

        [Test]
        public void DisposeOwnerRetainsIssuedLeaseUntilLastRelease()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var runtimeObject = CreateObject(_firstStore, 79);
            var history = CreateHistory(budget: budget);
            var component = Enrol(history, _firstStore, runtimeObject);
            var capture = Capture(history, 1);
            var first = Read(history, capture);
            var second = Read(history, capture);
            history.Dispose();

            Assert.That(history.State, Is.EqualTo(RuntimeTemporalHistoryState.Disposed));
            Assert.That(history.TryRead(capture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(history.CaptureCompleted(2, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.Throws<ObjectDisposedException>(() => history.Reset());
            Assert.That(budget.RetainedBytes, Is.GreaterThan(0));
            first.Dispose();
            Assert.That(second.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(79));
            Assert.That(budget.ActiveReadLeases, Is.EqualTo(1));
            second.Dispose();
            history.Dispose();
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void ReleasedLeaseCannotReadMetadataOrValuesAndReleaseIsIdempotent()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var runtimeObject = CreateObject(_firstStore, 83);
            var history = CreateHistory(budget: budget);
            var component = Enrol(history, _firstStore, runtimeObject);
            var lease = Read(history, Capture(history, 1));
            lease.Dispose();
            var bytes = budget.RetainedBytes;
            lease.Dispose();

            Assert.That(lease.IsReleased, Is.True);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.Throws<ObjectDisposedException>(() => lease.Copy<RuntimeSnapshotFixture_GRC>(component));
            Assert.Throws<ObjectDisposedException>(() => lease.CopyComponent(0));
            Assert.Throws<ObjectDisposedException>(() => lease.TakeComponent(0));
            Assert.Throws<ObjectDisposedException>(() => lease.TakeStore(0));
        }

        [Test]
        public void SharedLeaseLimitIncludesDetachedLeasesAndReopensAfterRelease()
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 1);
            var runtimeObject = CreateObject(_firstStore, 89);
            var history = CreateHistory(budget: budget);
            Enrol(history, _firstStore, runtimeObject);
            var oldLease = Read(history, Capture(history, 1));
            history.Reset();
            var capture = Capture(history, 2);
            var otherObject = CreateObject(_secondStore, 91);
            var otherHistory = CreateHistory(budget: budget, selections: new[] { Select(_secondStore) });
            Enrol(otherHistory, _secondStore, otherObject);
            var otherCapture = Capture(otherHistory, 2);
            var bytes = budget.RetainedBytes;

            Assert.That(history.TryRead(capture, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.LeaseLimitExceeded));
            Assert.That(rejected, Is.Null);
            Assert.That(budget.ActiveReadLeases, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(otherHistory.TryRead(otherCapture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.LeaseLimitExceeded));
            oldLease.Dispose();
            Assert.That(Read(history, capture).Capture, Is.EqualTo(capture));
            Assert.That(budget.ActiveReadLeases, Is.EqualTo(1));
        }

        [Test]
        public void DuplicateEnrolmentReturnsExistingHandleAndSelectionLimitsAreExplicit()
        {
            var first = CreateObject(_firstStore, 97);
            var second = CreateObject(_firstStore, 101);
            var history = CreateHistory(maxBindings: 1);
            var component = Enrol(history, _firstStore, first);

            Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, first.InstanceId, out var duplicate), Is.EqualTo(RuntimeTemporalHistoryResult.AlreadyEnrolled));
            Assert.That(duplicate, Is.EqualTo(component));
            Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, second.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BindingLimitExceeded));
            Assert.That(history.TryEnrol<RuntimeSnapshotReadonlyFixture_GRC>(_firstStore, first.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.ComponentNotSelected));
        }

        [Test]
        public void WriterClaimsArePerObjectAndReleasedOnlyByTheirExactOwner()
        {
            var first = CreateObject(_firstStore, 103);
            var second = CreateObject(_firstStore, 107);
            var oldOwner = CreateHistory();
            var contender = CreateHistory();
            var oldHandle = Enrol(oldOwner, _firstStore, first);
            Assert.That(contender.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, first.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.WriterConflict));
            Enrol(contender, _firstStore, second);
            oldOwner.Dispose();
            var replacement = Enrol(contender, _firstStore, first);

            Assert.That(replacement, Is.Not.EqualTo(oldHandle));
            Assert.That(oldOwner.Unenrol(oldHandle), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(contender.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, first.InstanceId, out var current), Is.EqualTo(RuntimeTemporalHistoryResult.AlreadyEnrolled));
            Assert.That(current, Is.EqualTo(replacement));
            Assert.That(Capture(contender, 1).Boundary, Is.EqualTo(1));
        }

        [Test]
        public void UnenrolAndReenrolDoNotInvalidateHistoricalComponentIdentity()
        {
            var runtimeObject = CreateObject(_firstStore, 109);
            var history = CreateHistory();
            var oldComponent = Enrol(history, _firstStore, runtimeObject);
            var oldLease = Read(history, Capture(history, 1));
            Assert.That(history.Unenrol(oldComponent), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            var replacement = Enrol(history, _firstStore, runtimeObject);

            Assert.That(replacement.EnrolmentId, Is.GreaterThan(oldComponent.EnrolmentId));
            Assert.That(history.Unenrol(oldComponent), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(oldComponent).Count, Is.EqualTo(109));
            Assert.Throws<KeyNotFoundException>(() => oldLease.Copy<RuntimeSnapshotFixture_GRC>(replacement));
            Assert.Throws<InvalidOperationException>(() => oldLease.Copy<GameRuntimeComponent>(oldComponent));
            var nextLease = Read(history, Capture(history, 2));
            Assert.That(nextLease.TakeComponent(0), Is.EqualTo(replacement));
        }

        [Test]
        public void ReplacingEnrolledComponentRequiresExplicitReenrolment()
        {
            var runtimeObject = CreateObject(_firstStore, 113);
            var history = CreateHistory();
            var oldComponent = Enrol(history, _firstStore, runtimeObject);
            var capture = Capture(history, 1);
            var oldLease = Read(history, capture);
            runtimeObject.AddOrReplaceById(oldComponent.ComponentTypeId, CreateValue(127));
            var count = history.Count;

            Assert.That(history.CaptureCompleted(2, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(history.Count, Is.EqualTo(count));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(oldComponent).Count, Is.EqualTo(113));
            Assert.That(history.Unenrol(oldComponent), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            var replacement = Enrol(history, _firstStore, runtimeObject);
            Assert.That(Read(history, Capture(history, 2)).Copy<RuntimeSnapshotFixture_GRC>(replacement).Count, Is.EqualTo(127));
        }

        [Test]
        public void RemovingSelectedStoreRetiresWholeHistoryButDoesNotInvalidateOldLease()
        {
            var first = CreateObject(_firstStore, 131);
            var second = CreateObject(_secondStore, 137);
            var history = CreateHistory();
            var component = Enrol(history, _firstStore, first);
            Enrol(history, _secondStore, second);
            var capture = Capture(history, 1);
            var lease = Read(history, capture);
            RuntimeStores.RemoveRuntimeStore(_secondStore.Id, _secondStore.Realm);

            Assert.That(history.State, Is.EqualTo(RuntimeTemporalHistoryState.Retired));
            Assert.That(history.CaptureCompleted(2, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, first.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(history.TryRead(capture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(131));
            Assert.Throws<ObjectDisposedException>(() => history.Reset());
            var replacementOwner = CreateHistory(selections: new[] { Select(_firstStore) });
            Assert.That(replacementOwner.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, first.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [Test]
        public void CaptureHandlesFromDifferentOwnersCannotAliasAtSameNumericBoundary()
        {
            var first = CreateObject(_firstStore, 139);
            var second = CreateObject(_secondStore, 149);
            var firstHistory = CreateHistory(selections: new[] { Select(_firstStore) });
            var secondHistory = CreateHistory(selections: new[] { Select(_secondStore) });
            Enrol(firstHistory, _firstStore, first);
            Enrol(secondHistory, _secondStore, second);
            var firstCapture = Capture(firstHistory, 5);
            var secondCapture = Capture(secondHistory, 5);

            Assert.That(firstCapture.CaptureId, Is.EqualTo(secondCapture.CaptureId));
            Assert.That(firstCapture, Is.Not.EqualTo(secondCapture));
            Assert.That(firstHistory.TryRead(secondCapture, out var foreign), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(foreign, Is.Null);
            Assert.That(firstHistory.TryRead(default, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
        }

        [Test]
        public void ReAdoptingSameStoreInstanceCannotReviveOldHistoryOrReleaseNewClaims()
        {
            var runtimeObject = CreateObject(_firstStore, 150);
            var oldHistory = CreateHistory(selections: new[] { Select(_firstStore) });
            var oldComponent = Enrol(oldHistory, _firstStore, runtimeObject);
            var oldCapture = Capture(oldHistory, 1);
            var oldLease = Read(oldHistory, oldCapture);
            var replacement = new RuntimeStore(_firstStore.Id, _firstStore.Realm, _world);
            RuntimeStores.SetRuntimeStore(replacement);
            RuntimeStores.SetRuntimeStore(_firstStore);
            var currentObject = CreateObject(_firstStore, 152);
            var currentHistory = CreateHistory(selections: new[] { Select(_firstStore) });
            var currentComponent = Enrol(currentHistory, _firstStore, currentObject);

            Assert.That(RuntimeStores.GetRuntimeStore(_firstStore.Id, _firstStore.Realm), Is.SameAs(_firstStore));
            Assert.That(_firstStore.Retired, Is.False);
            Assert.That(oldHistory.State, Is.EqualTo(RuntimeTemporalHistoryState.Retired));
            Assert.That(currentComponent.StoreGeneration, Is.GreaterThan(oldComponent.StoreGeneration));
            Assert.That(currentComponent.Epoch, Is.GreaterThan(oldComponent.Epoch));
            Assert.That(oldHistory.TryRead(oldCapture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(oldHistory.Unenrol(oldComponent), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            oldHistory.Dispose();
            Assert.That(currentHistory.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, currentObject.InstanceId, out var retained), Is.EqualTo(RuntimeTemporalHistoryResult.AlreadyEnrolled));
            Assert.That(retained, Is.EqualTo(currentComponent));
            Assert.That(Read(currentHistory, Capture(currentHistory, 1)).Copy<RuntimeSnapshotFixture_GRC>(currentComponent).Count, Is.EqualTo(152));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(oldComponent).Count, Is.EqualTo(150));
        }

        [Test]
        public void OversizedSourceIsRejectedBeforeCloneWithoutReplacingPreviousBoundary()
        {
            var runtimeObject = CreateObject(_firstStore, 150);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, runtimeObject);
            var previous = Capture(history, 1);
            var retainedBytes = budget.RetainedBytes;
            codec.CloneCalls = 0;
            Component(runtimeObject).Indices = new int[300_000];
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);

            Assert.That(history.CaptureCompleted(2, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(codec.CloneCalls, Is.Zero);
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(retainedBytes));
            Assert.That(Read(history, previous).Copy<RuntimeSnapshotFixture_GRC>(component).Indices, Is.EqualTo(new[] { 11, 13 }));
            Component(runtimeObject).Indices = new[] { 11, 13 };
            _firstStore.SetDirty(runtimeObject.InstanceId, component.ComponentTypeId);
            Assert.That(Capture(history, 2).CaptureId, Is.EqualTo(previous.CaptureId + 1));
        }

        [Test]
        public void FailedSecondClonePreservesPreviousRingBudgetAndNextCaptureIdentity()
        {
            var first = CreateObject(_firstStore, 151);
            var second = CreateObject(_secondStore, 157);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, first);
            Enrol(history, _secondStore, second);
            var oldCapture = Capture(history, 1);
            var bytes = budget.RetainedBytes;
            codec.CloneCalls = 0;
            codec.FailClone = 2;

            Assert.Throws<InvalidOperationException>(() => history.CaptureCompleted(2, out _));
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(bytes));
            codec.FailClone = 0;
            Assert.That(Read(history, oldCapture).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(151));
            var next = Capture(history, 2);
            Assert.That(next.CaptureId, Is.EqualTo(oldCapture.CaptureId + 1));
        }

        [Test]
        public void NormalizingCloneCanReserveItsLargerOwnedGraphBeforeCommit()
        {
            var runtimeObject = CreateObject(_firstStore, 169);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, runtimeObject);
            var previous = Capture(history, 1);
            var previousBytes = budget.RetainedBytes;
            codec.TransformClone = value => value.Indices = new int[1024];
            var grown = Capture(history, 2);
            codec.TransformClone = null;

            Assert.That(grown.CaptureId, Is.EqualTo(previous.CaptureId + 1));
            Assert.That(budget.RetainedBytes, Is.GreaterThan(previousBytes));
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(Read(history, grown).Copy<RuntimeSnapshotFixture_GRC>(component).Indices.Length, Is.EqualTo(1024));
            Assert.That(Component(runtimeObject).Indices, Is.EqualTo(new[] { 11, 13 }), "Normalization may mutate only the independently owned clone.");
        }

        [Test]
        public void LargerOwnedCloneBudgetFailureKeepsPreviousEntryAndCaptureIdentity()
        {
            var runtimeObject = CreateObject(_firstStore, 171);
            var probeBudget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var probe = CreateHistory(budget: probeBudget, capacity: 1);
            Enrol(probe, _firstStore, runtimeObject);
            var ownerBytes = probeBudget.RetainedBytes;
            Capture(probe, 1);
            var entryBytes = probeBudget.RetainedBytes - ownerBytes;
            probe.Dispose();
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(checked(ownerBytes + 2 * entryBytes), 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, runtimeObject);
            var previous = Capture(history, 1);
            var previousBytes = budget.RetainedBytes;
            codec.CloneCalls = 0;
            codec.TransformClone = value => value.Indices = new int[1024];

            Assert.That(history.CaptureCompleted(2, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            codec.TransformClone = null;
            Assert.That(rejected, Is.EqualTo(default(RuntimeTemporalCaptureHandle)));
            Assert.That(codec.CloneCalls, Is.EqualTo(1), "The source estimate fits; the larger owned value must reach the extra-reservation branch.");
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(previousBytes));
            var oldLease = Read(history, previous);
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(component).Indices, Is.EqualTo(new[] { 11, 13 }));
            oldLease.Dispose();
            Assert.That(Capture(history, 2).CaptureId, Is.EqualTo(previous.CaptureId + 1));
            Assert.That(Component(runtimeObject).Indices, Is.EqualTo(new[] { 11, 13 }));
        }

        [Test]
        public void CodecReentryCannotCaptureChangeEnrolmentOrResetTheOuterBoundary()
        {
            var first = CreateObject(_firstStore, 172);
            var second = CreateObject(_firstStore, 174);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var history = CreateHistory(registry: registry, capacity: 1);
            var component = Enrol(history, _firstStore, first);
            var previous = Capture(history, 1);
            var generation = history.HistoryGeneration;
            codec.CloneCalls = 0;
            var callbacks = 0;
            codec.BeforeClone = () =>
            {
                if (codec.CloneCalls != 1)
                    return;
                callbacks++;
                Assert.That(history.CaptureCompleted(99, out var nested), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(nested, Is.EqualTo(default(RuntimeTemporalCaptureHandle)));
                Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, second.InstanceId, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(rejected, Is.EqualTo(default(RuntimeTemporalComponentHandle)));
                Assert.That(history.Unenrol(component), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.Throws<InvalidOperationException>(() => history.Reset());
                Assert.That(history.Count, Is.EqualTo(1));
                Assert.That(history.HistoryGeneration, Is.EqualTo(generation));
            };
            var next = Capture(history, 2);
            codec.BeforeClone = null;

            Assert.That(callbacks, Is.EqualTo(1));
            Assert.That(next.CaptureId, Is.EqualTo(previous.CaptureId + 1));
            Assert.That(Read(history, next).ComponentCount, Is.EqualTo(1));
            Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, second.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success), "The Busy enrolment must not have been accepted or queued.");
            Assert.That(history.Unenrol(component), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        public void RetirementInsideCodecCallbackRejectsCaptureAndReleasesItsReservation(int stage, bool disposeOwner)
        {
            var first = CreateObject(_firstStore, 173);
            var second = CreateObject(_secondStore, 179);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var ownerBytes = budget.RetainedBytes;
            var component = Enrol(history, _firstStore, first);
            Enrol(history, _secondStore, second);
            var oldCapture = Capture(history, 1);
            var oldLease = Read(history, oldCapture);
            var pinnedBytes = budget.RetainedBytes - ownerBytes;
            codec.CloneCalls = 0;
            codec.EstimateCalls = 0;
            Action retire = () =>
            {
                if (disposeOwner)
                    history.Dispose();
                else
                    RuntimeStores.ResetState();
            };
            codec.BeforeEstimate = () =>
            {
                if (stage == 0 && codec.EstimateCalls == 1 || stage == 2 && codec.EstimateCalls == 3)
                    retire();
            };
            codec.BeforeClone = () =>
            {
                if (stage == 1 && codec.CloneCalls == 1)
                    retire();
            };
            var result = RuntimeTemporalHistoryResult.Success;
            RuntimeTemporalCaptureHandle rejected = default;

            Assert.DoesNotThrow(() => result = history.CaptureCompleted(2, out rejected));
            codec.BeforeEstimate = null;
            codec.BeforeClone = null;
            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(rejected, Is.EqualTo(default(RuntimeTemporalCaptureHandle)));
            Assert.That(history.State, Is.EqualTo(disposeOwner ? RuntimeTemporalHistoryState.Disposed : RuntimeTemporalHistoryState.Retired));
            Assert.That(history.Count, Is.Zero);
            Assert.That(codec.CloneCalls, Is.EqualTo(stage == 0 ? 0 : 1), "The retired capture must stop before invoking the next component codec.");
            Assert.That(budget.RetainedBytes, Is.EqualTo(pinnedBytes));
            Assert.That(budget.ActiveReadLeases, Is.EqualTo(1));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(173));
            Assert.That(history.TryRead(oldCapture, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            oldLease.Dispose();
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void StoreRevisionChangingInsideCloneRejectsMixedBoundaryWithoutEvictingPreviousEntry()
        {
            var first = CreateObject(_firstStore, 181);
            var second = CreateObject(_secondStore, 191);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 8);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, first);
            Enrol(history, _secondStore, second);
            var previous = Capture(history, 1);
            var previousBytes = budget.RetainedBytes;
            var revision = _firstStore.StoreRevision;
            codec.CloneCalls = 0;
            codec.BeforeClone = () =>
            {
                if (codec.CloneCalls != 1)
                    return;
                Component(first).Count = 193;
                _firstStore.SetDirty(first.InstanceId, component.ComponentTypeId);
                _firstStore.FlushToQuiescence();
            };

            Assert.That(history.CaptureCompleted(2, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            codec.BeforeClone = null;
            Assert.That(rejected, Is.EqualTo(default(RuntimeTemporalCaptureHandle)));
            Assert.That(history.State, Is.EqualTo(RuntimeTemporalHistoryState.Active));
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(previousBytes));
            Assert.That(_firstStore.StoreRevision, Is.GreaterThan(revision));
            Assert.That(Read(history, previous).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(181));
            var next = Capture(history, 2);
            Assert.That(next.CaptureId, Is.EqualTo(previous.CaptureId + 1));
            Assert.That(Read(history, next).Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(193));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void SelectedWritesDuringCaptureCallbacksWithoutFlushRejectMixedBoundaryAndPreserveOrdinaryDirty(int callbackStage)
        {
            var first = CreateObject(_firstStore, 181);
            var second = CreateObject(_secondStore, 191);
            var independent = CreateObject(_firstStore, 197);
            var codec = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 16);
            var history = CreateHistory(registry: registry, budget: budget, capacity: 1);
            var firstHandle = Enrol(history, _firstStore, first);
            var secondHandle = Enrol(history, _secondStore, second);
            var lifecycle = new RuntimeTemporalStructureOwnerProbe();
            if (callbackStage == 3)
            {
                Assert.That(history.TryOwnObject(_firstStore, first.InstanceId, lifecycle, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Assert.That(history.TryOwnObject(_secondStore, second.InstanceId, lifecycle, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            }
            var previous = Capture(history, 1);
            var retained = Read(history, previous);
            var previousBytes = budget.RetainedBytes;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            _firstStore.SetDirty(independent.InstanceId, firstHandle.ComponentTypeId);
            var mutated = false;
            Action mutate = () =>
            {
                if (mutated)
                    return;
                mutated = true;
                Assert.That(_firstStore.TryAdmitWrite(first.InstanceId, firstHandle.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
                Assert.That(_secondStore.TryAdmitWrite(second.InstanceId, secondHandle.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
                Component(first).Count = 777;
                _firstStore.SetDirty(first.InstanceId, firstHandle.ComponentTypeId);
                Component(second).Count = 888;
                _secondStore.SetDirty(second.InstanceId, secondHandle.ComponentTypeId);
            };
            codec.EstimateCalls = 0;
            codec.CloneCalls = 0;
            codec.BeforeEstimate = () =>
            {
                if (callbackStage == 0 && codec.EstimateCalls == 2 || callbackStage == 2 && codec.EstimateCalls == 3)
                    mutate();
            };
            codec.BeforeClone = () =>
            {
                if (callbackStage == 1 && codec.CloneCalls == 2)
                    mutate();
            };
            if (callbackStage == 3)
                lifecycle.OnRetain = (_, _) => mutate();
            RuntimeTemporalHistoryResult result;
            RuntimeTemporalCaptureHandle rejected;
            try
            {
                result = history.CaptureCompleted(2, out rejected);
            }
            finally
            {
                codec.BeforeEstimate = null;
                codec.BeforeClone = null;
                lifecycle.OnRetain = null;
            }

            Assert.That(mutated, Is.True);
            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(rejected, Is.EqualTo(default(RuntimeTemporalCaptureHandle)));
            Assert.That(history.Count, Is.EqualTo(1));
            Assert.That(budget.RetainedBytes, Is.EqualTo(previousBytes));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(first.ComponentsChanges.ContainsKey(firstHandle.ComponentTypeId), Is.True);
            Assert.That(second.ComponentsChanges.ContainsKey(secondHandle.ComponentTypeId), Is.True);
            Assert.That(independent.ComponentsChanges.ContainsKey(firstHandle.ComponentTypeId), Is.True);
            Assert.That(retained.Copy<RuntimeSnapshotFixture_GRC>(firstHandle).Count, Is.EqualTo(181));
            Assert.That(retained.Copy<RuntimeSnapshotFixture_GRC>(secondHandle).Count, Is.EqualTo(191));
            Assert.That(lifecycle.ActiveLeases, Is.EqualTo(callbackStage == 3 ? 2 : 0));
            var next = Capture(history, 2);
            Assert.That(next.CaptureId, Is.EqualTo(previous.CaptureId + 1));
            Assert.That(history.TryRead(next, out var nextRead), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            using (nextRead)
            {
                Assert.That(nextRead.Copy<RuntimeSnapshotFixture_GRC>(firstHandle).Count, Is.EqualTo(777));
                Assert.That(nextRead.Copy<RuntimeSnapshotFixture_GRC>(secondHandle).Count, Is.EqualTo(888));
            }
            history.Dispose();
            retained.Dispose();
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(lifecycle.ActiveLeases, Is.Zero);
        }

        [Test]
        public void PinnedBudgetPressureRejectsWithoutEvictingLatestAndRecoversAfterRelease()
        {
            var runtimeObject = CreateObject(_firstStore, 163);
            var probeBudget = new RuntimeTemporalHistoryBudget(1_000_000, 128);
            var probe = CreateHistory(budget: probeBudget, capacity: 1);
            Enrol(probe, _firstStore, runtimeObject);
            var ownerBytes = probeBudget.RetainedBytes;
            var probeCapture = Capture(probe, 1);
            var entryBytes = probeBudget.RetainedBytes - ownerBytes;
            var beforeLease = probeBudget.RetainedBytes;
            var probeLease = Read(probe, probeCapture);
            var leaseBytes = probeBudget.RetainedBytes - beforeLease;
            probeLease.Dispose();
            probe.Dispose();
            var budget = new RuntimeTemporalHistoryBudget(checked(ownerBytes + 3 * (entryBytes + leaseBytes) + entryBytes - 1), 128);
            var history = CreateHistory(budget: budget, capacity: 1);
            var component = Enrol(history, _firstStore, runtimeObject);
            var held = new List<RuntimeTemporalReadLease>();
            RuntimeTemporalCaptureHandle latest = default;
            var rejected = false;
            for (ulong boundary = 1; boundary <= 4; boundary++)
            {
                var previousBytes = budget.RetainedBytes;
                var previousCount = history.Count;
                var result = history.CaptureCompleted(boundary, out var capture);
                if (result == RuntimeTemporalHistoryResult.BudgetExceeded)
                {
                    rejected = true;
                    Assert.That(history.Count, Is.EqualTo(previousCount));
                    Assert.That(budget.RetainedBytes, Is.EqualTo(previousBytes));
                    break;
                }
                Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                latest = capture;
                held.Add(Read(history, capture));
            }
            Assert.That(rejected, Is.True, "Detached pinned entries must remain charged to the finite shared budget.");
            Assert.That(held.Count, Is.GreaterThan(1));
            foreach (var lease in held)
            {
                Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(component).Count, Is.EqualTo(163));
                lease.Dispose();
            }
            var recovered = Capture(history, 100);
            Assert.That(recovered.CaptureId, Is.EqualTo(latest.CaptureId + 1));
        }

        [Test]
        public void CaptureReadResetAndDisposeNeverDirtyLiveStoreOrPublishCallbacks()
        {
            var runtimeObject = CreateObject(_firstStore, 167);
            var history = CreateHistory();
            var component = Enrol(history, _firstStore, runtimeObject);
            var revision = _firstStore.StoreRevision;
            var publish = _firstStore.DirtyPublishVersion;
            var entityRevision = runtimeObject.EntityFactoryMutationRevision;
            var lifecycle = Component(runtimeObject).LifecycleCalls;
            var callbacks = 0;
            _firstStore.ComponentChanges += _ => callbacks++;
            _firstStore.CommittedBatch += _ => callbacks++;
            _firstStore.DirtyPublishCompleted += _ => callbacks++;
            var lease = Read(history, Capture(history, 1));
            lease.Copy<RuntimeSnapshotFixture_GRC>(component);
            history.Reset();
            history.Dispose();
            lease.Dispose();

            Assert.That(_firstStore.StoreRevision, Is.EqualTo(revision));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(publish));
            Assert.That(runtimeObject.EntityFactoryMutationRevision, Is.EqualTo(entityRevision));
            Assert.That(Component(runtimeObject).LifecycleCalls, Is.EqualTo(lifecycle));
            Assert.That(runtimeObject.ComponentsChanges, Is.Empty);
            Assert.That(runtimeObject.StructureChanges, Is.Empty);
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
            Assert.That(callbacks, Is.Zero);
        }

        private RuntimeTemporalHistory CreateHistory(RuntimeTemporalHistoryBudget budget = null, int capacity = 3, int maxBindings = 8, RuntimePatchCodecRegistry registry = null, RuntimeTemporalStoreSelection[] selections = null)
        {
            var history = new RuntimeTemporalHistory(registry ?? _registry, budget ?? new RuntimeTemporalHistoryBudget(1_000_000, 32), capacity, maxBindings, selections ?? new[] { Select(_firstStore), Select(_secondStore) });
            _histories.Add(history);
            return history;
        }

        private RuntimeTemporalStoreSelection Select(RuntimeStore store) => new(store, typeof(RuntimeSnapshotFixture_GRC));

        private GameRuntimeObject CreateObject(RuntimeStore store, int count)
        {
            var runtimeObject = store.Create();
            var componentType = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            runtimeObject.AddOrReplaceById(componentType, CreateValue(count));
            store.SetDirty(runtimeObject.InstanceId, componentType);
            store.FlushToQuiescence();
            return runtimeObject;
        }

        private static RuntimeSnapshotFixture_GRC Component(GameRuntimeObject runtimeObject) => runtimeObject.Components.OfType<RuntimeSnapshotFixture_GRC>().Single();

        private RuntimeTemporalComponentHandle Enrol(RuntimeTemporalHistory history, RuntimeStore store, GameRuntimeObject runtimeObject)
        {
            Assert.That(history.TryEnrol<RuntimeSnapshotFixture_GRC>(store, runtimeObject.InstanceId, out var handle), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            return handle;
        }

        private RuntimeTemporalCaptureHandle Capture(RuntimeTemporalHistory history, ulong boundary)
        {
            Assert.That(history.CaptureCompleted(boundary, out var capture), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            return capture;
        }

        private RuntimeTemporalReadLease Read(RuntimeTemporalHistory history, RuntimeTemporalCaptureHandle capture)
        {
            Assert.That(history.TryRead(capture, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            _leases.Add(lease);
            return lease;
        }

        private static RuntimeSnapshotFixture_GRC CreateValue(int count)
        {
            var patch = new RuntimeObjectPatch("temporal-values");
            patch.Components.Add(new ComponentPatch(1, ComponentPatchKind.Add, new byte[] { 23 }));
            return new RuntimeSnapshotFixture_GRC
            {
                Count = count,
                Numbers = new List<int> { 5, 7 },
                Indices = new[] { 11, 13 },
                Nested = new RuntimeSnapshotNestedValue { Value = 19, Entries = new List<int> { 17 }, RuntimeCache = 29 },
                Patch = patch,
                RuntimeStamp = 31,
                Callback = () => { },
            };
        }
    }

    public class RuntimeTemporalCloneProbeCodec : RuntimeComponentPatchCodec<RuntimeSnapshotFixture_GRC>
    {
        private readonly RuntimeComponentPatchCodec _generated;
        public int CloneCalls;
        public int EstimateCalls;
        public int FailClone;
        public Action BeforeClone;
        public Action BeforeEstimate;
        public Action<RuntimeSnapshotFixture_GRC> TransformClone;
        public override uint FieldCount => _generated.FieldCount;
        public override bool SupportsPreparedSchemaRestore => true;
        public override bool SupportsSchemaValueEstimate => true;

        public RuntimeTemporalCloneProbeCodec(RuntimeComponentPatchCodec generated) : base(generated.ComponentTypeId) => _generated = generated;
        protected override long EstimateSchemaValueBytesTyped(RuntimeSnapshotFixture_GRC value)
        {
            EstimateCalls++;
            BeforeEstimate?.Invoke();
            return _generated.EstimateSchemaValueBytes(value);
        }
        protected override RuntimeSnapshotFixture_GRC CloneTyped(RuntimeSnapshotFixture_GRC value)
        {
            CloneCalls++;
            BeforeClone?.Invoke();
            if (CloneCalls == FailClone)
                throw new InvalidOperationException("Injected completed-boundary clone failure.");
            var clone = (RuntimeSnapshotFixture_GRC)_generated.Clone(value);
            TransformClone?.Invoke(clone);
            return clone;
        }
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeSnapshotFixture_GRC value, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override RuntimeSnapshotFixture_GRC ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void CollectFieldPatchesTyped(RuntimeSnapshotFixture_GRC baseline, RuntimeSnapshotFixture_GRC current, List<FieldPatch> fields, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void ApplyFieldPatchTyped(RuntimeSnapshotFixture_GRC target, FieldPatch fieldPatch, RuntimePatchCodecContext context) => throw new NotSupportedException();
        protected override void InstallPreparedSchemaValuesTyped(RuntimeSnapshotFixture_GRC target, RuntimeSnapshotFixture_GRC prepared) => _generated.InstallPreparedSchemaValues(target, prepared);
    }
}
