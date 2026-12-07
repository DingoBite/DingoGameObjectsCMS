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
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalStateTests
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
        private RuntimeSessionTestScope _session;
        private GameObject _ownedCoroutineParent;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeTemporalStateTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _session = new RuntimeSessionTestScope(label: nameof(RuntimeTemporalStateTests), preserveInstalledRuntimeTypes: true);
            _firstStore = _session.Session.Stores.GetOrAddRuntimeStore("state-first");
            _secondStore = _session.Session.Stores.GetOrAddRuntimeStore("state-second");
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
        public void InitialLiveHeadIsNotConfirmedAndCannotStartPrediction()
        {
            var state = CreateState();
            var head = state.Head;

            Assert.That(head.Version, Is.EqualTo(1));
            Assert.That(head.Boundary, Is.EqualTo(7));
            Assert.That(head.Anchor.IsValid, Is.False);
            Assert.That(state.Confirmed.IsValid, Is.False);
            Assert.That(state.TryReadConfirmed(default, out var absent), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(absent, Is.Null);
            Assert.That(state.TryReadHead(default, out var wrongHead), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(wrongHead, Is.Null);
            Assert.That(ReadHead(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(10));
            Assert.That(state.BeginPrediction(default, 8, out var workspace), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(workspace, Is.Null);
            Assert.That(state.OperationId, Is.Zero);
            AssertLive(10, 20);
        }

        [Test]
        public void IncompleteSeedFailsAtomicallyAndCompleteSeedDoesNotRelabelLiveHead()
        {
            var state = CreateState();
            var head = state.Head;
            var before = _budget.RetainedBytes;
            var incomplete = BeginConfirmed(state, default, 8, 10);
            AssertSuccess(incomplete.Set(_first, Value(100)));

            Assert.That(incomplete.CommitConfirmed(out var missing), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(missing.IsValid, Is.False);
            Assert.That(incomplete.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(state.Confirmed.IsValid, Is.False);
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            var firstOperation = state.OperationId;
            var confirmed = Seed(state);

            Assert.That(state.OperationId, Is.GreaterThan(firstOperation));
            Assert.That(confirmed.IsValid, Is.True);
            Assert.That(confirmed.Version, Is.EqualTo(1));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(state.Head.Anchor.IsValid, Is.False);
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            AssertLive(10, 20);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void InvalidConfirmedDependenciesDoNotAdmitAnOperation(int invalidKind)
        {
            var state = CreateState();
            var dependencies = Dependencies(10);
            if (invalidKind == 0)
                dependencies = new[] { dependencies[0] };
            else if (invalidKind == 1)
                dependencies[1] = dependencies[0];
            else
            {
                var unadopted = _firstStore.Registry.CreateDetachedStore(_firstStore.Id, _firstStore.Realm);
                dependencies[0] = new RuntimeTemporalStoreRevision(unadopted, 10);
            }
            var before = _budget.RetainedBytes;

            var result = state.BeginConfirmed(default, 8, dependencies, out var workspace);

            Assert.That(result, Is.EqualTo(invalidKind == 0 ? RuntimeTemporalHistoryResult.IncompleteState : RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(workspace, Is.Null);
            Assert.That(state.OperationId, Is.Zero);
            Assert.That(state.Confirmed.IsValid, Is.False);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
        }

        [Test]
        public void WrongBaselineAndRegressingDependenciesDoNotAdvanceOperationIdentity()
        {
            var state = CreateState();
            var confirmed = Seed(state);
            var operation = state.OperationId;
            var before = _budget.RetainedBytes;
            var foreign = new RuntimeTemporalConfirmedHandle(new object(), confirmed.Version, confirmed.Boundary);

            Assert.That(state.BeginPrediction(default, 9, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(state.BeginPrediction(foreign, 9, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(state.BeginConfirmed(confirmed, 9, Dependencies(9), out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(state.OperationId, Is.EqualTo(operation));
            Assert.That(state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
        }

        [Test]
        public void DeltaConfirmedRootReusesUntouchedValuesAndKeepsIssuedOldLease()
        {
            var state = CreateState();
            var original = Seed(state);
            var oldLease = ReadConfirmed(state);
            var head = state.Head;
            var dependencies = Dependencies(11);
            AssertSuccess(state.BeginConfirmed(original, 9, dependencies, out var update));
            Own(update);
            dependencies[0] = new RuntimeTemporalStoreRevision(_secondStore, 999);
            var source = Value(101);
            AssertSuccess(update.Set(_first, source));
            source.Count = -1;
            source.Numbers[0] = -2;
            AssertSuccess(update.CommitConfirmed(out var next));
            var current = ReadConfirmed(state);

            Assert.That(next.Version, Is.EqualTo(original.Version + 1));
            Assert.That(current.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(101));
            Assert.That(current.Copy<RuntimeSnapshotFixture_GRC>(_first).Numbers[0], Is.EqualTo(5));
            Assert.That(current.Copy<RuntimeSnapshotFixture_GRC>(_second).Count, Is.EqualTo(200));
            Assert.That(current.TakeStore(0).StoreRevision, Is.EqualTo(11));
            Assert.That(oldLease.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(state.TryReadConfirmed(original, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(state.Head, Is.EqualTo(head));
            AssertLive(10, 20);
        }

        [Test]
        public void FirstWriteCopiesOnlyTouchedBindingAndRepeatedWritesReuseDraft()
        {
            var probe = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var workspace = BeginPrediction(state);
            probe.CloneCalls = 0;
            RuntimeSnapshotFixture_GRC draft = null;
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                draft = value;
                value.Count = 111;
            }));
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                Assert.That(value, Is.SameAs(draft));
                value.Count++;
            }));

            Assert.That(probe.CloneCalls, Is.EqualTo(1));
            AssertSuccess(workspace.Copy<RuntimeSnapshotFixture_GRC>(_first, out var first));
            AssertSuccess(workspace.Copy<RuntimeSnapshotFixture_GRC>(_second, out var second));
            first.Count = -1;
            Assert.That(second.Count, Is.EqualTo(200));
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            AssertLive(10, 20);
        }

        [Test]
        public void FrozenCandidateSeversEscapedMutableAliasesAndRetainsItsExactAnchor()
        {
            var state = CreateState();
            var original = Seed(state);
            var head = state.Head;
            var workspace = BeginPrediction(state, 9);
            var source = Value(700);
            AssertSuccess(workspace.Set(_first, source));
            source.Count = -1;
            RuntimeSnapshotFixture_GRC escaped = null;
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_second, value =>
            {
                escaped = value;
                value.Count = 201;
            }));
            var candidate = Seal(workspace);
            var lease = ReadCandidate(candidate);
            workspace.Dispose();
            escaped.Count = -2;
            escaped.Numbers[0] = -3;
            escaped.Indices[0] = -4;
            escaped.Nested.Entries[0] = -5;

            Assert.That(candidate.OperationId, Is.EqualTo(workspace.OperationId));
            Assert.That(candidate.Boundary, Is.EqualTo(9));
            Assert.That(candidate.Anchor, Is.EqualTo(original));
            Assert.That(candidate.ExpectedHead, Is.EqualTo(head));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(700));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_second).Count, Is.EqualTo(201));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_second).Numbers[0], Is.EqualTo(5));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_second).Indices[0], Is.EqualTo(11));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_second).Nested.Entries[0], Is.EqualTo(17));
            var operation = state.OperationId;
            Assert.That(state.BeginConfirmed(original, 10, Dependencies(11), out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            Assert.That(state.OperationId, Is.EqualTo(operation));
            candidate.Dispose();
            var update = BeginConfirmed(state, original, 10, 11);
            AssertSuccess(update.Set(_first, Value(101)));
            AssertSuccess(update.CommitConfirmed(out var newer));
            Assert.That(newer, Is.Not.EqualTo(original));
            Assert.That(candidate.Anchor, Is.EqualTo(original));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(700));
            AssertLive(10, 20);
        }

        [Test]
        public void CallbackExceptionAbortsWholeWorkspaceAndReleasesItsBudget()
        {
            var state = CreateState();
            var confirmed = Seed(state);
            var head = state.Head;
            var before = _budget.RetainedBytes;
            var workspace = BeginPrediction(state);
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 111));
            var failure = new InvalidOperationException("Injected prediction callback failure.");

            var observed = Assert.Throws<InvalidOperationException>(() => workspace.Mutate<RuntimeSnapshotFixture_GRC>(_second, value =>
            {
                value.Count = -1;
                throw failure;
            }));

            Assert.That(observed, Is.SameAs(failure));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(workspace.Seal(out var failed), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(failed, Is.Null);
            Assert.That(state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            var replacement = BeginPrediction(state);
            Assert.That(replacement.OperationId, Is.GreaterThan(workspace.OperationId));
            AssertLive(10, 20);
        }

        [Test]
        public void OversizedCallbackAbortsAllEarlierDraftChangesWithoutLosingBaseline()
        {
            var state = CreateState();
            var confirmed = Seed(state);
            var before = _budget.RetainedBytes;
            var workspace = BeginPrediction(state);
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 111));
            var reserved = ReserveRemainingBudget();
            var calls = 0;
            RuntimeTemporalHistoryResult result;
            try
            {
                result = workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
                {
                    calls++;
                    value.Indices = new int[100_000];
                });
            }
            finally
            {
                _budget.Release(reserved);
            }

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            AssertLive(10, 20);
        }

        [Test]
        public void FreezeAdmissionFailureAbortsDraftWithoutPartialCandidate()
        {
            var state = CreateState();
            Seed(state);
            var before = _budget.RetainedBytes;
            var workspace = BeginPrediction(state);
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 111));
            var reserved = ReserveRemainingBudget();
            RuntimeTemporalCandidate candidate;
            RuntimeTemporalHistoryResult result;
            try
            {
                result = workspace.Seal(out candidate);
            }
            finally
            {
                _budget.Release(reserved);
            }

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(candidate, Is.Null);
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            AssertLive(10, 20);
        }

        [Test]
        public void FailedSecondFreezeCloneCannotPartiallyAcceptConfirmedBatch()
        {
            var probe = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            var original = Seed(state);
            var old = ReadConfirmed(state);
            var head = state.Head;
            var before = _budget.RetainedBytes;
            var update = BeginConfirmed(state, original, 10, 11);
            AssertSuccess(update.Set(_first, Value(101)));
            AssertSuccess(update.Set(_second, Value(201)));
            probe.CloneCalls = 0;
            probe.FailClone = 2;

            Assert.Throws<InvalidOperationException>(() => update.CommitConfirmed(out _));

            probe.FailClone = 0;
            Assert.That(update.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(state.Confirmed, Is.EqualTo(original));
            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_second).Count, Is.EqualTo(200));
            var retry = BeginConfirmed(state, original, 10, 11);
            AssertSuccess(retry.Set(_first, Value(102)));
            AssertSuccess(retry.CommitConfirmed(out var accepted));
            Assert.That(accepted.Version, Is.EqualTo(original.Version + 1));
            AssertLive(10, 20);
        }

        [Test]
        public void WorkspaceAdmissionBudgetFailureDoesNotConsumeOperationIdentity()
        {
            var state = CreateState();
            Seed(state);
            var operation = state.OperationId;
            var before = _budget.RetainedBytes;
            var reserved = ReserveRemainingBudget();
            RuntimeTemporalWorkspace workspace;
            RuntimeTemporalHistoryResult result;
            try
            {
                result = state.BeginPrediction(state.Confirmed, 9, out workspace);
            }
            finally
            {
                _budget.Release(reserved);
            }

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(workspace, Is.Null);
            Assert.That(state.OperationId, Is.EqualTo(operation));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(BeginPrediction(state).OperationId, Is.EqualTo(operation + 1));
        }

        [Test]
        public void ReentrantCallsAreBusyWithoutExecutingOrAbortingOuterMutation()
        {
            var state = CreateState();
            var confirmed = Seed(state);
            var workspace = BeginPrediction(state);
            var operation = state.OperationId;
            var calls = 0;
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                value.Count = 111;
                Assert.That(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_second, _ => calls++), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(workspace.Set(_second, Value(999)), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(workspace.Seal(out var nested), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(nested, Is.Null);
                Assert.That(state.BeginPrediction(confirmed, 99, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(state.BeginConfirmed(confirmed, 99, Dependencies(11), out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(_history.CaptureCompleted(99, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(_history.Unenrol(_first), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
                Assert.That(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, _firstObject.InstanceId, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Busy));
            }));

            Assert.That(calls, Is.Zero);
            Assert.That(state.OperationId, Is.EqualTo(operation));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Editing));
            Assert.That(ReadCandidate(Seal(workspace)).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(111));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void CallbackRetirementInvalidatesWorkspaceWhileIssuedReadsSurvive(int retirement)
        {
            var state = CreateState();
            Seed(state);
            var confirmed = ReadConfirmed(state);
            var head = ReadHead(state);
            var workspace = BeginPrediction(state);

            var result = workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                value.Count = 999;
                if (retirement == 0)
                    state.Dispose();
                else if (retirement == 1)
                    _history.Reset();
                else
                    _session.Session.Dispose();
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Aborted));
            Assert.That(state.IsDisposed, Is.True);
            Assert.That(workspace.Seal(out _), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(head.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(10));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CodecCallbackRetirementCannotCompleteSetOrFreeze(bool duringClone)
        {
            var probe = new RuntimeTemporalCloneProbeCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(probe));
            Seed(state);
            var lease = ReadConfirmed(state);
            var workspace = BeginPrediction(state);
            if (duringClone)
                probe.BeforeClone = _history.Dispose;
            else
                probe.BeforeEstimate = _history.Dispose;

            var result = workspace.Set(_first, Value(999));

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Aborted));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(workspace.Seal(out _), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [Test]
        public void BindingReplacementDuringMutationPreservesIndependentLiveChange()
        {
            var state = CreateState();
            Seed(state);
            var lease = ReadConfirmed(state);
            var workspace = BeginPrediction(state);

            var result = workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                value.Count = 111;
                _firstObject.AddOrReplaceById(_first.ComponentTypeId, Value(999));
                _firstStore.SetDirty(_firstObject.InstanceId, _first.ComponentTypeId);
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(lease.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(Component(_firstObject).Count, Is.EqualTo(999));
            Assert.That(workspace.Seal(out _), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [Test]
        public void OrdinaryPublicationDuringMutationCannotBecomeCandidateOrLoseExternalChange()
        {
            var state = CreateState();
            Seed(state);
            var confirmed = ReadConfirmed(state);
            var head = ReadHead(state);
            var previousRevision = _firstStore.StoreRevision;
            var workspace = BeginPrediction(state);

            var result = workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value =>
            {
                value.Count = 111;
                Component(_firstObject).Count = 777;
                _firstStore.SetDirty(_firstObject.InstanceId, _first.ComponentTypeId);
                _firstStore.FlushToQuiescence();
            });

            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(workspace.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Failed));
            Assert.That(workspace.Seal(out _), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(Component(_firstObject).Count, Is.EqualTo(777));
            Assert.That(_firstStore.StoreRevision, Is.GreaterThan(previousRevision));
            Assert.That(confirmed.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(head.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(10));
        }

        [Test]
        public void AbortedOperationCannotTouchReplacementAtSameBoundaryAndBaseline()
        {
            var state = CreateState();
            Seed(state);
            var head = state.Head;
            var old = BeginPrediction(state, 9);
            AssertSuccess(old.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 111));
            old.Dispose();
            var current = BeginPrediction(state, 9);
            var before = _budget.RetainedBytes;
            var calls = 0;

            Assert.That(old.Mutate<RuntimeSnapshotFixture_GRC>(_first, _ => calls++), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(old.Seal(out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            old.Dispose();

            Assert.That(calls, Is.Zero);
            Assert.That(current.OperationId, Is.GreaterThan(old.OperationId));
            Assert.That(current.State, Is.EqualTo(RuntimeTemporalWorkspaceState.Editing));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(before));
            Assert.That(state.Head, Is.EqualTo(head));
            AssertSuccess(current.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 314));
            Assert.That(ReadCandidate(Seal(current)).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(314));
        }

        [Test]
        public void ResetAndSameStoreReAdoptionCannotReviveOldStateOrRevokeNewOne()
        {
            var oldState = CreateState();
            var oldConfirmed = Seed(oldState);
            var oldFirst = _first;
            var oldHead = oldState.Head;
            var workspace = BeginPrediction(oldState);
            AssertSuccess(workspace.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 111));
            var candidate = Seal(workspace);
            var issued = ReadCandidate(candidate);
            var firstId = _firstStore.Id;
            var secondId = _secondStore.Id;
            _session.Session.Dispose();
            var replacementStores = _session.AddPeer(RuntimeExecutionRole.OfflineAuthoritative).Stores;
            _firstStore = replacementStores.GetOrAddRuntimeStore(firstId);
            _secondStore = replacementStores.GetOrAddRuntimeStore(secondId);
            var current = CreateState();

            Assert.That(_first.Epoch, Is.GreaterThan(oldFirst.Epoch));
            Assert.That(_first.StoreGeneration, Is.GreaterThan(oldFirst.StoreGeneration));
            Assert.That(oldState.TryReadHead(oldHead, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(oldState.BeginPrediction(oldConfirmed, 9, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(candidate.TryRead(out _), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(issued.Copy<RuntimeSnapshotFixture_GRC>(oldFirst).Count, Is.EqualTo(111));
            oldState.Dispose();
            workspace.Dispose();
            candidate.Dispose();
            Assert.That(current.IsDisposed, Is.False);
            Assert.That(current.BeginConfirmed(oldConfirmed, 9, Dependencies(10), out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(Seed(current).IsValid, Is.True);
        }

        [Test]
        public void GeneratedFieldPatchUsesConfirmedRootAndLeavesPreviousLeaseImmutable()
        {
            var state = CreateState();
            var confirmed = Seed(state);
            var old = ReadConfirmed(state);
            var baseline = old.Copy<RuntimeSnapshotFixture_GRC>(_first);
            var changed = old.Copy<RuntimeSnapshotFixture_GRC>(_first);
            changed.Count = 101;
            changed.Numbers[0] = 51;
            var context = RuntimePersistentPatchCodecContext.ForActiveRealm(_firstStore.Context, _firstStore.Realm);
            var patch = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).BuildPatch(baseline, changed, context);
            var workspace = BeginConfirmed(state, confirmed, 9, 11);

            AssertSuccess(workspace.ApplyPatch(_first, patch, context));
            AssertSuccess(workspace.CommitConfirmed(out _));

            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(101));
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Numbers[0], Is.EqualTo(51));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_first).Numbers[0], Is.EqualTo(5));
            AssertLive(10, 20);
        }

        [Test]
        public void MutatingCustomPatchReceivesOwnedBaselineRatherThanImmutableRoot()
        {
            var codec = new RuntimeTemporalStateCustomPatchCodec(_registry.Get(typeof(RuntimeSnapshotFixture_GRC)));
            var state = CreateState(Registry(codec));
            var confirmed = Seed(state);
            var old = ReadConfirmed(state);
            var workspace = BeginConfirmed(state, confirmed, 9, 11);
            var patch = new ComponentPatch(_first.ComponentTypeId, ComponentPatchKind.Custom, new byte[] { 101, 51 });

            AssertSuccess(workspace.ApplyPatch(_first, patch, RuntimePersistentPatchCodecContext.ForActiveRealm(_firstStore.Context, _firstStore.Realm)));
            AssertSuccess(workspace.CommitConfirmed(out _));

            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(101));
            Assert.That(ReadConfirmed(state).Copy<RuntimeSnapshotFixture_GRC>(_first).Numbers[0], Is.EqualTo(51));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_first).Count, Is.EqualTo(100));
            Assert.That(old.Copy<RuntimeSnapshotFixture_GRC>(_first).Numbers[0], Is.EqualTo(5));
            AssertLive(10, 20);
        }

        [Test]
        public void AllPhaseThreePathsLeaveLivePublicationAndHistoryUnchanged()
        {
            var state = CreateState();
            var head = state.Head;
            var firstRevision = _firstStore.StoreRevision;
            var secondRevision = _secondStore.StoreRevision;
            var firstPublish = _firstStore.DirtyPublishVersion;
            var secondPublish = _secondStore.DirtyPublishVersion;
            var firstEntityRevision = _firstObject.EntityFactoryMutationRevision;
            var secondEntityRevision = _secondObject.EntityFactoryMutationRevision;
            var firstLifecycle = Component(_firstObject).LifecycleCalls;
            var secondLifecycle = Component(_secondObject).LifecycleCalls;
            var count = _history.Count;
            var callbacks = 0;
            _firstStore.ComponentChanges += _ => callbacks++;
            _firstStore.CommittedBatch += _ => callbacks++;
            _firstStore.DirtyPublishCompleted += _ => callbacks++;
            _secondStore.ComponentChanges += _ => callbacks++;
            _secondStore.CommittedBatch += _ => callbacks++;
            _secondStore.DirtyPublishCompleted += _ => callbacks++;
            var confirmed = Seed(state);
            var prediction = BeginPrediction(state);
            AssertSuccess(prediction.Mutate<RuntimeSnapshotFixture_GRC>(_first, value => value.Count = 999));
            var candidate = Seal(prediction);
            ReadCandidate(candidate).Copy<RuntimeSnapshotFixture_GRC>(_first);
            candidate.Dispose();
            var update = BeginConfirmed(state, confirmed, 10, 11);
            AssertSuccess(update.Set(_first, Value(101)));
            AssertSuccess(update.CommitConfirmed(out _));
            var aborted = BeginPrediction(state);
            AssertSuccess(aborted.Mutate<RuntimeSnapshotFixture_GRC>(_second, value => value.Count = 998));
            aborted.Dispose();

            Assert.That(state.Head, Is.EqualTo(head));
            Assert.That(_history.Count, Is.EqualTo(count));
            Assert.That(_firstStore.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_secondStore.StoreRevision, Is.EqualTo(secondRevision));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstPublish));
            Assert.That(_secondStore.DirtyPublishVersion, Is.EqualTo(secondPublish));
            Assert.That(_firstObject.EntityFactoryMutationRevision, Is.EqualTo(firstEntityRevision));
            Assert.That(_secondObject.EntityFactoryMutationRevision, Is.EqualTo(secondEntityRevision));
            Assert.That(Component(_firstObject).LifecycleCalls, Is.EqualTo(firstLifecycle));
            Assert.That(Component(_secondObject).LifecycleCalls, Is.EqualTo(secondLifecycle));
            Assert.That(_firstObject.ComponentsChanges, Is.Empty);
            Assert.That(_secondObject.ComponentsChanges, Is.Empty);
            Assert.That(_firstStore.FlushToQuiescence(), Is.Zero);
            Assert.That(_secondStore.FlushToQuiescence(), Is.Zero);
            Assert.That(callbacks, Is.Zero);
            AssertLive(10, 20);
        }

        private RuntimeTemporalState CreateState(RuntimePatchCodecRegistry registry = null)
        {
            _firstObject = CreateObject(_firstStore, 10);
            _secondObject = CreateObject(_secondStore, 20);
            _budget = new RuntimeTemporalHistoryBudget(1_000_000, 128);
            _history = Own(new RuntimeTemporalHistory(registry ?? _registry, _budget, 4, 8, new RuntimeTemporalStoreSelection(_firstStore, typeof(RuntimeSnapshotFixture_GRC)), new RuntimeTemporalStoreSelection(_secondStore, typeof(RuntimeSnapshotFixture_GRC))));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_firstStore, _firstObject.InstanceId, out _first));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_secondStore, _secondObject.InstanceId, out _second));
            AssertSuccess(_history.CaptureCompleted(7, out var captured));
            AssertSuccess(_history.TryCreateState(captured, out var state));
            return Own(state);
        }

        private GameRuntimeObject CreateObject(RuntimeStore store, int count)
        {
            var value = store.Create();
            var typeId = _registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            value.AddOrReplaceById(typeId, Value(count));
            store.SetDirty(value.InstanceId, typeId);
            store.FlushToQuiescence();
            return value;
        }

        private RuntimeTemporalConfirmedHandle Seed(RuntimeTemporalState state)
        {
            var workspace = BeginConfirmed(state, default, 8, 10);
            AssertSuccess(workspace.Set(_first, Value(100)));
            AssertSuccess(workspace.Set(_second, Value(200)));
            AssertSuccess(workspace.CommitConfirmed(out var confirmed));
            return confirmed;
        }

        private RuntimeTemporalWorkspace BeginConfirmed(RuntimeTemporalState state, RuntimeTemporalConfirmedHandle expected, ulong boundary, ulong revision)
        {
            AssertSuccess(state.BeginConfirmed(expected, boundary, Dependencies(revision), out var workspace));
            return Own(workspace);
        }

        private RuntimeTemporalWorkspace BeginPrediction(RuntimeTemporalState state, ulong boundary = 9)
        {
            AssertSuccess(state.BeginPrediction(state.Confirmed, boundary, out var workspace));
            return Own(workspace);
        }

        private RuntimeTemporalCandidate Seal(RuntimeTemporalWorkspace workspace)
        {
            AssertSuccess(workspace.Seal(out var candidate));
            return Own(candidate);
        }

        private RuntimeTemporalReadLease ReadHead(RuntimeTemporalState state)
        {
            AssertSuccess(state.TryReadHead(state.Head, out var lease));
            return Own(lease);
        }

        private RuntimeTemporalReadLease ReadConfirmed(RuntimeTemporalState state)
        {
            AssertSuccess(state.TryReadConfirmed(state.Confirmed, out var lease));
            return Own(lease);
        }

        private RuntimeTemporalReadLease ReadCandidate(RuntimeTemporalCandidate candidate)
        {
            AssertSuccess(candidate.TryRead(out var lease));
            return Own(lease);
        }

        private RuntimeTemporalStoreRevision[] Dependencies(ulong revision) => new[] { new RuntimeTemporalStoreRevision(_firstStore, revision), new RuntimeTemporalStoreRevision(_secondStore, revision) };
        private RuntimePatchCodecRegistry Registry(RuntimeComponentPatchCodec codec)
        {
            var registry = new RuntimePatchCodecRegistry(_registry.SchemaHash);
            registry.Register(codec);
            return registry;
        }

        private long ReserveRemainingBudget()
        {
            var bytes = _budget.MaxRetainedBytes - _budget.RetainedBytes;
            Assert.That(_budget.TryReserve(bytes), Is.True);
            return bytes;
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

    public class RuntimeTemporalStateCustomPatchCodec : RuntimeTemporalCloneProbeCodec
    {
        public RuntimeTemporalStateCustomPatchCodec(RuntimeComponentPatchCodec generated) : base(generated) { }

        protected override RuntimeSnapshotFixture_GRC ApplyCustomPatchTyped(RuntimeSnapshotFixture_GRC baseline, byte[] payload, RuntimePatchCodecContext context)
        {
            baseline.Count = payload[0];
            baseline.Numbers[0] = payload[1];
            return baseline;
        }
    }
}
