using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalPublicationTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _registry;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeStore _firstStore;
        private RuntimeStore _secondStore;
        private GameRuntimeObject _firstObject;
        private GameRuntimeObject _secondObject;
        private RuntimeTemporalComponentHandle _first;
        private RuntimeTemporalComponentHandle _second;
        private uint _unselectedType;
        private RuntimeSessionTestScope _session;
        private GameObject _ownedCoroutineParent;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            _unselectedType = _registry.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeTemporalPublicationTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _session = new RuntimeSessionTestScope(label: nameof(RuntimeTemporalPublicationTests), preserveInstalledRuntimeTypes: true);
            _firstStore = _session.Session.Stores.GetOrAddRuntimeStore("publication-first");
            _secondStore = _session.Session.Stores.GetOrAddRuntimeStore("publication-second");
        }

        [TearDown]
        public void TearDown()
        {
            for (var index = _owned.Count - 1; index >= 0; index--)
            {
                _owned[index].Dispose();
            }
            _owned.Clear();
            _session?.Dispose();
            _session = null;
            if (_ownedCoroutineParent != null)
                Object.DestroyImmediate(_ownedCoroutineParent);
            _ownedCoroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void AllStoreCallbacksObserveWholeCohortAndBusyGuardWithCommittedHead()
        {
            var state = CreateState();
            var baseline = Seed(state);
            var oldHead = state.Head;
            var firstComponent = Component(_firstObject);
            var secondComponent = Component(_secondObject);
            var firstLifecycle = firstComponent.LifecycleCalls;
            var secondLifecycle = secondComponent.LifecycleCalls;
            var firstCallback = firstComponent.Callback;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var candidate = Candidate(state, 111, 222);
            var operation = state.OperationId;
            var callbacks = 0;
            var committed = 0;
            Action check = () =>
            {
                callbacks++;
                AssertLive(111, 222);
                Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Publishing));
                Assert.That(state.Head.Version, Is.EqualTo(oldHead.Version + 1));
                Assert.That(state.Head.Anchor, Is.EqualTo(baseline));
                Assert.That(state.Head.Boundary, Is.EqualTo(candidate.Boundary));
                Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 1));
                Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish + 1));
                Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
                Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
                Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _unselectedType), Is.EqualTo(RuntimeStoreWriteResult.Success));
                Assert.That(state.BeginPrediction(baseline, 99, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(state.BeginConfirmed(baseline, 99, Dependencies(11), out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(state.OperationId, Is.EqualTo(operation));
                Assert.Throws<RuntimeStoreWriteBusyException>(() => _firstStore.SetDirty(_firstObject.InstanceId, _first.ComponentTypeId));
                Assert.Throws<RuntimeStoreWriteBusyException>(() => _secondStore.TakeRW(_secondObject.InstanceId));
            };
            _firstStore.ComponentChanges += _ => check();
            _firstStore.DirtyPublishCompleted += _ => check();
            _secondStore.ComponentChanges += _ => check();
            _secondStore.DirtyPublishCompleted += _ => check();
            state.PublicationCompleted += _ => check();
            _firstStore.CommittedBatch += _ => committed++;
            _secondStore.CommittedBatch += _ => committed++;
            var plan = Prepare(state, candidate);
            operation = state.OperationId;

            AssertSuccess(plan.Commit());

            Assert.That(callbacks, Is.EqualTo(5));
            Assert.That(committed, Is.Zero);
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(Component(_firstObject), Is.SameAs(firstComponent));
            Assert.That(Component(_secondObject), Is.SameAs(secondComponent));
            Assert.That(firstComponent.LifecycleCalls, Is.EqualTo(firstLifecycle));
            Assert.That(secondComponent.LifecycleCalls, Is.EqualTo(secondLifecycle));
            Assert.That(firstComponent.Callback, Is.SameAs(firstCallback));
            Assert.That(firstComponent.RuntimeStamp, Is.EqualTo(31));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 1));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish + 1));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
            Assert.That(_secondStore.FlushToQuiescence(), Is.Zero);
        }

        [Test]
        public void NoOpAdvancesHeadAndBoundaryWithoutFalseComponentDirtyOrStoreRevision()
        {
            var state = CreateState();
            var baseline = Seed(state);
            var old = state.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var componentEvents = 0;
            var dirtyEvents = 0;
            var boundaries = 0;
            _firstStore.ComponentChanges += _ => componentEvents++;
            _secondStore.ComponentChanges += _ => componentEvents++;
            _firstStore.DirtyPublishCompleted += _ => dirtyEvents++;
            _secondStore.DirtyPublishCompleted += _ => dirtyEvents++;
            state.PublicationCompleted += _ => boundaries++;

            AssertSuccess(Prepare(state, Candidate(state, 10, 20, 77)).Commit());

            Assert.That(state.Head.Version, Is.EqualTo(old.Version + 1));
            Assert.That(state.Head.Boundary, Is.EqualTo(77));
            Assert.That(state.Head.Anchor, Is.EqualTo(baseline));
            Assert.That(boundaries, Is.EqualTo(1));
            Assert.That(componentEvents, Is.Zero);
            Assert.That(dirtyEvents, Is.Zero);
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
        }

        [Test]
        public void OnlyChangedStoreReceivesLocalDirtyPublication()
        {
            var state = CreateState();
            Seed(state);
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var firstEvents = 0;
            var secondEvents = 0;
            _firstStore.ComponentChanges += _ => firstEvents++;
            _secondStore.ComponentChanges += _ => secondEvents++;

            AssertSuccess(Prepare(state, Candidate(state, 111, 20)).Commit());

            Assert.That(firstEvents, Is.EqualTo(1));
            Assert.That(secondEvents, Is.Zero);
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 1));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            AssertLive(111, 20);
        }

        [Test]
        public void SparsePublicationDoesNotCloneUntouchedSharedSnapshotOrSkipCriticalParticipant()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            AssertSuccess(state.BeginConfirmed(default, 8, Dependencies(10), out var ingest));
            Own(ingest);
            AssertSuccess(ingest.Set(_first, Value(10)));
            AssertSuccess(ingest.Set(_second, Value(20)));
            AssertSuccess(ingest.CommitConfirmed(out var baseline));
            // Publishing the untouched confirmed frame makes its snapshots the head's shared source.
            AssertSuccess(state.BeginPrediction(baseline, 9, out var noOp));
            Own(noOp);
            AssertSuccess(noOp.Seal(out var initialCandidate));
            Own(initialCandidate);
            AssertSuccess(Prepare(state, initialCandidate).Commit());
            var head = state.Head;
            var secondComponent = Component(_secondObject);
            var secondNumbers = secondComponent.Numbers;
            var secondEntries = secondComponent.Nested.Entries;
            var secondCallback = secondComponent.Callback;
            var secondLifecycle = secondComponent.LifecycleCalls;
            secondComponent.RuntimeStamp = 811;
            secondComponent.Nested.RuntimeCache = 812;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            AssertSuccess(state.BeginPrediction(baseline, 10, out var prediction));
            Own(prediction);
            AssertSuccess(prediction.Set(_first, Value(111)));
            AssertSuccess(prediction.Seal(out var candidate));
            Own(candidate);
            var clonedValues = new List<int>();
            var installed = new List<RuntimeSnapshotFixture_GRC>();
            var participantCalls = 0;
            probe.TransformClone = clone =>
            {
                clonedValues.Add(clone.Count);
                if (clone.Count == 20)
                    throw new InvalidOperationException("An untouched shared snapshot must not be cloned during sparse publication.");
            };
            probe.BeforeInstall = (target, prepared) => installed.Add(target);

            AssertSuccess(Prepare(state, candidate).Commit(() =>
            {
                participantCalls++;
                AssertLive(111, 20);
                return RuntimeTemporalHistoryResult.Success;
            }));
            probe.TransformClone = null;

            Assert.That(clonedValues, Is.Not.Empty);
            Assert.That(clonedValues.Contains(20), Is.False);
            Assert.That(installed, Is.EqualTo(new[] { Component(_firstObject) }));
            Assert.That(participantCalls, Is.EqualTo(1));
            Assert.That(state.Head.Version, Is.EqualTo(head.Version + 1));
            Assert.That(state.Head.Anchor, Is.EqualTo(baseline));
            Assert.That(Component(_secondObject), Is.SameAs(secondComponent));
            Assert.That(secondComponent.Numbers, Is.SameAs(secondNumbers));
            Assert.That(secondComponent.Nested.Entries, Is.SameAs(secondEntries));
            Assert.That(secondComponent.Callback, Is.SameAs(secondCallback));
            Assert.That(secondComponent.LifecycleCalls, Is.EqualTo(secondLifecycle));
            Assert.That(secondComponent.RuntimeStamp, Is.EqualTo(811));
            Assert.That(secondComponent.Nested.RuntimeCache, Is.EqualTo(812));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 1));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            AssertLive(111, 20);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingUnselectedDirtySurvivesPublicationSuccessOrAbort(bool abort)
        {
            var state = CreateState();
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            ChangeUnselected(_firstStore, _firstObject, 90);
            var revision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var head = state.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var authoritative = new List<uint>();
            _firstStore.CommittedBatch += batch =>
            {
                foreach (var change in batch.ComponentChanges)
                {
                    authoritative.Add(change.Dirty.CompTypeId);
                }
            };
            var plan = Prepare(state, candidate);

            var result = plan.Commit(() =>
            {
                ChangeUnselected(_secondStore, _secondObject, 91);
                return abort ? RuntimeTemporalHistoryResult.IncompleteState : RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.EqualTo(abort ? RuntimeTemporalHistoryResult.IncompleteState : RuntimeTemporalHistoryResult.Success));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(revision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            Assert.That(_secondObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_first.ComponentTypeId), Is.False);
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
            Assert.That(authoritative, Is.Empty);
            if (abort)
            {
                Assert.That(state.Head, Is.EqualTo(head));
                Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
                AssertLive(10, 20);
            }
            else
                AssertLive(111, 222);
            Assert.That(_firstStore.FlushToQuiescence(), Is.GreaterThan(0));
            Assert.That(authoritative, Is.EqualTo(new[] { _unselectedType }));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(revision + 1));
            Assert.That(_firstObject.ComponentsChanges, Is.Empty);
            Assert.That(_secondStore.FlushToQuiescence(), Is.GreaterThan(0));
            Assert.That(Unselected(_secondObject).Value.Number, Is.EqualTo(91));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision + 1));
        }

        [Test]
        public void ObserverUnselectedWritesArePreservedForTheirNextOrdinaryFlush()
        {
            var state = CreateState();
            Seed(state);
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var observerCalls = 0;
            Action<NativeArray<ObjectComponentDirty>> observer = _ =>
            {
                observerCalls++;
                AssertLive(111, 222);
                ChangeUnselected(_firstStore, _firstObject, 91);
                ChangeUnselected(_secondStore, _secondObject, 92);
            };
            _firstStore.ComponentChanges += observer;

            AssertSuccess(Prepare(state, Candidate(state, 111, 222)).Commit());
            _firstStore.ComponentChanges -= observer;

            Assert.That(observerCalls, Is.EqualTo(1));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            Assert.That(_secondObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstStore.FlushToQuiescence(), Is.GreaterThan(0));
            Assert.That(_secondStore.FlushToQuiescence(), Is.GreaterThan(0));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision + 1));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision + 1));
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(91));
            Assert.That(Unselected(_secondObject).Value.Number, Is.EqualTo(92));
            AssertSuccess(state.BeginPrediction(state.Confirmed, 10, out var next));
            Own(next);
        }

        [Test]
        public void UnselectedOrdinaryFlushDoesNotInvalidateExistingCandidate()
        {
            var state = CreateState();
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            var before = state.Head;
            ChangeUnselected(_firstStore, _firstObject, 90);
            _firstStore.FlushToQuiescence();

            AssertSuccess(Prepare(state, candidate).Commit());

            Assert.That(state.Head.Version, Is.EqualTo(before.Version + 1));
            AssertLive(111, 222);
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisjointOwnerCannotPublishFromCommittedComponentObserver(bool preparedBefore)
        {
            var state = CreateState();
            Seed(state);
            var otherObject = CreateObject(_firstStore, 40);
            var history = Own(new RuntimeTemporalHistory(_registry, _budget, 4, 8, new RuntimeTemporalStoreSelection(_firstStore, typeof(RuntimeSnapshotFixture_GRC))));
            AssertSuccess(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, otherObject.InstanceId, out var handle));
            AssertSuccess(history.CaptureCompleted(7, out var captured));
            AssertSuccess(history.TryCreateState(captured, out var otherState));
            Own(otherState);
            AssertSuccess(otherState.BeginConfirmed(default, 8, new[] { new RuntimeTemporalStoreRevision(_firstStore, 10) }, out var confirmed));
            Own(confirmed);
            AssertSuccess(confirmed.Set(handle, Value(40)));
            AssertSuccess(confirmed.CommitConfirmed(out _));
            var otherCandidate = SupportedCandidate(otherState, handle, 90);
            RuntimeTemporalPublication otherPlan = preparedBefore ? Prepare(otherState, otherCandidate) : null;
            var head = state.Head;
            var otherHead = otherState.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var componentTypes = new List<uint>();
            var componentObjects = new List<long>();
            var versions = new List<ulong>();
            var statuses = new List<RuntimeTemporalStateStatus>();
            var firstWrites = new List<RuntimeStoreWriteResult>();
            var secondWrites = new List<RuntimeStoreWriteResult>();
            var nestedCalls = 0;
            var nestedParticipants = 0;
            var otherCompleted = 0;
            RuntimeTemporalHistoryResult? nestedPreparation = null;
            RuntimeTemporalHistoryResult? nestedCommit = null;
            Action observeGuard = () =>
            {
                statuses.Add(state.Status);
                firstWrites.Add(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId));
                secondWrites.Add(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId));
            };
            _firstStore.ComponentChanges += changes =>
            {
                foreach (var change in changes)
                {
                    componentTypes.Add(change.Dirty.CompTypeId);
                    componentObjects.Add(change.Id);
                    if (change.Id != _firstObject.InstanceId || change.Dirty.CompTypeId != _first.ComponentTypeId)
                        continue;
                    nestedCalls++;
                    if (!preparedBefore)
                    {
                        nestedPreparation = otherState.PreparePublication(otherCandidate, Context(), out otherPlan);
                        if (otherPlan != null)
                            Own(otherPlan);
                    }
                    if (otherPlan != null)
                    {
                        nestedCommit = otherPlan.Commit(() =>
                        {
                            nestedParticipants++;
                            return RuntimeTemporalHistoryResult.Success;
                        });
                    }
                    observeGuard();
                }
            };
            _firstStore.DirtyPublishCompleted += publish =>
            {
                versions.Add(publish.Version);
                if (publish.Version == firstPublish + 1)
                    observeGuard();
            };
            _secondStore.ComponentChanges += _ => observeGuard();
            _secondStore.DirtyPublishCompleted += _ => observeGuard();
            state.PublicationCompleted += _ => observeGuard();
            otherState.PublicationCompleted += _ => otherCompleted++;

            AssertSuccess(Prepare(state, Candidate(state, 111, 222)).Commit());

            Assert.That(nestedCalls, Is.EqualTo(1));
            Assert.That(nestedParticipants, Is.Zero);
            Assert.That(otherCompleted, Is.Zero);
            Assert.That(componentTypes, Is.EqualTo(new[] { _first.ComponentTypeId }));
            Assert.That(componentObjects, Is.EqualTo(new[] { _firstObject.InstanceId }));
            Assert.That(versions, Is.EqualTo(new[] { firstPublish + 1 }));
            Assert.That(statuses, Has.Count.EqualTo(5));
            Assert.That(statuses, Is.All.EqualTo(RuntimeTemporalStateStatus.Publishing));
            Assert.That(firstWrites, Is.All.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(secondWrites, Is.All.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(state.Head.Version, Is.EqualTo(head.Version + 1));
            Assert.That(otherState.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(otherState.Head, Is.EqualTo(otherHead));
            Assert.That(Component(otherObject).Count, Is.EqualTo(40));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 1));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish + 1));
            AssertLive(111, 222);
            if (preparedBefore)
            {
                Assert.That(nestedPreparation, Is.Null);
                Assert.That(nestedCommit, Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(otherPlan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
                Assert.That(otherCandidate.IsReleased, Is.True);
                otherCandidate = SupportedCandidate(otherState, handle, 90);
            }
            else
            {
                Assert.That(nestedPreparation, Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(nestedCommit, Is.Null);
                Assert.That(otherPlan, Is.Null);
                Assert.That(otherCandidate.IsReleased, Is.False);
            }

            AssertSuccess(Prepare(otherState, otherCandidate).Commit());

            Assert.That(otherState.Head.Version, Is.EqualTo(otherHead.Version + 1));
            Assert.That(otherCompleted, Is.EqualTo(1));
            Assert.That(Component(otherObject).Count, Is.EqualTo(90));
            Assert.That(componentTypes, Is.EqualTo(new[] { _first.ComponentTypeId, handle.ComponentTypeId }));
            Assert.That(componentObjects, Is.EqualTo(new[] { _firstObject.InstanceId, otherObject.InstanceId }));
            Assert.That(versions, Is.EqualTo(new[] { firstPublish + 1, firstPublish + 2 }));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish + 2));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish + 1));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_firstStore.TryAdmitWrite(otherObject.InstanceId, handle.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
            Assert.That(_secondStore.FlushToQuiescence(), Is.Zero);
            Assert.That(nestedCalls, Is.EqualTo(1));
            AssertLive(111, 222);
        }

        [Test]
        public void PreexistingSelectedDirtyRequiresOwnerFlushBeforePublicationRetry()
        {
            var state = CreateState(pendingSelectedBeforeCapture: true);
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            var operation = state.OperationId;
            var before = _budget.RetainedBytes;

            Assert.That(state.PreparePublication(candidate, Context(), out var blocked), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));

            Assert.That(blocked, Is.Null);
            Assert.That(state.OperationId, Is.EqualTo(operation));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            AssertLive(10, 20);
            Assert.That(_firstStore.FlushToQuiescence(), Is.GreaterThan(0));
            AssertSuccess(Prepare(state, candidate).Commit());
            AssertLive(111, 222);
        }

        [Test]
        public void CriticalParticipantRefusalRollsBackAllValuesWithoutPublishingOrLosingConfirmed()
        {
            var state = CreateState();
            var baseline = Seed(state);
            var confirmed = ReadConfirmed(state);
            var head = state.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var notifications = 0;
            _firstStore.ComponentChanges += _ => notifications++;
            _secondStore.ComponentChanges += _ => notifications++;
            state.PublicationCompleted += _ => notifications++;
            var participantCalls = 0;
            var plan = Prepare(state, Candidate(state, 111, 222));

            var result = plan.Commit(() =>
            {
                participantCalls++;
                AssertLive(111, 222);
                Assert.That(state.Head, Is.EqualTo(head));
                Assert.That(notifications, Is.Zero);
                Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
                return RuntimeTemporalHistoryResult.IncompleteState;
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(participantCalls, Is.EqualTo(1));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(notifications, Is.Zero);
            AssertLive(10, 20);
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
        }

        [Test]
        public void CriticalParticipantExceptionIsReportedAfterSuccessfulRollback()
        {
            var state = CreateState();
            Seed(state);
            var head = state.Head;
            var failure = new InvalidOperationException("Injected critical participant failure.");
            var plan = Prepare(state, Candidate(state, 111, 222));

            var result = plan.Commit(() => throw failure);

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(state.LastFailure, Is.SameAs(failure));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(state.Head, Is.EqualTo(head));
            AssertLive(10, 20);
        }

        [Test]
        public void PartialInstallerThrowRestoresFailedBindingAndEarlierInstalledBindings()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var head = state.Head;
            var failure = new InvalidOperationException("Injected partial schema install failure.");
            var attempts = new List<int>();
            probe.BeforeInstall = (target, prepared) =>
            {
                attempts.Add(prepared.Count);
                if (prepared.Count == 222)
                {
                    target.Count = -1;
                    target.Numbers[0] = -2;
                    throw failure;
                }
            };
            var plan = Prepare(state, Candidate(state, 111, 222));

            var result = plan.Commit();

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(state.LastFailure, Is.SameAs(failure));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(attempts, Does.Contain(111));
            Assert.That(attempts, Does.Contain(222));
            Assert.That(attempts, Does.Contain(10));
            Assert.That(attempts, Does.Contain(20));
            AssertLive(10, 20);
            Assert.That(Component(_firstObject).Numbers[0], Is.EqualTo(5));
            Assert.That(Component(_secondObject).Numbers[0], Is.EqualTo(5));
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
            Assert.That(_secondStore.FlushToQuiescence(), Is.Zero);
        }

        [Test]
        public void PersistentRollbackFailureKeepsGateAndConfirmedUntilExplicitHeadRecovery()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            var baseline = Seed(state);
            var confirmed = ReadConfirmed(state);
            var head = state.Head;
            var notifications = 0;
            state.PublicationCompleted += _ => notifications++;
            probe.BeforeInstall = (target, prepared) =>
            {
                if (prepared.Count == 222)
                {
                    target.Count = -1;
                    throw new InvalidOperationException("Injected install failure before failed rollback.");
                }
                if (prepared.Count == 10 || prepared.Count == 20)
                    throw new InvalidOperationException("Injected persistent rollback failure.");
            };
            var plan = Prepare(state, Candidate(state, 111, 222));

            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.RecoveryFailed));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Assert.That(state.LastFailure, Is.Not.Null);
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(notifications, Is.Zero);
            ChangeUnselected(_firstStore, _firstObject, 90);
            var failedBytes = _budget.RetainedBytes;
            var failedReaders = _budget.ActiveReadLeases;
            var failedFirst = Component(_firstObject).Count;
            var failedSecond = Component(_secondObject).Count;

            Assert.That(state.Recover(Context()), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));

            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Assert.That(state.LastFailure, Is.Not.Null);
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(failedBytes));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(failedReaders));
            Assert.That(notifications, Is.Zero);
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_second).Count, Is.EqualTo(200));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            AssertLive(failedFirst, failedSecond);
            probe.BeforeInstall = null;
            var partialFirst = Component(_firstObject).Count;
            var partialSecond = Component(_secondObject).Count;
            var recoveryOperation = state.OperationId;
            using (_firstStore.BeginStructuralMutation())
            {
                Assert.That(state.Recover(Context()), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(state.OperationId, Is.EqualTo(recoveryOperation));
                Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
                Assert.That(state.Head, Is.EqualTo(head));
                Assert.That(state.Confirmed, Is.EqualTo(baseline));
                AssertLive(partialFirst, partialSecond);
                Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            }

            AssertSuccess(state.Recover(Context()));

            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(notifications, Is.Zero);
            AssertLive(10, 20);
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            _firstStore.FlushToQuiescence();
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
            AssertSuccess(Prepare(state, Candidate(state, 333, 444)).Commit());
            Assert.That(state.Head.Version, Is.EqualTo(head.Version + 1));
            AssertLive(333, 444);
        }

        [Test]
        public void DisposingFailedOwnerCannotReattachResetOrUnregisterAwayPoisonBeforeStoreRetirement()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            AssertSuccess(_history.CaptureCompleted(8, out var captured));
            var confirmed = ReadConfirmed(state);
            var first = _first;
            var second = _second;
            var original = _firstStore;
            var generation = original.StoreGeneration;
            probe.BeforeInstall = (target, prepared) =>
            {
                if (prepared.Count == 222)
                {
                    target.Count = -1;
                    throw new InvalidOperationException("Injected installation failure before owner disposal.");
                }
                if (prepared.Count == 10 || prepared.Count == 20)
                    throw new InvalidOperationException("Injected undo failure before owner disposal.");
            };
            var plan = Prepare(state, Candidate(state, 111, 222));
            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));

            state.Dispose();

            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(_history.TryCreateState(captured, out var replacementState), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Assert.That(replacementState, Is.Null);
            Assert.That(_history.CaptureCompleted(10, out _), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Assert.That(original.TryAdmitWrite(first.ObjectId, first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            _history.Reset();
            Assert.That(original.TryAdmitWrite(first.ObjectId, first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(_history.CaptureCompleted(11, out _), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            _history.Dispose();
            Assert.That(original.TryAdmitWrite(first.ObjectId, first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(_secondStore.TryAdmitWrite(second.ObjectId, second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(first).Count, Is.EqualTo(100));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(second).Count, Is.EqualTo(200));

            var stores = original.Registry;
            _firstStore = stores.SetRuntimeStore(stores.CreateDetachedStore(original.Id, original.Realm));
            _firstObject = CreateObject(_firstStore, 900);

            Assert.That(original.Retired, Is.True);
            Assert.That(_firstStore.StoreGeneration, Is.GreaterThan(generation));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(Component(_firstObject).Count, Is.EqualTo(900));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(first).Count, Is.EqualTo(100));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(second).Count, Is.EqualTo(200));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(1));
            confirmed.Dispose();
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void UnusedPlanAndCandidateReleasePreparedStorageWithoutPublishing()
        {
            var state = CreateState();
            Seed(state);
            var before = _budget.RetainedBytes;
            var head = state.Head;
            var candidate = Candidate(state, 111, 222);
            var plan = Prepare(state, candidate);

            plan.Dispose();
            candidate.Dispose();
            plan.Dispose();

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Released));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            AssertLive(10, 20);
        }

        [Test]
        public void PreparationBudgetFailureLeavesCandidateAvailableForRetry()
        {
            var state = CreateState();
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            var before = _budget.RetainedBytes;
            var reserved = _budget.MaxRetainedBytes - before;
            Assert.That(_budget.TryReserve(reserved), Is.True);
            RuntimeTemporalPublication plan;
            RuntimeTemporalHistoryResult result;
            try
            {
                result = state.PreparePublication(candidate, Context(), out plan);
            }
            finally
            {
                _budget.Release(reserved);
            }

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(plan, Is.Null);
            Assert.That(candidate.IsReleased, Is.False);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            AssertLive(10, 20);
            AssertSuccess(Prepare(state, candidate).Commit());
            AssertLive(111, 222);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LatePreparationFailureReleasesEarlierPreparedBindingAndPreservesCandidateForRetry(bool budgetFailure)
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            var baseline = Seed(state);
            var confirmed = ReadConfirmed(state);
            var candidate = Candidate(state, 111, 222);
            ChangeUnselected(_firstStore, _firstObject, 90);
            var head = state.Head;
            var bytes = _budget.RetainedBytes;
            var readers = _budget.ActiveReadLeases;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var failure = new InvalidOperationException("Injected late publication preparation clone failure.");
            var clones = new List<int>();
            var installs = 0;
            var notifications = 0;
            _firstStore.ComponentChanges += _ => notifications++;
            _secondStore.ComponentChanges += _ => notifications++;
            state.PublicationCompleted += _ => notifications++;
            probe.BeforeInstall = (target, prepared) => installs++;
            probe.TransformClone = clone =>
            {
                clones.Add(clone.Count);
                if (clone.Count != 20)
                    return;
                if (budgetFailure)
                    clone.Numbers = new List<int>(new int[checked((int)_budget.MaxRetainedBytes)]);
                else
                    throw failure;
            };

            var result = state.PreparePublication(candidate, Context(), out var plan);
            probe.TransformClone = null;

            Assert.That(result, Is.EqualTo(budgetFailure ? RuntimeTemporalHistoryResult.BudgetExceeded : RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(plan, Is.Null);
            Assert.That(clones, Is.EqualTo(new[] { 10, 111, 111, 10, 20 }));
            if (budgetFailure)
                Assert.That(state.LastFailure, Is.Null);
            else
                Assert.That(state.LastFailure, Is.SameAs(failure));
            Assert.That(installs, Is.Zero);
            Assert.That(notifications, Is.Zero);
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(candidate.IsReleased, Is.False);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(readers));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_first.ComponentTypeId), Is.False);
            Assert.That(_secondObject.ComponentsChanges.ContainsKey(_second.ComponentTypeId), Is.False);
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_second).Count, Is.EqualTo(200));
            AssertLive(10, 20);

            AssertSuccess(Prepare(state, candidate).Commit());

            Assert.That(state.Head.Version, Is.EqualTo(head.Version + 1));
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(_firstObject.ComponentsChanges.ContainsKey(_unselectedType), Is.True);
            AssertLive(111, 222);
            Assert.That(_firstStore.FlushToQuiescence(), Is.GreaterThan(0));
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
        }

        [Test]
        public void ObserverExceptionCannotUndoCommitOrLeaveWriteGuardClosed()
        {
            var state = CreateState();
            Seed(state);
            var old = state.Head;
            var secondCallbacks = 0;
            var boundaries = 0;
            Action<NativeArray<ObjectComponentDirty>> failing = _ => throw new InvalidOperationException("Injected publication observer failure.");
            _firstStore.ComponentChanges += failing;
            _secondStore.ComponentChanges += _ =>
            {
                secondCallbacks++;
                AssertLive(111, 222);
            };
            state.PublicationCompleted += _ => boundaries++;
            LogAssert.Expect(LogType.Exception, new Regex("Injected publication observer failure"));
            var plan = Prepare(state, Candidate(state, 111, 222));

            AssertSuccess(plan.Commit());
            _firstStore.ComponentChanges -= failing;

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(state.Head.Version, Is.EqualTo(old.Version + 1));
            Assert.That(secondCallbacks, Is.EqualTo(1));
            Assert.That(boundaries, Is.EqualTo(1));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            AssertLive(111, 222);
        }

        [Test]
        public void DisposeDuringCriticalAcknowledgementRollsBackBeforeClosingOwner()
        {
            var state = CreateState();
            Seed(state);
            var confirmed = ReadConfirmed(state);
            var plan = Prepare(state, Candidate(state, 111, 222));
            var notifications = 0;
            _firstStore.ComponentChanges += _ => notifications++;
            _secondStore.ComponentChanges += _ => notifications++;

            var result = plan.Commit(() =>
            {
                AssertLive(111, 222);
                state.Dispose();
                return RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(notifications, Is.Zero);
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            AssertLive(10, 20);
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
        }

        [Test]
        public void DisposeDuringPreparationReleasesPlanCandidateAndReadPinsWithoutLiveWrites()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            var head = state.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var clones = 0;
            var installs = 0;
            var notifications = 0;
            _firstStore.ComponentChanges += _ => notifications++;
            _secondStore.ComponentChanges += _ => notifications++;
            state.PublicationCompleted += _ => notifications++;
            probe.BeforeInstall = (target, prepared) => installs++;
            probe.BeforeClone = () =>
            {
                clones++;
                state.Dispose();
            };

            var result = state.PreparePublication(candidate, Context(), out var plan);
            probe.BeforeClone = null;

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(plan, Is.Null);
            Assert.That(clones, Is.EqualTo(1));
            Assert.That(installs, Is.Zero);
            Assert.That(notifications, Is.Zero);
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(candidate.IsReleased, Is.True);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            AssertLive(10, 20);
            _history.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void DisposeInsideInstallerDefersOwnerReleaseUntilAttemptedValueIsUndone()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var candidate = Candidate(state, 111, 222);
            var plan = Prepare(state, candidate);
            var head = state.Head;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var installs = 0;
            var participants = 0;
            var notifications = 0;
            var deferred = false;
            var undoStatus = RuntimeTemporalStateStatus.Ready;
            _firstStore.ComponentChanges += _ => notifications++;
            _secondStore.ComponentChanges += _ => notifications++;
            state.PublicationCompleted += _ => notifications++;
            probe.BeforeInstall = (target, prepared) =>
            {
                installs++;
                if (installs == 1)
                {
                    state.Dispose();
                    deferred = !state.IsDisposed && state.Status == RuntimeTemporalStateStatus.Publishing;
                }
                else
                    undoStatus = state.Status;
            };

            var result = plan.Commit(() =>
            {
                participants++;
                return RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(deferred, Is.True);
            Assert.That(installs, Is.EqualTo(2));
            Assert.That(undoStatus, Is.EqualTo(RuntimeTemporalStateStatus.Publishing));
            Assert.That(participants, Is.Zero);
            Assert.That(notifications, Is.Zero);
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(candidate.IsReleased, Is.True);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            AssertLive(10, 20);
            _history.Dispose();
            Assert.That(_budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void DisposeDuringNotificationsWaitsForAllCommittedCohortCallbacks()
        {
            var state = CreateState();
            Seed(state);
            var firstCallbacks = 0;
            var secondCallbacks = 0;
            var boundaries = 0;
            _firstStore.ComponentChanges += _ =>
            {
                firstCallbacks++;
                state.Dispose();
                Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            };
            _secondStore.ComponentChanges += _ =>
            {
                secondCallbacks++;
                AssertLive(111, 222);
                Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Busy));
            };
            state.PublicationCompleted += _ => boundaries++;
            var plan = Prepare(state, Candidate(state, 111, 222));

            AssertSuccess(plan.Commit());

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(firstCallbacks, Is.EqualTo(1));
            Assert.That(secondCallbacks, Is.EqualTo(1));
            Assert.That(boundaries, Is.EqualTo(1));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            AssertLive(111, 222);
        }

        [Test]
        public void OldPreparedPlanCannotApplyAfterSameStoreNumericLifetimeReappears()
        {
            var state = CreateState();
            Seed(state);
            var oldFirst = _first;
            var plan = Prepare(state, Candidate(state, 111, 222));
            var firstId = _firstStore.Id;
            var secondId = _secondStore.Id;
            _session.Session.Dispose();
            var replacementStores = _session.AddPeer(RuntimeExecutionRole.OfflineAuthoritative).Stores;
            _firstStore = replacementStores.GetOrAddRuntimeStore(firstId);
            _secondStore = replacementStores.GetOrAddRuntimeStore(secondId);
            var replacement = CreateState();

            Assert.That(_first.Epoch, Is.GreaterThan(oldFirst.Epoch));
            Assert.That(_first.StoreGeneration, Is.GreaterThan(oldFirst.StoreGeneration));
            Assert.That(plan.Commit(), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(replacement.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            AssertLive(10, 20);
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(Seed(replacement).IsValid, Is.True);
        }

        [Test]
        public void SlotReplacementInsideAcknowledgementCannotWriteTheReplacementIncarnation()
        {
            var state = CreateState();
            Seed(state);
            var head = state.Head;
            var confirmed = ReadConfirmed(state);
            var oldFirst = _first;
            var plan = Prepare(state, Candidate(state, 111, 222));

            var result = plan.Commit(() =>
            {
                var stores = _firstStore.Registry;
                var replacement = stores.SetRuntimeStore(stores.CreateDetachedStore(_firstStore.Id, _firstStore.Realm));
                _firstStore = replacement;
                _firstObject = CreateObject(replacement, 900);
                return RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Disposed));
            Assert.That(Component(_firstObject).Count, Is.EqualTo(900));
            Assert.That(_firstStore.StoreGeneration, Is.GreaterThan(oldFirst.StoreGeneration));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(oldFirst).Count, Is.EqualTo(100));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, oldFirst.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
        }

        [Test]
        public void CommittedPlanCannotRepeatOrReleaseAReplacementPublication()
        {
            var state = CreateState();
            Seed(state);
            var initial = state.Head;
            var boundaries = 0;
            state.PublicationCompleted += _ => boundaries++;
            var old = Prepare(state, Candidate(state, 111, 222));
            AssertSuccess(old.Commit());
            Assert.That(old.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            var current = Prepare(state, Candidate(state, 333, 444));

            old.Dispose();
            Assert.That(old.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            AssertSuccess(current.Commit());

            Assert.That(boundaries, Is.EqualTo(2));
            Assert.That(state.Head.Version, Is.EqualTo(initial.Version + 2));
            AssertLive(333, 444);
        }

        [Test]
        public void DisposedCandidateInvalidatesPreparedPlanBeforeInstallerOrParticipantRuns()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var head = state.Head;
            var before = _budget.RetainedBytes;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var installs = 0;
            var participants = 0;
            probe.BeforeInstall = (target, prepared) => installs++;
            var candidate = Candidate(state, 111, 222);
            var plan = Prepare(state, candidate);
            candidate.Dispose();

            var result = plan.Commit(() =>
            {
                participants++;
                return RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(installs, Is.Zero);
            Assert.That(participants, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            AssertLive(10, 20);
        }

        [Test]
        public void NotificationAfterSlotReAdoptionDoesNotReachReplacementStoreSubscribers()
        {
            var state = CreateState();
            Seed(state);
            var oldGeneration = _secondStore.StoreGeneration;
            var replacementChanges = 0;
            var replacementDirty = 0;
            var firstCallbacks = 0;
            _firstStore.ComponentChanges += changes =>
            {
                firstCallbacks++;
                var original = _secondStore;
                var stores = original.Registry;
                _secondStore = stores.SetRuntimeStore(stores.CreateDetachedStore(original.Id, original.Realm));
                _secondObject = CreateObject(_secondStore, 900);
                _secondStore.ComponentChanges += _ => replacementChanges++;
                _secondStore.DirtyPublishCompleted += _ => replacementDirty++;
            };
            var plan = Prepare(state, Candidate(state, 111, 222));

            AssertSuccess(plan.Commit());

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(firstCallbacks, Is.EqualTo(1));
            Assert.That(_secondStore.StoreGeneration, Is.GreaterThan(oldGeneration));
            Assert.That(replacementChanges, Is.Zero);
            Assert.That(replacementDirty, Is.Zero);
            Assert.That(Component(_secondObject).Count, Is.EqualTo(900));
            Assert.That(_secondStore.TryAdmitWrite(_secondObject.InstanceId, _second.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
        }

        [Test]
        public void ComponentObserverReAdoptingItsOwnStoreCannotDeliverOldDirtyCompletion()
        {
            var state = CreateState();
            Seed(state);
            var original = _firstStore;
            var oldGeneration = original.StoreGeneration;
            var componentCallbacks = 0;
            var replacementDirty = 0;
            original.ComponentChanges += changes =>
            {
                componentCallbacks++;
                var stores = original.Registry;
                _firstStore = stores.SetRuntimeStore(stores.CreateDetachedStore(original.Id, original.Realm));
                _firstObject = CreateObject(_firstStore, 900);
                _firstStore.DirtyPublishCompleted += _ => replacementDirty++;
            };
            var plan = Prepare(state, Candidate(state, 111, 222));

            AssertSuccess(plan.Commit());

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(componentCallbacks, Is.EqualTo(1));
            Assert.That(original.Retired, Is.True);
            Assert.That(_firstStore, Is.Not.SameAs(original));
            Assert.That(_firstStore.StoreGeneration, Is.GreaterThan(oldGeneration));
            Assert.That(replacementDirty, Is.Zero);
            Assert.That(Component(_firstObject).Count, Is.EqualTo(900));
            Assert.That(original.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Retired));
            Assert.That(_firstStore.TryAdmitWrite(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(RuntimeStoreWriteResult.Success));
        }

        [Test]
        public void DirtyCounterExhaustedAfterPreparationRefusesBeforeAnyLiveInstall()
        {
            var probe = new RuntimeTemporalPublicationProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var head = state.Head;
            var installs = 0;
            var participants = 0;
            probe.BeforeInstall = (target, prepared) => installs++;
            var plan = Prepare(state, Candidate(state, 111, 222));
            // Boundary injection avoids executing an impractical number of ordinary publications.
            typeof(RuntimeStore).GetProperty(nameof(RuntimeStore.DirtyPublishVersion)).SetValue(_firstStore, ulong.MaxValue - 1);
            ChangeUnselected(_firstStore, _firstObject, 90);
            _firstStore.FlushToQuiescence();
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(ulong.MaxValue));
            var secondPublish = _secondStore.DirtyPublishVersion;

            var result = plan.Commit(() =>
            {
                participants++;
                return RuntimeTemporalHistoryResult.Success;
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Aborted));
            Assert.That(installs, Is.Zero);
            Assert.That(participants, Is.Zero);
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(ulong.MaxValue));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(Unselected(_firstObject).Value.Number, Is.EqualTo(90));
            AssertLive(10, 20);
        }

        [Test]
        public void RepeatedCompositionStepsCannotReserveAgainOrReplacePreparedReadPins()
        {
            var state = CreateState();
            Seed(state);
            var plan = Prepare(state, Candidate(state, 111, 222));
            var bytes = _budget.RetainedBytes;
            var readers = _budget.ActiveReadLeases;
            var operation = state.OperationId;
            var head = state.Head;

            Assert.That(plan.ReserveMetadata(), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(plan.Prepare(), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));

            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(readers));
            Assert.That(state.OperationId, Is.EqualTo(operation));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Prepared));
            AssertLive(10, 20);
            AssertSuccess(plan.Commit());
            bytes = _budget.RetainedBytes;
            readers = _budget.ActiveReadLeases;
            Assert.That(plan.ReserveMetadata(), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(plan.Prepare(), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(readers));
        }

        [Test]
        public void TypedComponentWritesUseBoundNumericIdentityAndRejectBeforeRecording()
        {
            var state = CreateState();
            Seed(state);
            var component = Component(_firstObject);
            var ownership = _firstStore.TemporalOwnership;
            var before = ownership.GetWriteVersion(_firstObject.InstanceId, _first.ComponentTypeId);
            var plan = Prepare(state, Candidate(state, 111, 222));
            var calls = 0;

            AssertSuccess(plan.Commit(() =>
            {
                calls++;
                Assert.Throws<RuntimeStoreWriteBusyException>(() => _firstObject.TakeRW<RuntimeSnapshotFixture_GRC>());
                Assert.That(_firstStore.TryTakeComponentRW<RuntimeSnapshotFixture_GRC>(_firstObject.InstanceId, out var blocked), Is.EqualTo(RuntimeStoreWriteResult.Busy));
                Assert.That(blocked, Is.Null);
                Assert.That(ownership.GetWriteVersion(_firstObject.InstanceId, _first.ComponentTypeId), Is.EqualTo(before));
                Assert.That(_firstObject.ComponentsChanges.ContainsKey(_first.ComponentTypeId), Is.False);
                return RuntimeTemporalHistoryResult.Success;
            }));

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(_firstStore.TryTakeComponentRW<RuntimeSnapshotFixture_GRC>(_firstObject.InstanceId, out var current), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Assert.That(current, Is.SameAs(component));
            Assert.That(current.Count, Is.EqualTo(111));
            Assert.That(ownership.GetWriteVersion(_firstObject.InstanceId, _first.ComponentTypeId), Is.GreaterThan(before));
        }

        private RuntimeTemporalState CreateState(RuntimePatchCodecRegistry registry = null, bool pendingSelectedBeforeCapture = false)
        {
            _firstObject = CreateObject(_firstStore, 10);
            _secondObject = CreateObject(_secondStore, 20);
            _budget = new RuntimeTemporalHistoryBudget(1_000_000, 128);
            _history = Own(new RuntimeTemporalHistory(registry ?? _registry, _budget, 4, 8, new RuntimeTemporalStoreSelection(_firstStore, typeof(RuntimeSnapshotFixture_GRC)), new RuntimeTemporalStoreSelection(_secondStore, typeof(RuntimeSnapshotFixture_GRC))));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, _firstObject.InstanceId, out _first));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_secondStore, _secondObject.InstanceId, out _second));
            if (pendingSelectedBeforeCapture)
                _firstStore.SetDirty(_firstObject.InstanceId, _first.ComponentTypeId);
            AssertSuccess(_history.CaptureCompleted(7, out var captured));
            AssertSuccess(_history.TryCreateState(captured, out var state));
            return Own(state);
        }

        private GameRuntimeObject CreateObject(RuntimeStore store, int count)
        {
            var value = store.Create();
            var typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            value.AddOrReplaceById(typeId, Value(count));
            value.AddOrReplaceById(_unselectedType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(40) });
            store.SetDirty(value.InstanceId, typeId);
            store.SetDirty(value.InstanceId, _unselectedType);
            store.FlushToQuiescence();
            return value;
        }

        private RuntimeTemporalConfirmedHandle Seed(RuntimeTemporalState state)
        {
            AssertSuccess(state.BeginConfirmed(default, 8, Dependencies(10), out var workspace));
            Own(workspace);
            AssertSuccess(workspace.Set(_first, Value(100)));
            AssertSuccess(workspace.Set(_second, Value(200)));
            AssertSuccess(workspace.CommitConfirmed(out var baseline));
            return baseline;
        }

        private RuntimeTemporalCandidate Candidate(RuntimeTemporalState state, int first, int second, ulong boundary = 9)
        {
            AssertSuccess(state.BeginPrediction(state.Confirmed, boundary, out var workspace));
            Own(workspace);
            AssertSuccess(workspace.Set(_first, Value(first)));
            AssertSuccess(workspace.Set(_second, Value(second)));
            AssertSuccess(workspace.Seal(out var candidate));
            return Own(candidate);
        }

        private RuntimeTemporalPublication Prepare(RuntimeTemporalState state, RuntimeTemporalCandidate candidate)
        {
            AssertSuccess(state.PreparePublication(candidate, Context(), out var plan));
            return Own(plan);
        }

        private RuntimeTemporalCandidate SupportedCandidate(RuntimeTemporalState state, RuntimeTemporalComponentHandle handle, int count)
        {
            AssertSuccess(state.BeginPrediction(state.Confirmed, 9, out var workspace));
            Own(workspace);
            AssertSuccess(workspace.Set(handle, Value(count)));
            AssertSuccess(workspace.Seal(out var candidate));
            return Own(candidate);
        }

        private RuntimeTemporalReadLease ReadConfirmed(RuntimeTemporalState state)
        {
            AssertSuccess(state.TryReadConfirmed(state.Confirmed, out var lease));
            return Own(lease);
        }

        private RuntimeTemporalStoreRevision[] Dependencies(ulong revision) => new[] { new RuntimeTemporalStoreRevision(_firstStore, revision), new RuntimeTemporalStoreRevision(_secondStore, revision) };
        private RuntimePatchCodecContext Context() => RuntimePersistentPatchCodecContext.ForActiveRealm(_firstStore.Context, _firstStore.Realm);

        private RuntimePatchCodecRegistry Registry(RuntimeComponentPatchCodec codec)
        {
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            return registry;
        }

        private void ChangeUnselected(RuntimeStore store, GameRuntimeObject runtimeObject, int value)
        {
            Assert.That(store.TryAdmitWrite(runtimeObject.InstanceId, _unselectedType), Is.EqualTo(RuntimeStoreWriteResult.Success));
            Unselected(runtimeObject).Value = new RuntimeSnapshotReadonlyValue(value);
            store.SetDirty(runtimeObject.InstanceId, _unselectedType);
        }

        private T Own<T>(T value) where T : IDisposable
        {
            _owned.Add(value);
            return value;
        }

        private void AssertLive(int first, int second)
        {
            Assert.That(Component(_firstObject).Count, Is.EqualTo(first));
            Assert.That(Component(_secondObject).Count, Is.EqualTo(second));
        }

        private static RuntimeSnapshotFixture_GRC Component(GameRuntimeObject runtimeObject) => runtimeObject.Components.OfType<RuntimeSnapshotFixture_GRC>().Single();
        private static RuntimeSnapshotReadonlyFixture_GRC Unselected(GameRuntimeObject runtimeObject) => runtimeObject.Components.OfType<RuntimeSnapshotReadonlyFixture_GRC>().Single();
        private static void AssertSuccess(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));

        private static RuntimeSnapshotFixture_GRC Value(int count)
        {
            return new RuntimeSnapshotFixture_GRC
            {
                Count = count,
                Numbers = new List<int> { 5, 7 },
                Indices = new[] { 11, 13 },
                Nested = new RuntimeSnapshotNestedValue { Value = 19, Entries = new List<int> { 17 }, RuntimeCache = 29 },
                RuntimeStamp = 31,
                Callback = () => { },
            };
        }
    }

    public class RuntimeTemporalPublicationProbeCodec : RuntimeTemporalCloneProbeCodec
    {
        private readonly RuntimeComponentPatchCodec _generated;
        public Action<RuntimeSnapshotFixture_GRC, RuntimeSnapshotFixture_GRC> BeforeInstall;

        public RuntimeTemporalPublicationProbeCodec(RuntimeComponentPatchCodec generated) : base(generated) => _generated = generated;

        protected override bool TryBuildCustomPatchTyped(RuntimeSnapshotFixture_GRC baseline, RuntimeSnapshotFixture_GRC current, RuntimePatchCodecContext context, out byte[] payload)
        {
            var patch = _generated.BuildPatch(baseline, current, context);
            payload = patch?.Kind == ComponentPatchKind.Custom ? patch.Payload : null;
            return patch?.Kind == ComponentPatchKind.Custom;
        }

        protected override void CollectFieldPatchesTyped(RuntimeSnapshotFixture_GRC baseline, RuntimeSnapshotFixture_GRC current, List<FieldPatch> fields, RuntimePatchCodecContext context)
        {
            var patch = _generated.BuildPatch(baseline, current, context);
            if (patch?.Kind == ComponentPatchKind.Fields)
                fields.AddRange(patch.Fields);
        }

        protected override void InstallPreparedSchemaValuesTyped(RuntimeSnapshotFixture_GRC target, RuntimeSnapshotFixture_GRC prepared)
        {
            BeforeInstall?.Invoke(target, prepared);
            base.InstallPreparedSchemaValuesTyped(target, prepared);
        }
    }
}
