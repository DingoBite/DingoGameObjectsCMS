using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using NUnit.Framework;
using Newtonsoft.Json;
using Unity.Entities;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using Hash128 = UnityEngine.Hash128;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalStructureTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeStore _store;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalStructureOwnerProbe _lifecycle;
        private RuntimeTemporalComponentHandle _component;
        private RuntimeTemporalObjectHandle _object;
        private GameRuntimeObject _live;
        private RuntimeTemporalReadLease _initial;
        private World _world;
        private GameObject _coroutineParent;
        private uint _typeId;
        private uint _unselectedType;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return _generated.CompileGeneratedCodecs();
            _registry = _generated.GetGeneratedRegistry();
            _typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _unselectedType = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTemporalStructureTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeTemporalStructureTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore("temporal-structure");
            _lifecycle = new RuntimeTemporalStructureOwnerProbe();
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
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            Assert.That(_lifecycle.ActiveLeases, Is.Zero, "Every immutable root and retained reader must release its resource pin.");
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void MixedObjectComponentRemovalPreservesUnselectedStateAndRestoresHistoricalIncarnation()
        {
            var state = CreateState(false, true);
            var unselected = _live.GetById(_unselectedType);
            var original = _live.GetById(_typeId);
            var before = state.Head;
            var notifications = 0;
            _store.DirtyPublishCompleted += _ =>
            {
                notifications++;
                Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
                Assert.That(_live.GetById(_unselectedType), Is.SameAs(unselected));
                Assert.That(state.Head.Version, Is.GreaterThan(before.Version));
            };
            var candidate = Predict(state, workspace => Success(workspace.Remove(_component)));
            Success(Prepare(state, candidate).Commit());
            Assert.That(_live.GetById(_typeId), Is.Null);
            Assert.That(_initial.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
            ((RuntimeSnapshotReadonlyFixture_GRC)unselected).Value = new RuntimeSnapshotReadonlyValue(900);
            _store.SetDirty(_live.InstanceId, _unselectedType);
            _store.FlushToQuiescence();
            Success(Prepare(state, Predict(state, _ => { })).Commit());
            var restored = (RuntimeSnapshotFixture_GRC)_live.GetById(_typeId);
            Assert.That(restored, Is.Not.SameAs(original));
            Assert.That(restored.Count, Is.EqualTo(10));
            Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)unselected).Value.Number, Is.EqualTo(900));
            Success(state.TryReadHead(state.Head, out var current));
            Own(current);
            Assert.That(current.ComponentAt(0).Incarnation, Is.EqualTo(_initial.ComponentAt(0).Incarnation));
            Assert.That(notifications, Is.EqualTo(3));
        }

        [Test]
        public void WholeObjectDespawnAndRestorePreserveLogicalIdentityWithNewClrInstances()
        {
            var state = CreateState(true);
            var oldObject = _live;
            var oldComponent = _live.GetById(_typeId);
            var oldRevision = _store.StoreRevision;
            Success(Prepare(state, Predict(state, workspace => Success(workspace.Despawn(_object)))).Commit());
            Assert.That(_store.TryTakeRO(oldObject.InstanceId, out _), Is.False);
            Assert.That(state.BindingAt(0).Component, Is.Null);
            Success(Prepare(state, Predict(state, _ => { })).Commit());
            var restored = _store.TakeRO(oldObject.InstanceId);
            Assert.That(restored, Is.Not.SameAs(oldObject));
            Assert.That(restored.GUID, Is.EqualTo(oldObject.GUID));
            Assert.That(restored.GetById(_typeId), Is.Not.SameAs(oldComponent));
            Assert.That(((RuntimeSnapshotFixture_GRC)restored.GetById(_typeId)).Count, Is.EqualTo(10));
            Assert.That(_store.StoreRevision, Is.EqualTo(oldRevision));
            Assert.That(state.ObjectBindingAt(0).Incarnation, Is.EqualTo(_initial.TakeObject(0).Incarnation));
            Assert.That(state.BindingAt(0).IsCurrent, Is.True);
            Assert.That(_lifecycle.CompleteCalls, Is.EqualTo(2));
        }

        [Test]
        public void NewSpawnAtSameNumericSlotGetsNewObjectAndComponentIncarnations()
        {
            var state = CreateState(true);
            Success(state.BeginConfirmed(state.Confirmed, 12, Dependencies(12), out var ingest));
            Own(ingest);
            Success(ingest.Despawn(_object));
            Success(ingest.CommitConfirmed(out _));
            var definition = _initial.TakeObject(0);
            var candidate = Predict(state, workspace =>
            {
                Success(workspace.Spawn(_object, definition));
                Success(workspace.Set(_component, Value(77)));
            });
            Success(Prepare(state, candidate).Commit());
            Assert.That(state.ObjectBindingAt(0).Incarnation, Is.GreaterThan(definition.Incarnation));
            Assert.That(state.BindingAt(0).Incarnation, Is.GreaterThan(_initial.ComponentAt(0).Incarnation));
            Assert.That(((RuntimeSnapshotFixture_GRC)_store.TakeRO(_live.InstanceId).GetById(_typeId)).Count, Is.EqualTo(77));
            Assert.That(_initial.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
        }

        [Test]
        public void WholeOwnerCanRemoveAndAddComponentWithoutReplacingSurvivingObject()
        {
            var state = CreateState(true);
            Success(Prepare(state, Predict(state, workspace => Success(workspace.Remove(_component)))).Commit());
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(_live.GetById(_typeId), Is.Null);
            Success(Prepare(state, Predict(state, _ => { })).Commit());
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(((RuntimeSnapshotFixture_GRC)_live.GetById(_typeId)).Count, Is.EqualTo(10));
        }

        [Test]
        public void PreparationFailureDoesNotMutateStoreOrPublish()
        {
            var state = CreateState(true);
            var head = state.Head;
            var dirty = _store.DirtyPublishVersion;
            _lifecycle.FailPrepare = true;
            var candidate = Predict(state, workspace => Success(workspace.Despawn(_object)));
            Assert.That(state.PreparePublication(candidate, Context(), out var plan), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(plan, Is.Null);
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(dirty));
            Assert.That(_lifecycle.ApplyCalls, Is.Zero);
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
        }

        [Test]
        public void PartialNativeApplyFailureRestoresOriginalStructureAndDoesNotPublish()
        {
            var state = CreateState(true);
            var head = state.Head;
            var dirty = _store.DirtyPublishVersion;
            _lifecycle.FailApply = true;
            var plan = Prepare(state, Predict(state, workspace => Success(workspace.Despawn(_object))));
            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(_lifecycle.NativeBalance, Is.Zero);
            Assert.That(_lifecycle.UndoCalls, Is.EqualTo(1));
            Assert.That(_lifecycle.CompleteCalls, Is.Zero);
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(dirty));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
        }

        [Test]
        public void FailedNativeUndoRetainsParticipantAndRecoversExactH0OnRetry()
        {
            var state = CreateState(true);
            var head = state.Head;
            _lifecycle.FailApply = true;
            _lifecycle.UndoFailures = 1;
            var plan = Prepare(state, Predict(state, workspace => Success(workspace.Despawn(_object))));
            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Assert.That(_lifecycle.NativeBalance, Is.EqualTo(1));
            Assert.That(_lifecycle.PreparedDisposals, Is.Zero);
            Assert.That(_history.CaptureCompleted(14, out _), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Success(state.Recover(Context()));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(_lifecycle.NativeBalance, Is.Zero);
            Assert.That(_lifecycle.UndoCalls, Is.EqualTo(2));
            Assert.That(_lifecycle.PreparedDisposals, Is.EqualTo(1));
            Assert.That(state.Head, Is.EqualTo(head));
        }

        [Test]
        public void ClosedWorkspaceAbortReleasesItsBudgetWithoutPreparingLifecycle()
        {
            var state = CreateState(true);
            var before = _budget.RetainedBytes;
            var leases = _lifecycle.ActiveLeases;
            Success(state.BeginPrediction(state.Confirmed, 13, out var workspace));
            Success(workspace.Despawn(_object));
            workspace.Dispose();
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(_lifecycle.ActiveLeases, Is.EqualTo(leases));
            Assert.That(_lifecycle.PrepareCalls, Is.Zero);
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
        }

        [Test]
        public void IncompleteWholeObjectCompositionIsRejectedBeforeOwnershipOrMutation()
        {
            CreateHistory(true, 2);
            var before = _budget.RetainedBytes;
            Assert.That(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(_store.TemporalOwnership.IsStructureOwner(_history, _live.InstanceId), Is.False);
            Assert.That(_live.GetById(_unselectedType), Is.Not.Null);
        }

        [Test]
        public void WholeObjectComponentRemovalPreservesUnownedChildAndItsTopology()
        {
            CreateHistory(false, 2);
            var child = _store.CreateChild(_live.InstanceId);
            _store.FlushToQuiescence();
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _object));
            var state = InitializeAndSeed();
            Success(Prepare(state, Predict(state, workspace => Success(workspace.Remove(_component)))).Commit());
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(_live.GetById(_typeId), Is.Null);
            Assert.That(_store.TakeRO(child.InstanceId), Is.SameAs(child));
            Assert.That(_store.TryTakeParentRO(child.InstanceId, out var parent), Is.True);
            Assert.That(parent, Is.SameAs(_live));
            Assert.That(_store.TryTakeChildren(_live.InstanceId, out var children), Is.True);
            Assert.That(children, Is.EqualTo(new[] { child.InstanceId }));
        }

        [Test]
        public void DespawnCannotLeaveUnownedChildAttachedToMissingParent()
        {
            CreateHistory(false, 2);
            var child = _store.CreateChild(_live.InstanceId);
            _store.FlushToQuiescence();
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _object));
            var state = InitializeAndSeed();
            Success(state.BeginPrediction(state.Confirmed, 13, out var workspace));
            Own(workspace);
            Success(workspace.Despawn(_object));
            Assert.That(workspace.Seal(out _), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(_store.TakeRO(child.InstanceId), Is.SameAs(child));
        }

        [Test]
        public void OrdinaryLifecycleCannotBypassExplicitPresenceOwner()
        {
            CreateState(false, true);
            Assert.Throws<RuntimeStoreWriteBusyException>(() => _live.RemoveByTypeId(_typeId));
            Assert.Throws<RuntimeStoreWriteBusyException>(() => _live.AddOrReplaceById(_typeId, Value(21)));
            Assert.That(_store.TryAdmitWrite(_live.InstanceId, _typeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(((RuntimeSnapshotFixture_GRC)_live.GetById(_typeId)).Count, Is.EqualTo(10));
        }

        [Test]
        public void EvictedReadLeaseRetainsDefinitionAndExternalResourcesAfterOwnerDisposal()
        {
            CreateHistory(false, 1);
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _object));
            Success(_history.CaptureCompleted(1, out var first));
            Success(_history.TryRead(first, out var retained));
            Own(retained);
            Success(_history.CaptureCompleted(2, out _));
            Assert.That(_lifecycle.ActiveLeases, Is.EqualTo(2));
            _history.Dispose();
            Assert.That(_lifecycle.ActiveLeases, Is.EqualTo(1));
            Assert.That(retained.TakeObject(0).Guid, Is.EqualTo(_live.GUID));
            Assert.That(retained.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
            retained.Dispose();
            Assert.That(_lifecycle.ActiveLeases, Is.Zero);
        }

        [Test]
        public void IdleStateCanReserveNewAbsentSlotsAndSpawnWithoutInvalidatingOlderRoots()
        {
            var state = CreateState(true);
            var id = _live.InstanceId + 100;
            Success(state.TryOwnObject(_store, id, _lifecycle, out var objectSlot));
            Success(state.TryReserve<RuntimeSnapshotFixture_GRC>(_store, id, out var componentSlot));
            var prototype = new GameRuntimeObject { InstanceId = id, StoreId = _store.Id, Realm = _store.Realm };
            var definition = new RuntimeTemporalCapturedObject(objectSlot, prototype, 1, RuntimeStoreStructureChange.NO_PARENT_ID, RuntimeStoreStructureChange.NO_INDEX, true);
            var candidate = Predict(state, workspace =>
            {
                Success(workspace.Spawn(objectSlot, definition));
                Success(workspace.Set(componentSlot, Value(42)));
            });
            Success(Prepare(state, candidate).Commit());
            Assert.That(((RuntimeSnapshotFixture_GRC)_store.TakeRO(id).GetById(_typeId)).Count, Is.EqualTo(42));
            Assert.That(_initial.ComponentCount, Is.EqualTo(1));
            Assert.That(_initial.ObjectCount, Is.EqualTo(1));
            Assert.That(_initial.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
        }

        [Test]
        public void ResourceRetentionReadsPrivateConfirmedAndCandidateValues()
        {
            var state = CreateState(true);
            var retainedCounts = new List<int>();
            _lifecycle.OnRetain = (_, values) =>
            {
                foreach (var value in values)
                {
                    if (value.IsPresent)
                        retainedCounts.Add(value.Values.Copy<RuntimeSnapshotFixture_GRC>().Count);
                }
            };
            Success(state.BeginConfirmed(state.Confirmed, 15, Dependencies(15), out var ingest));
            Own(ingest);
            Success(ingest.Set(_component, Value(90)));
            Success(ingest.CommitConfirmed(out _));
            Assert.That(((RuntimeSnapshotFixture_GRC)_live.GetById(_typeId)).Count, Is.EqualTo(10));
            Predict(state, workspace => Success(workspace.Set(_component, Value(70))));
            Assert.That(retainedCounts, Is.EqualTo(new[] { 90, 70 }));
            Assert.That(((RuntimeSnapshotFixture_GRC)_live.GetById(_typeId)).Count, Is.EqualTo(10));
        }

        [Test]
        public void ResourceRetentionFailureReleasesPreviouslyAcquiredPinsAndStagingBudget()
        {
            CreateHistory(false, 3);
            var second = _store.Create();
            second.AddOrReplaceById(_typeId, Value(20));
            _store.FlushToQuiescence();
            Success(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, second.InstanceId, out _));
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _object));
            Success(_history.TryOwnObject(_store, second.InstanceId, _lifecycle, out _));
            var before = _budget.RetainedBytes;
            _lifecycle.FailRetainAt = 2;
            Assert.Throws<InvalidOperationException>(() => _history.CaptureCompleted(1, out _));
            Assert.That(_lifecycle.ActiveLeases, Is.Zero);
            Assert.That(_history.Count, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
        }

        [Test]
        public void RetainedPreviousHistoryGenerationCannotRestoreReplacementState()
        {
            CreateState(true);
            _history.Reset();
            Success(_history.CaptureCompleted(20, out var capture));
            Success(_history.TryCreateState(capture, out var replacement));
            Own(replacement);
            Success(replacement.BeginConfirmed(default, 21, Dependencies(21), out var workspace));
            Own(workspace);
            Assert.That(workspace.RestoreStructure(_initial), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_initial.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
        }

        [Test]
        public void DisposalDuringNativeApplyAbortsAndRestoresH0BeforeReleasingOwner()
        {
            var state = CreateState(true);
            var head = state.Head;
            var dirty = _store.DirtyPublishVersion;
            _lifecycle.OnApply = state.Dispose;
            var plan = Prepare(state, Predict(state, workspace => Success(workspace.Despawn(_object))));
            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(state.IsDisposed, Is.True);
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(dirty));
            Assert.That(_lifecycle.NativeBalance, Is.Zero);
            Assert.That(_lifecycle.UndoCalls, Is.EqualTo(1));
            Assert.That(_lifecycle.CompleteCalls, Is.Zero);
        }

        [Test]
        public void RetirementDuringNativeApplyDoesNotUndoOrPublishIntoReplacementStore()
        {
            var state = CreateState(true);
            RuntimeStore replacement = null;
            GameRuntimeObject replacementObject = null;
            _lifecycle.OnApply = () =>
            {
                Assert.That(RuntimeStores.RemoveRuntimeStore(_store.Id, _store.Realm), Is.True);
                replacement = RuntimeStores.GetOrAddRuntimeStore(_store.Id);
                replacementObject = replacement.Create();
                replacementObject.AddOrReplaceById(_typeId, Value(555));
                replacement.FlushToQuiescence();
            };
            var plan = Prepare(state, Predict(state, workspace => Success(workspace.Despawn(_object))));
            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(state.IsDisposed, Is.True);
            Assert.That(replacement, Is.Not.SameAs(_store));
            Assert.That(replacement.TakeRO(replacementObject.InstanceId), Is.SameAs(replacementObject));
            Assert.That(((RuntimeSnapshotFixture_GRC)replacementObject.GetById(_typeId)).Count, Is.EqualTo(555));
            Assert.That(_lifecycle.UndoCalls, Is.Zero);
            Assert.That(_lifecycle.CompleteCalls, Is.Zero);
        }

        [Test]
        public void ReusedOldComponentInNewObjectIncarnationStillGetsIndependentSchemaUndo()
        {
            var state = CreateState(true);
            var oldComponent = _live.GetById(_typeId);
            var head = state.Head;
            Success(state.BeginConfirmed(state.Confirmed, 22, Dependencies(22), out var ingest));
            Own(ingest);
            Success(ingest.Despawn(_object));
            Success(ingest.CommitConfirmed(out _));
            _lifecycle.ReuseComponent = true;
            var candidate = Predict(state, workspace =>
            {
                Success(workspace.Spawn(_object, _initial.TakeObject(0)));
                Success(workspace.Set(_component, Value(99)));
            });
            var plan = Prepare(state, candidate);
            Assert.That(plan.Commit(() => RuntimeTemporalHistoryResult.InstallFailed), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(_store.TakeRO(_live.InstanceId), Is.SameAs(_live));
            Assert.That(_live.GetById(_typeId), Is.SameAs(oldComponent));
            Assert.That(((RuntimeSnapshotFixture_GRC)oldComponent).Count, Is.EqualTo(10));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
        }

        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(1, true)]
        [TestCase(2, true)]
        public void RestoreEstimatorDisposalOrRetirementCannotReserveAfterWorkspaceRelease(int estimateStage, bool retireStore)
        {
            var probe = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(probe);
            _registry = registry;
            var state = CreateState(true);
            var head = state.Head;
            var confirmed = state.Confirmed;
            var before = _budget.RetainedBytes;
            Success(state.BeginPrediction(confirmed, 30, out var workspace));
            Own(workspace);
            var estimates = 0;
            var clones = 0;
            probe.BeforeClone = () => clones++;
            probe.BeforeEstimate = () =>
            {
                estimates++;
                if (estimates != estimateStage)
                    return;
                if (retireStore)
                    Assert.That(RuntimeStores.RemoveRuntimeStore(_store.Id, _store.Realm), Is.True);
                else
                    workspace.Dispose();
            };
            RuntimeTemporalHistoryResult result;
            try
            {
                result = workspace.RestoreStructure(_initial);
            }
            finally
            {
                probe.BeforeClone = null;
                probe.BeforeEstimate = null;
            }

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Aborted));
            Assert.That(estimates, Is.EqualTo(estimateStage));
            Assert.That(clones, Is.EqualTo(estimateStage - 1), "No codec work may continue after the estimator releases its owner.");
            Assert.That(_initial.Copy<RuntimeSnapshotFixture_GRC>(_component).Count, Is.EqualTo(10));
            if (!retireStore)
            {
                Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
                Assert.That(state.Head, Is.EqualTo(head));
                Assert.That(state.Confirmed, Is.EqualTo(confirmed));
                Assert.That(((RuntimeSnapshotFixture_GRC)_live.GetById(_typeId)).Count, Is.EqualTo(10));
                Success(state.BeginPrediction(confirmed, 31, out var retry));
                Own(retry);
                retry.Dispose();
                Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            }
            else
                Assert.That(state.IsDisposed, Is.True);
            workspace.Dispose();
            state.Dispose();
            _history.Dispose();
            _initial.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_lifecycle.ActiveLeases, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResourceSelectionPreservesExactRowsSnapshotsAndIndependentLists(bool ordered)
        {
            var owner = new object();
            var first = new RuntimeTemporalComponentHandle(owner, 1, _store, 7, _typeId);
            var absent = new RuntimeTemporalComponentHandle(owner, 2, _store, 7, _unselectedType);
            var other = new RuntimeTemporalComponentHandle(owner, 3, _store, 9, _typeId);
            var snapshot = new RuntimeComponentValueSnapshot(_registry, Value(11));
            var rows = new[] { new RuntimeTemporalCapturedComponent(first, snapshot, 1), RuntimeTemporalCapturedComponent.Absent(absent), new RuntimeTemporalCapturedComponent(other, new RuntimeComponentValueSnapshot(_registry, Value(22)), 1) };
            if (!ordered)
            {
                var middle = rows[1];
                rows[1] = rows[2];
                rows[2] = middle;
            }
            var definition = RuntimeTemporalCapturedObject.Absent(new RuntimeTemporalObjectHandle(owner, 1, _store, 7));
            var selection = new RuntimeTemporalFrameResourceSelection(rows, 2);
            var expected = RuntimeTemporalFrameResourceComponents.Select(rows, definition);
            var actual = selection.Select(definition);
            Assert.That(actual.Count, Is.EqualTo(expected.Count));
            for (var i = 0; i < expected.Count; i++)
            {
                Assert.That(actual[i].Handle, Is.EqualTo(expected[i].Handle));
                Assert.That(actual[i].Values, Is.SameAs(expected[i].Values));
            }
            Assert.That(selection.Select(definition), Is.Not.SameAs(actual));
            Assert.That(selection.Select(RuntimeTemporalCapturedObject.Absent(new RuntimeTemporalObjectHandle(owner, 2, _store, 9))).Count, Is.EqualTo(1));
            Assert.That(selection.Select(RuntimeTemporalCapturedObject.Absent(new RuntimeTemporalObjectHandle(owner, 3, _store, 999))).Count, Is.Zero);
            actual[0].Values.Copy<RuntimeSnapshotFixture_GRC>().Count = 999;
            Assert.That(actual[0].Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(11));
            Assert.That(actual[1].IsPresent, Is.False);
        }

        [Test]
        public void CaptureResourceCallbacksKeepEnrolmentOrderAndStablePrivateSnapshotLists()
        {
            CreateHistory(false, 3);
            var second = _store.Create();
            second.AddOrReplaceById(_typeId, Value(20));
            _store.FlushToQuiescence();
            Success(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, second.InstanceId, out _));
            Success(_history.TryOwnObject(_store, second.InstanceId, _lifecycle, out _));
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _));
            var callbackObjects = new List<long>();
            var callbackValues = new List<IReadOnlyList<RuntimeTemporalCapturedComponent>>();
            _lifecycle.OnRetain = (definition, values) =>
            {
                callbackObjects.Add(definition.Handle.ObjectId);
                callbackValues.Add(values);
                Assert.That(_history.CaptureCompleted(99, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            };
            Success(_history.CaptureCompleted(7, out var capture));
            Assert.That(callbackObjects, Is.EqualTo(new[] { second.InstanceId, _live.InstanceId }));
            Success(_history.TryRead(capture, out var source));
            Own(source);
            Assert.That(callbackValues[0].Count, Is.EqualTo(1));
            Assert.That(callbackValues[1].Count, Is.EqualTo(1));
            Assert.That(callbackValues[0], Is.Not.SameAs(callbackValues[1]));
            for (var i = 0; i < source.ComponentCount; i++)
            {
                var row = source.ComponentAt(i);
                var callback = row.Handle.ObjectId == second.InstanceId ? callbackValues[0] : callbackValues[1];
                Assert.That(callback[0].Values, Is.SameAs(row.Values));
            }
            _lifecycle.OnRetain = null;
            second.TakeRW<RuntimeSnapshotFixture_GRC>().Count = 200;
            _store.FlushToQuiescence();
            Success(_history.CaptureCompleted(8, out _));
            Assert.That(callbackValues[0][0].Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(20));
            Assert.That(callbackValues[1][0].Values.Copy<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResourceCallbackSelectedMutationStillReleasesRejectedFrameLeases(bool historyCapture)
        {
            var state = CreateState(true);
            var active = _lifecycle.ActiveLeases;
            _lifecycle.OnRetain = (_, _) =>
            {
                _lifecycle.OnRetain = null;
                _live.TakeRW<RuntimeSnapshotFixture_GRC>().Count = 99;
            };
            if (historyCapture)
                Assert.That(_history.CaptureCompleted(9, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            else
            {
                Success(state.BeginPrediction(state.Confirmed, 13, out var workspace));
                using (workspace)
                {
                    Success(workspace.Set(_component, Value(70)));
                    Assert.That(workspace.Seal(out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
                }
            }
            Assert.That(_lifecycle.ActiveLeases, Is.EqualTo(active));
        }

        [Test, Explicit("Supplementary Editor reference/range resource selection measurements; no wall-time or allocation gate."), Timeout(120000)]
        public void ResourceSelectionReferenceComparison()
        {
            const int warmupIterations = 3;
            const int measuredIterations = 15;
            var scenarios = new List<object>();
            var sizes = new[] { 1, 32, 256, 1024 };
            foreach (var objectCount in sizes)
            {
                foreach (var sorted in new[] { true, false })
                {
                    var owner = new object();
                    var definitions = new RuntimeTemporalCapturedObject[objectCount];
                    var rows = new RuntimeTemporalCapturedComponent[objectCount * 2];
                    for (var i = 0; i < objectCount; i++)
                    {
                        var objectId = i + 7;
                        definitions[i] = RuntimeTemporalCapturedObject.Absent(new RuntimeTemporalObjectHandle(owner, (ulong)(i + 1), _store, objectId));
                        var present = new RuntimeTemporalComponentHandle(owner, (ulong)(i * 2 + 1), _store, objectId, _typeId);
                        var absent = new RuntimeTemporalComponentHandle(owner, (ulong)(i * 2 + 2), _store, objectId, _unselectedType);
                        rows[i * 2] = new RuntimeTemporalCapturedComponent(present, new RuntimeComponentValueSnapshot(_registry, Value(i + 11)), 1);
                        rows[i * 2 + 1] = RuntimeTemporalCapturedComponent.Absent(absent);
                    }
                    if (!sorted)
                        Array.Reverse(rows);
                    var referenceLists = new IReadOnlyList<RuntimeTemporalCapturedComponent>[objectCount];
                    var rangeLists = new IReadOnlyList<RuntimeTemporalCapturedComponent>[objectCount];
                    var referenceTicks = new long[measuredIterations];
                    var rangeTicks = new long[measuredIterations];
                    var referenceFirst = new bool[measuredIterations];
                    for (var iteration = -warmupIterations; iteration < measuredIterations; iteration++)
                    {
                        var previousReference = referenceLists[0];
                        var previousRange = rangeLists[0];
                        var first = (iteration + warmupIterations) % 2 == 0;
                        long reference;
                        long range;
                        if (first)
                        {
                            reference = MeasureResourceSelection(rows, definitions, referenceLists, false);
                            range = MeasureResourceSelection(rows, definitions, rangeLists, true);
                        }
                        else
                        {
                            range = MeasureResourceSelection(rows, definitions, rangeLists, true);
                            reference = MeasureResourceSelection(rows, definitions, referenceLists, false);
                        }
                        ValidateResourceSelection(definitions, referenceLists, rangeLists, previousReference, previousRange, sorted);
                        if (iteration < 0)
                            continue;
                        referenceTicks[iteration] = reference;
                        rangeTicks[iteration] = range;
                        referenceFirst[iteration] = first;
                    }
                    scenarios.Add(new
                    {
                        Objects = objectCount,
                        Components = rows.Length,
                        RowOrder = sorted ? "owner-sorted; present then absent" : "reversed rows; absent then present per owner",
                        SelectionPath = sorted && objectCount > 1 ? "range" : "full-scan fallback",
                        ValidatedRowsPerSample = rows.Length,
                        ReferenceFirst = referenceFirst,
                        ReferenceElapsedTicks = referenceTicks,
                        CandidateElapsedTicks = rangeTicks
                    });
                }
            }
            var report = new
            {
                SchemaVersion = 1,
                Fixture = GetType().FullName + "." + nameof(ResourceSelectionReferenceComparison),
                Status = "Passed",
                RecordedUtc = DateTime.UtcNow.ToString("O"),
                UnityVersion = Application.unityVersion,
                RuntimeVersion = Environment.Version.ToString(),
                OperatingSystem = Environment.OSVersion.ToString(),
                ProcessorCount = Environment.ProcessorCount,
                Is64BitProcess = Environment.Is64BitProcess,
                StopwatchFrequency = Stopwatch.Frequency,
                StopwatchIsHighResolution = Stopwatch.IsHighResolution,
                TimeUnit = "Stopwatch ticks; milliseconds = ticks * 1000 / StopwatchFrequency",
                WarmupIterations = warmupIterations,
                MeasuredIterations = measuredIterations,
                AllocationBytes = (long?)null,
                Methodology = "Supplementary Editor microbenchmark on identical privately constructed rows. Reference calls the unchanged full-scan selector for every owner. Candidate includes selector construction/order inspection and every owner selection. Both materialize complete independent readonly lists. Source/snapshot/result-array construction, assertions, evidence and JSON are outside stamps. Order alternates per iteration. One-object rows use the original selector in both paths. No full capture, Player, network, native-memory, allocation-byte or FPS claim; no timing gate.",
                Scenarios = scenarios
            };
            const string reportPath = "Temp/K2Performance257Phase4/phase6/resource-selection.json";
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath));
            File.WriteAllText(reportPath, JsonConvert.SerializeObject(report, Formatting.Indented));
            TestContext.WriteLine(Path.GetFullPath(reportPath));
        }

        private static long MeasureResourceSelection(RuntimeTemporalCapturedComponent[] rows, RuntimeTemporalCapturedObject[] definitions, IReadOnlyList<RuntimeTemporalCapturedComponent>[] output, bool range)
        {
            var start = Stopwatch.GetTimestamp();
            if (range)
            {
                var selection = new RuntimeTemporalFrameResourceSelection(rows, definitions.Length);
                for (var i = 0; i < definitions.Length; i++)
                {
                    output[i] = selection.Select(definitions[i]);
                }
            }
            else
            {
                for (var i = 0; i < definitions.Length; i++)
                {
                    output[i] = RuntimeTemporalFrameResourceComponents.Select(rows, definitions[i]);
                }
            }
            return Stopwatch.GetTimestamp() - start;
        }

        private static void ValidateResourceSelection(RuntimeTemporalCapturedObject[] definitions, IReadOnlyList<RuntimeTemporalCapturedComponent>[] reference, IReadOnlyList<RuntimeTemporalCapturedComponent>[] candidate, IReadOnlyList<RuntimeTemporalCapturedComponent> previousReference, IReadOnlyList<RuntimeTemporalCapturedComponent> previousCandidate, bool sorted)
        {
            var uniqueLists = new HashSet<object>();
            for (var i = 0; i < definitions.Length; i++)
            {
                if (reference[i].Count != 2 || candidate[i].Count != 2 || !uniqueLists.Add(reference[i]) || !uniqueLists.Add(candidate[i]))
                    Assert.Fail("Every selection must return its own complete list of two rows.");
                for (var row = 0; row < 2; row++)
                {
                    var expected = reference[i][row];
                    var actual = candidate[i][row];
                    if (!expected.Handle.Equals(actual.Handle) || !ReferenceEquals(expected.Values, actual.Values) || expected.Incarnation != actual.Incarnation || expected.Handle.ObjectId != definitions[i].Handle.ObjectId || expected.IsPresent != (sorted ? row == 0 : row == 1))
                        Assert.Fail("Range/fallback selection changed a handle, snapshot reference, incarnation, owner or absent-row order.");
                }
            }
            if (ReferenceEquals(previousReference, reference[0]) || ReferenceEquals(previousCandidate, candidate[0]))
                Assert.Fail("Repeated selections must return independent lists.");
        }

        private RuntimeTemporalState CreateState(bool whole, bool mixed = false)
        {
            CreateHistory(mixed, 3);
            if (whole)
                Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _object));
            else
                Success(_history.TryBindLifecycle(_store, _live.InstanceId, _lifecycle, out _object));
            return InitializeAndSeed();
        }

        private void CreateHistory(bool mixed, int capacity)
        {
            _live = _store.Create();
            _live.AddOrReplaceById(_typeId, Value(10));
            if (mixed)
                _live.AddOrReplaceById(_unselectedType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(50) });
            _store.FlushToQuiescence();
            _budget = new RuntimeTemporalHistoryBudget(2_000_000, 128);
            _history = Own(new RuntimeTemporalHistory(_registry, _budget, capacity, 16, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC))));
            Success(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, _live.InstanceId, out _component));
        }

        private RuntimeTemporalState InitializeAndSeed()
        {
            Success(_history.CaptureCompleted(7, out var capture));
            Success(_history.TryRead(capture, out _initial));
            Own(_initial);
            Success(_history.TryCreateState(capture, out var state));
            Own(state);
            Success(state.BeginConfirmed(default, 8, Dependencies(8), out var workspace));
            Own(workspace);
            Success(workspace.RestoreStructure(_initial));
            Success(workspace.CommitConfirmed(out _));
            return state;
        }

        private RuntimeTemporalCandidate Predict(RuntimeTemporalState state, Action<RuntimeTemporalWorkspace> edit)
        {
            Success(state.BeginPrediction(state.Confirmed, 13, out var workspace));
            Own(workspace);
            edit(workspace);
            Success(workspace.Seal(out var candidate));
            return Own(candidate);
        }

        private RuntimeTemporalPublication Prepare(RuntimeTemporalState state, RuntimeTemporalCandidate candidate)
        {
            Success(state.PreparePublication(candidate, Context(), out var plan));
            return Own(plan);
        }

        private RuntimeTemporalStoreRevision[] Dependencies(ulong revision) => new[] { new RuntimeTemporalStoreRevision(_store, revision) };
        private RuntimePatchCodecContext Context() => RuntimePersistentPatchCodecContext.ForActiveRealm(_store.Realm);
        private static RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { 3, 5 }, Indices = new[] { 7, 11 }, Nested = new RuntimeSnapshotNestedValue { Entries = new List<int> { 13 } } };
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));

        private T Own<T>(T value) where T : IDisposable
        {
            _owned.Add(value);
            return value;
        }
    }

    public class RuntimeTemporalStructureOwnerProbe : RuntimeTemporalLifecycleOwner
    {
        public int ActiveLeases;
        public int PrepareCalls;
        public int ApplyCalls;
        public int UndoCalls;
        public int CompleteCalls;
        public int PreparedDisposals;
        public int NativeBalance;
        public int UndoFailures;
        public int RetainCalls;
        public int FailRetainAt;
        public bool FailPrepare;
        public bool FailApply;
        public bool ReuseComponent;
        public Action OnApply;
        public Action<RuntimeTemporalCapturedObject, IReadOnlyList<RuntimeTemporalCapturedComponent>> OnRetain;

        public override RuntimeTemporalResourceLease Retain(RuntimeTemporalCapturedObject definition, IReadOnlyList<RuntimeTemporalCapturedComponent> selectedComponents)
        {
            RetainCalls++;
            if (FailRetainAt != 0 && RetainCalls == FailRetainAt)
                throw new InvalidOperationException("Intentional temporal resource retention failure.");
            OnRetain?.Invoke(definition, selectedComponents);
            ActiveLeases++;
            return new RuntimeTemporalStructureResourceProbe(this);
        }

        public override RuntimeTemporalPreparedLifecycle Prepare(RuntimeTemporalLifecycleRequest request)
        {
            PrepareCalls++;
            if (FailPrepare)
                throw new InvalidOperationException("Intentional temporal lifecycle preparation failure.");
            return new RuntimeTemporalStructurePreparedProbe(this, request);
        }
    }

    public class RuntimeTemporalStructureResourceProbe : RuntimeTemporalResourceLease
    {
        private RuntimeTemporalStructureOwnerProbe _owner;
        public override long EstimatedBytes => 64;
        public RuntimeTemporalStructureResourceProbe(RuntimeTemporalStructureOwnerProbe owner) => _owner = owner;

        public override void Dispose()
        {
            if (_owner == null)
                return;
            _owner.ActiveLeases--;
            _owner = null;
        }
    }

    public class RuntimeTemporalStructurePreparedProbe : RuntimeTemporalPreparedLifecycle
    {
        private readonly RuntimeTemporalStructureOwnerProbe _owner;
        private readonly Dictionary<uint, GameRuntimeComponent> _components = new();
        private readonly GameRuntimeObject _target;
        private bool _applied;
        private bool _disposed;
        public override GameRuntimeObject TargetObject => _target;
        public override long EstimatedBytes => 128;

        public RuntimeTemporalStructurePreparedProbe(RuntimeTemporalStructureOwnerProbe owner, RuntimeTemporalLifecycleRequest request)
        {
            _owner = owner;
            var surviving = request.Before.IsPresent && request.After.IsPresent && request.Before.Incarnation == request.After.Incarnation;
            if (request.After.IsPresent)
                _target = surviving ? request.CurrentObject : Materialize(request);
            for (var i = 0; i < request.ComponentCount; i++)
            {
                var before = request.BeforeComponent(i);
                var after = request.AfterComponent(i);
                GameRuntimeComponent value = null;
                if (after.IsPresent)
                    value = before.IsPresent && (owner.ReuseComponent || surviving && before.Incarnation == after.Incarnation) ? request.CurrentObject.GetById(after.Handle.ComponentTypeId) : after.Values.Copy();
                _components.Add(after.Handle.ComponentTypeId, value);
                if (!surviving && value != null)
                    _target.AddOrReplaceById(after.Handle.ComponentTypeId, value);
            }
        }

        public override GameRuntimeComponent Component(uint typeId) => _components.TryGetValue(typeId, out var value) ? value : null;

        public override void Apply()
        {
            _owner.ApplyCalls++;
            _applied = true;
            _owner.NativeBalance++;
            _owner.OnApply?.Invoke();
            if (_owner.FailApply)
                throw new InvalidOperationException("Intentional temporal lifecycle apply failure after native mutation.");
        }

        public override void Undo()
        {
            _owner.UndoCalls++;
            if (_owner.UndoFailures > 0)
            {
                _owner.UndoFailures--;
                throw new InvalidOperationException("Intentional temporal lifecycle undo failure.");
            }
            if (_applied)
            {
                _owner.NativeBalance--;
                _applied = false;
            }
        }

        public override void Complete() => _owner.CompleteCalls++;

        public override void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _owner.PreparedDisposals++;
        }

        private static GameRuntimeObject Materialize(RuntimeTemporalLifecycleRequest request)
        {
            var definition = request.After;
            var value = new GameRuntimeObject { InstanceId = request.ObjectId, StoreId = request.Store.Id, Realm = request.Store.Realm, Key = definition.Key, AssetGUID = definition.AssetGUID, SourceAssetKey = definition.SourceAssetKey };
            value.SetGuidRequired(definition.Guid);
            if (definition.Origin.InstanceGuid.isValid && definition.Origin.Asset.AssetGuid.isValid)
                value.SetOrigin(definition.Origin);
            if (definition.AssetIdentity.IsValid)
                value.SetRuntimeGameAssetIdentity(definition.AssetIdentity);
            return value;
        }
    }
}
