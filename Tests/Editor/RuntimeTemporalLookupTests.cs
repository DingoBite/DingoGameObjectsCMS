using System;
using System.Collections;
using System.Collections.Generic;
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
    public class RuntimeTemporalLookupTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private readonly List<RuntimeTemporalHistoryEntry> _entries = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeStore _store;
        private World _world;
        private GameObject _coroutineParent;
        private uint _typeId;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return _generated.CompileGeneratedCodecs();
            _registry = _generated.GetGeneratedRegistry();
            _typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTemporalLookupTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeTemporalLookupTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore("temporal-lookup");
            _budget = new RuntimeTemporalHistoryBudget(2_000_000, 128);
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            foreach (var entry in _entries)
            {
                entry.DropIndex();
            }
            _owned.Clear();
            _entries.Clear();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void CollidingNumericEnrolmentsRequireExactOwnerAndReturnFirstOriginalRecord()
        {
            var firstOwner = new object();
            var secondOwner = new object();
            var first = Handle(firstOwner, 7, 100);
            var second = Handle(secondOwner, 7, 100);
            var entry = Entry(new[] { Captured(first, 10, 5), Captured(second, 20, 9), Captured(first, 30, 11) });
            var lease = Read(entry);
            Assert.That(lease.TryFind(first, out var firstValue), Is.True);
            Assert.That(firstValue.Incarnation, Is.EqualTo(5));
            Assert.That(firstValue.Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
            Assert.That(lease.TryFind(second, out var secondValue), Is.True);
            Assert.That(secondValue.Incarnation, Is.EqualTo(9));
            Assert.That(secondValue.Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(20));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(first).Count, Is.EqualTo(10));
            var unrelated = Handle(new object(), 7, 100);
            Assert.That(lease.TryFind(unrelated, out _), Is.False);
            Assert.Throws<KeyNotFoundException>(() => lease.Copy<RuntimeSnapshotFixture_GRC>(unrelated));
            Assert.That(lease.ComponentAt(2).Incarnation, Is.EqualTo(11));
        }

        [Test]
        public void ObjectLookupKeepsCanonicalOrderAndRequiresFullOwnerIdentity()
        {
            var firstOwner = new object();
            var first = new RuntimeTemporalObjectHandle(firstOwner, 9, _store, 100);
            var second = new RuntimeTemporalObjectHandle(new object(), 9, _store, 100);
            var lower = new RuntimeTemporalObjectHandle(firstOwner, 1, _store, 200);
            var entry = Entry(Array.Empty<RuntimeTemporalCapturedComponent>(), new[] { Definition(first, 4), RuntimeTemporalCapturedObject.Absent(lower), Definition(second, 8), Definition(first, 12) });
            var lease = Read(entry);
            Assert.That(lease.TryFind(first, out var firstValue), Is.True);
            Assert.That(firstValue.Incarnation, Is.EqualTo(4));
            Assert.That(lease.TryFind(second, out var secondValue), Is.True);
            Assert.That(secondValue.Incarnation, Is.EqualTo(8));
            Assert.That(lease.TryFind(lower, out var absent), Is.True);
            Assert.That(absent.IsPresent, Is.False);
            Assert.That(lease.TakeObject(0).Handle, Is.EqualTo(first));
            Assert.That(lease.TakeObject(1).Handle, Is.EqualTo(lower));
            Assert.That(lease.TakeObject(3).Incarnation, Is.EqualTo(12));
        }

        [Test]
        public void EnrolmentSortDoesNotChangeCapturedObjectOrderOrAliasReenrolment()
        {
            var first = CreateObject(10);
            var second = CreateObject(20);
            var third = CreateObject(30);
            var history = History();
            var thirdHandle = Enrol(history, third);
            var firstHandle = Enrol(history, first);
            var secondHandle = Enrol(history, second);
            var old = Capture(history, 1);
            Assert.That(old.TakeComponent(0), Is.EqualTo(firstHandle));
            Assert.That(old.TakeComponent(1), Is.EqualTo(secondHandle));
            Assert.That(old.TakeComponent(2), Is.EqualTo(thirdHandle));
            Success(history.Unenrol(firstHandle));
            var replacement = Enrol(history, first);
            var next = Capture(history, 2);
            Assert.That(replacement.EnrolmentId, Is.GreaterThan(secondHandle.EnrolmentId));
            Assert.That(old.TryFind(replacement, out _), Is.False);
            Assert.That(next.TryFind(firstHandle, out _), Is.False);
            Assert.That(next.TryFind(replacement, out var replaced), Is.True);
            Assert.That(replaced.Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(firstHandle).Count, Is.EqualTo(10));
            Assert.That(next.TakeComponent(0), Is.EqualTo(replacement));
            Assert.That(next.Copy<RuntimeSnapshotFixture_GRC>(thirdHandle).Count, Is.EqualTo(30));
        }

        [Test]
        public void MissingAdoptedSlotAndExplicitlyAbsentRecordRemainDistinct()
        {
            var live = CreateObject(10);
            var history = History();
            Enrol(history, live);
            Success(history.CaptureCompleted(1, out var capture));
            Success(history.TryRead(capture, out var old));
            Own(old);
            Success(history.TryCreateState(capture, out var state));
            Own(state);
            Success(state.TryReserve<RuntimeSnapshotFixture_GRC>(_store, live.InstanceId + 100, out var reserved));
            Assert.That(old.TryFind(reserved, out _), Is.False);
            Assert.Throws<KeyNotFoundException>(() => old.Copy<RuntimeSnapshotFixture_GRC>(reserved));
            var mapped = state.SourceComponent(old, state.FindIndex(reserved));
            Assert.That(mapped.Handle, Is.EqualTo(reserved));
            Assert.That(mapped.IsPresent, Is.False);
            Assert.That(mapped.Incarnation, Is.Zero);
            var next = Capture(history, 2);
            Assert.That(next.TryFind(reserved, out var explicitAbsence), Is.True);
            Assert.That(explicitAbsence.IsPresent, Is.False);
            Assert.That(next.Copy<RuntimeSnapshotFixture_GRC>(reserved), Is.Null);
        }

        [Test]
        public void FailedAdoptionReservesReplacementIndexBeforeChangingBindingsOrClaims()
        {
            var live = CreateObject(10);
            var history = History();
            var original = Enrol(history, live);
            var capture = Capture(history, 1);
            Success(history.TryCreateState(capture.Capture, out var state));
            Own(state);
            Success(state.TryReadHead(state.Head, out var head));
            Own(head);
            var oldHead = state.Head;
            var originalIndex = state.FindIndex(original);
            var bytesBeforeBlocker = _budget.RetainedBytes;
            var pinsBeforeAttempt = _budget.ActiveReadLeases;
            var objectId = live.InstanceId + 100;
            var blocker = _budget.MaxRetainedBytes - _budget.RetainedBytes - 128;
            Assert.That(_budget.TryReserve(blocker), Is.True);
            var blockerReleased = false;
            try
            {
                var bytesBeforeAttempt = _budget.RetainedBytes;
                Assert.That(state.TryReserve<RuntimeSnapshotFixture_GRC>(_store, objectId, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
                Assert.That(rejected.EnrolmentId, Is.Zero);
                Assert.That(state.ComponentCount, Is.EqualTo(1));
                Assert.That(state.FindIndex(original), Is.EqualTo(originalIndex));
                Assert.That(state.Head, Is.EqualTo(oldHead));
                Assert.That(head.Copy<RuntimeSnapshotFixture_GRC>(original).Count, Is.EqualTo(10));
                Assert.That(_budget.RetainedBytes, Is.EqualTo(bytesBeforeAttempt));
                Assert.That(_budget.ActiveReadLeases, Is.EqualTo(pinsBeforeAttempt));
                Assert.That(_store.TemporalOwnership.IsComponentOwner(history, objectId, _typeId), Is.False);
                Assert.That(_store.TemporalOwnership.IsPresenceOwner(history, objectId, _typeId), Is.False);
                Assert.That(_store.TemporalOwnership.CheckStructureWrite(objectId, _typeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
                _budget.Release(blocker);
                blockerReleased = true;
                Assert.That(_budget.RetainedBytes, Is.EqualTo(bytesBeforeBlocker));
                Success(state.TryReserve<RuntimeSnapshotFixture_GRC>(_store, objectId, out var adopted));
                var adoptedIndex = state.FindIndex(adopted);
                Assert.That(adoptedIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(adoptedIndex, Is.Not.EqualTo(originalIndex));
                Assert.That(state.FindIndex(original), Is.EqualTo(originalIndex));
                Assert.That(state.SourceComponent(head, originalIndex).Handle, Is.EqualTo(original));
                Assert.That(head.TryFind(adopted, out _), Is.False);
                var source = state.SourceComponent(head, adoptedIndex);
                Assert.That(source.Handle, Is.EqualTo(adopted));
                Assert.That(source.IsPresent, Is.False);
                Assert.That(head.Copy<RuntimeSnapshotFixture_GRC>(original).Count, Is.EqualTo(10));
                Assert.That(_budget.ActiveReadLeases, Is.EqualTo(pinsBeforeAttempt));
                Assert.That(_store.TemporalOwnership.IsComponentOwner(history, objectId, _typeId), Is.True);
                Assert.That(_store.TemporalOwnership.IsPresenceOwner(history, objectId, _typeId), Is.True);
            }
            finally
            {
                if (!blockerReleased)
                    _budget.Release(blocker);
            }
        }

        [Test]
        public void RetainedIndexRemainsReadableAfterEvictionAndReleasesWithFinalPin()
        {
            var handle = Handle(new object(), 100, 1);
            var entry = Entry(new[] { Captured(handle, 40, 17) });
            var lease = Read(entry);
            var retained = _budget.RetainedBytes;
            entry.DropIndex();
            Assert.That(_budget.RetainedBytes, Is.EqualTo(retained));
            Assert.That(lease.TryFind(handle, out var value), Is.True);
            Assert.That(value.Incarnation, Is.EqualTo(17));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(handle).Count, Is.EqualTo(40));
            lease.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.Throws<ObjectDisposedException>(() => lease.TryFind(handle, out _));
            Assert.Throws<ObjectDisposedException>(() => entry.TryFind(handle, out _));
        }

        [Test]
        public void CallerArrayMutationCannotRetargetEntryPrivateLookup()
        {
            var owner = new object();
            var first = Handle(owner, 20, 1);
            var second = Handle(owner, 2, 2);
            var source = new[] { Captured(first, 10, 1), Captured(second, 20, 1) };
            var entry = Entry(source);
            source[0] = source[1];
            Assert.That(entry.TryFind(first, out var retained), Is.True);
            Assert.That(retained.Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
            Assert.That(entry.TakeComponent(0), Is.EqualTo(first));
        }

        [Test]
        public void CaptureChargesDeclaredIndexMetadata()
        {
            var first = CreateObject(10);
            var second = CreateObject(20);
            var history = History();
            Enrol(history, first);
            Enrol(history, second);
            var ownerBytes = _budget.RetainedBytes;
            var lease = Capture(history, 1);
            var expected = RuntimeTemporalHistory.ENTRY_BYTES + RuntimeTemporalHistory.STORE_BYTES + 2 * RuntimeTemporalHistory.COMPONENT_RECORD_BYTES + RuntimeTemporalHandleIndex.EstimatedBytes(2) + lease.SnapshotAt(0).EstimatedBytes + lease.SnapshotAt(1).EstimatedBytes;
            Assert.That(_budget.RetainedBytes - ownerBytes - RuntimeTemporalHistoryBudget.LEASE_BYTES, Is.EqualTo(expected));
        }

        private RuntimeTemporalHistory History() => Own(new RuntimeTemporalHistory(_registry, _budget, 4, 8, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC))));

        private GameRuntimeObject CreateObject(int count)
        {
            var value = _store.Create();
            value.AddOrReplaceById(_typeId, new RuntimeSnapshotFixture_GRC { Count = count });
            _store.FlushToQuiescence();
            return value;
        }

        private RuntimeTemporalComponentHandle Enrol(RuntimeTemporalHistory history, GameRuntimeObject value)
        {
            Success(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, value.InstanceId, out var handle));
            return handle;
        }

        private RuntimeTemporalReadLease Capture(RuntimeTemporalHistory history, ulong boundary)
        {
            Success(history.CaptureCompleted(boundary, out var capture));
            Success(history.TryRead(capture, out var lease));
            return Own(lease);
        }

        private RuntimeTemporalComponentHandle Handle(object owner, ulong enrolment, long objectId) => new(owner, enrolment, _store, objectId, _typeId);
        private RuntimeTemporalCapturedComponent Captured(RuntimeTemporalComponentHandle handle, int count, ulong incarnation) => new(handle, new RuntimeComponentValueSnapshot(_registry, new RuntimeSnapshotFixture_GRC { Count = count }), incarnation);
        private RuntimeTemporalCapturedObject Definition(RuntimeTemporalObjectHandle handle, ulong incarnation) => new(handle, new GameRuntimeObject(), incarnation, RuntimeStoreStructureChange.NO_PARENT_ID, RuntimeStoreStructureChange.NO_INDEX, true);

        private RuntimeTemporalHistoryEntry Entry(RuntimeTemporalCapturedComponent[] components, RuntimeTemporalCapturedObject[] objects = null)
        {
            objects ??= Array.Empty<RuntimeTemporalCapturedObject>();
            var stores = new[] { new RuntimeTemporalCapturedStore(_store) };
            var bytes = RuntimeTemporalHistory.ENTRY_BYTES + RuntimeTemporalHistory.STORE_BYTES + components.Length * RuntimeTemporalHistory.COMPONENT_RECORD_BYTES + objects.Length * RuntimeTemporalHistory.OBJECT_RECORD_BYTES + RuntimeTemporalHandleIndex.EstimatedBytes(components.Length) + RuntimeTemporalHandleIndex.EstimatedBytes(objects.Length);
            foreach (var value in components)
            {
                bytes += value.Values?.EstimatedBytes ?? 0;
            }
            Assert.That(_budget.TryReserve(bytes), Is.True);
            var entry = RuntimeTemporalHistoryEntry.CreatePrepared(_budget, bytes, new RuntimeTemporalCaptureHandle(new object(), 1, 1, 1), stores, components, objects);
            _entries.Add(entry);
            return entry;
        }

        private RuntimeTemporalReadLease Read(RuntimeTemporalHistoryEntry entry)
        {
            Success(entry.TryAcquire(out var lease));
            return Own(lease);
        }

        private T Own<T>(T value) where T : IDisposable
        {
            _owned.Add(value);
            return value;
        }

        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}
