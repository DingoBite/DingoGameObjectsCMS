using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentTemporalBindingTests
    {
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalState _state;
        private RuntimeTemporalReadLease _initial;
        private RuntimeCoherentSampleCache _samples;
        private RuntimeCoherentTemporalBinding _binding;
        private RuntimeTemporalStructureOwnerProbe _lifecycle;
        private RuntimeStore _firstStore, _secondStore;
        private GameRuntimeObject _first, _second;
        private RuntimeTemporalComponentHandle _firstComponent, _secondComponent;
        private RuntimeTemporalObjectHandle _firstObject, _secondObject;
        private readonly RuntimeCoherentStreamIdentity _stream = new(11, 12, 13, 14);
        private Func<RuntimeCoherentSampleFrame, RuntimeTemporalObjectHandle, RuntimeTemporalCapturedObject?> _resolve;
        private World _world;
        private GameObject _coroutineParent;

        [SetUp]
        public void SetUp()
        {
            _codecs = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
            _codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            _profile = new RuntimeCoherentSampleProfile("test/temporal-binding", 1, _codecs.SchemaHash, "cms/canonical", 1, Hash(), 1);
            _budget = new RuntimeTemporalHistoryBudget(64_000_000, 256);
            _lifecycle = new RuntimeTemporalStructureOwnerProbe();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentTemporalBindingTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeCoherentTemporalBindingTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _firstStore = RuntimeStores.GetOrAddRuntimeStore("ingest-first");
            _secondStore = RuntimeStores.GetOrAddRuntimeStore("ingest-second");
            _first = Create(_firstStore, 1);
            _second = Create(_secondStore, 2);
            _history = Own(new RuntimeTemporalHistory(_codecs, _budget, 8, 16, new RuntimeTemporalStoreSelection(_firstStore, typeof(RuntimeInputConsumptionAtomTestCommand)), new RuntimeTemporalStoreSelection(_secondStore, typeof(RuntimeInputConsumptionAtomTestCommand))));
            Success(_history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(_firstStore, _first.InstanceId, out _firstComponent));
            Success(_history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(_secondStore, _second.InstanceId, out _secondComponent));
            Success(_history.TryOwnObject(_firstStore, _first.InstanceId, _lifecycle, out _firstObject));
            Success(_history.TryOwnObject(_secondStore, _second.InstanceId, _lifecycle, out _secondObject));
            Success(_history.CaptureCompleted(0, out var initial));
            Success(_history.TryRead(initial, out _initial));
            Own(_initial);
            Success(_history.TryCreateState(initial, out _state));
            Own(_state);
            _samples = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, _budget, 32, 64));
            _resolve = ResolveInitialDefinition;
            _binding = Own(new RuntimeCoherentTemporalBinding(_state, _profile, _stream, (frame, handle) => _resolve(frame, handle)));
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
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_lifecycle.ActiveLeases, Is.Zero);
        }

        [Test]
        public void CompleteMultistoreIngestPreservesExactIncarnationsWithoutPublishingLiveHead()
        {
            var sample = Sample(10, 100, 200, componentIncarnation: 42, objectIncarnation: 9);
            var head = _state.Head;
            var firstVersion = _firstStore.DirtyPublishVersion;
            Success(_binding.TryCommitConfirmed(sample, out var confirmed));
            Success(_state.TryReadConfirmed(confirmed, out var values));
            using (values)
            {
                Assert.That(values.Copy<RuntimeInputConsumptionAtomTestCommand>(_firstComponent).Grid.x, Is.EqualTo(100));
                Assert.That(values.Copy<RuntimeInputConsumptionAtomTestCommand>(_secondComponent).Grid.x, Is.EqualTo(200));
                Assert.That(values.ComponentAt(0).Incarnation, Is.EqualTo(42));
                Assert.That(values.TakeObject(0).Incarnation, Is.EqualTo(9));
            }
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_firstStore.DirtyPublishVersion, Is.EqualTo(firstVersion));
            Assert.That(Live(_first).Grid.x, Is.EqualTo(1));
            Assert.That(Live(_second).Grid.x, Is.EqualTo(2));
            Assert.That(_binding.AcceptedSample, Is.EqualTo(sample.Frame.Manifest.Sample));
        }

        [Test]
        public void MissingExactTopologyCannotBorrowCurrentLiveDefinitionOrCommitPartialCohort()
        {
            _resolve = (_, _) => null;
            var sample = Sample(10, 100, 200);
            Assert.That(_binding.TryCommitConfirmed(sample, out var confirmed), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(confirmed.IsValid, Is.False);
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(Live(_first).Grid.x, Is.EqualTo(1));
        }

        [Test]
        public void OmittedEnrolledObjectIsIncompleteRatherThanAnImplicitDespawn()
        {
            var sample = Sample(10, 100, 200, omitSecond: true);
            Assert.That(_binding.TryCommitConfirmed(sample, out _), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_secondStore.TryTakeRO(_second.InstanceId, out _), Is.True);
        }

        [Test]
        public void FrozenReferenceEpochMustMatchTheActualSelectedStore()
        {
            var sample = Sample(10, 100, 200, wrongEpoch: true);
            var calls = 0;
            _resolve = (frame, handle) => { calls++; return ResolveInitialDefinition(frame, handle); };
            Assert.That(_binding.TryCommitConfirmed(sample, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(calls, Is.Zero);
            Assert.That(_state.Confirmed.IsValid, Is.False);
        }

        [Test]
        public void FullyMaterializedDeltaFromB10CanAdvanceCurrentB12WithoutUsingItAsTheIngestAnchor()
        {
            var ten = Sample(10, 10, 20);
            Success(_binding.TryCommitConfirmed(ten, out _));
            var twelve = Sample(12, 12, 22);
            Success(_binding.TryCommitConfirmed(twelve, out var confirmedTwelve));
            var thirteen = Sample(13, 13, 23, baseline: ten);
            Success(_binding.TryCommitConfirmed(thirteen, out var confirmedThirteen));
            Assert.That(confirmedThirteen.Version, Is.GreaterThan(confirmedTwelve.Version));
            Success(_binding.TryCommitConfirmed(ten, out var unchanged));
            Assert.That(unchanged, Is.EqualTo(confirmedThirteen));
            Assert.That(_binding.AcceptedSample, Is.EqualTo(thirteen.Frame.Manifest.Sample));
            Success(_state.TryReadConfirmed(confirmedThirteen, out var values));
            using (values)
            {
                Assert.That(values.Copy<RuntimeInputConsumptionAtomTestCommand>(_firstComponent).Grid.x, Is.EqualTo(13));
            }
            Assert.That(ten.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(FirstRef(), _first.InstanceId).Grid.x, Is.EqualTo(10));
        }

        [Test]
        public void ExplicitAbsentTombstonesBecomeZeroIncarnationK1SlotsWithoutMutatingLiveObjects()
        {
            Success(_binding.TryCommitConfirmed(Sample(10, 10, 20), out _));
            var absent = Sample(11, 0, 0, componentIncarnation: 99, objectIncarnation: 98, absent: true);
            Success(_binding.TryCommitConfirmed(absent, out var confirmed));
            Success(_state.TryReadConfirmed(confirmed, out var values));
            using (values)
            {
                Assert.That(values.ComponentAt(0).IsPresent, Is.False);
                Assert.That(values.ComponentAt(0).Incarnation, Is.Zero);
                Assert.That(values.TakeObject(0).IsPresent, Is.False);
                Assert.That(values.TakeObject(0).Incarnation, Is.Zero);
            }
            Assert.That(absent.Frame.Manifest.Components[0].Incarnation, Is.EqualTo(99));
            Assert.That(_firstStore.TryTakeRO(_first.InstanceId, out _), Is.True);
        }

        [Test]
        public void ResolverRetiringBindingCannotAdvanceItsFormerConfirmedOwner()
        {
            _resolve = (frame, handle) => { _binding.Dispose(); return ResolveInitialDefinition(frame, handle); };
            Assert.That(_binding.TryCommitConfirmed(Sample(10, 10, 20), out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_state.Confirmed.IsValid, Is.False);
        }

        [Test]
        public void ResourceRetentionRetiringOnlyNetworkBindingIsFencedBeforeConfirmedCommit()
        {
            var sample = Sample(10, 10, 20);
            _lifecycle.OnRetain = (_, _) => _binding.Dispose();
            Assert.That(_binding.TryCommitConfirmed(sample, out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_state.HasOpenOperation, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExternalProtocolOwnerFenceIsRecheckedAfterTopologyAndResourceCallbacks(bool duringRetention)
        {
            var sample = Sample(10, 10, 20);
            var current = true;
            if (duringRetention)
                _lifecycle.OnRetain = (_, _) => current = false;
            else
                _resolve = (frame, handle) => { current = false; return ResolveInitialDefinition(frame, handle); };
            Assert.That(_binding.TryCommitConfirmed(sample, out _, () => current ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOwner), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_binding.IsDisposed, Is.False);
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_state.HasOpenOperation, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FinalDependencyFenceRunsOnceForNewAndHistoricalAcceptance(bool historical)
        {
            if (historical)
                Success(_binding.TryCommitConfirmed(Sample(20, 20, 20), out _));
            var previous = _state.Confirmed;
            var calls = 0;
            var sample = Sample(historical ? 10ul : 30ul, historical ? 10 : 30, 30);
            Assert.That(_binding.TryCommitConfirmed(sample, out _, null, () => { calls++; return RuntimeTemporalHistoryResult.HistoryUnavailable; }), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(_state.Confirmed, Is.EqualTo(previous));
            Assert.That(_state.HasOpenOperation, Is.False);
        }

        [Test]
        public void NonGenericImportRejectsForeignRegistryAndCannotMasqueradeAsPrediction()
        {
            var foreign = new RuntimePatchCodecRegistry(_codecs.SchemaHash);
            foreign.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            Success(_state.BeginConfirmed(default, 10, Revisions(10), out var ingest));
            using (ingest)
            {
                Assert.That(ingest.ImportComponent(new RuntimeTemporalCapturedComponent(_firstComponent, new RuntimeComponentValueSnapshot(foreign, Value(100)), 50)), Is.EqualTo(RuntimeTemporalHistoryResult.SchemaMismatch));
            }
            Success(_binding.TryCommitConfirmed(Sample(10, 10, 20), out _));
            Success(_state.BeginPrediction(_state.Confirmed, 11, out var prediction));
            using (prediction)
            {
                Assert.That(prediction.ImportComponent(new RuntimeTemporalCapturedComponent(_firstComponent, new RuntimeComponentValueSnapshot(_codecs, Value(100)), 50)), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            }
        }

        [Test]
        public void RefusedIngestWorkspaceReleasesItsTemporaryPinAndPreservesConfirmedAndHead()
        {
            var sample = Sample(10, 100, 200);
            var before = _budget.RetainedBytes;
            var held = _budget.MaxRetainedBytes - before - RuntimeTemporalHistoryBudget.LEASE_BYTES;
            Assert.That(_budget.TryReserve(held), Is.True);
            try
            {
                Assert.That(_binding.TryCommitConfirmed(sample, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
                Assert.That(_state.Confirmed.IsValid, Is.False);
                Assert.That(_budget.RetainedBytes, Is.EqualTo(before + held));
                Assert.That(Live(_first).Grid.x, Is.EqualTo(1));
            }
            finally
            {
                _budget.Release(held);
            }
        }

        [Test]
        public void HeadCommittedHookRunsAfterTheWholeCohortAndBeforeAnyObserver()
        {
            Success(_binding.TryCommitConfirmed(Sample(10, 100, 200), out _));
            var firstBefore = _firstStore.DirtyPublishVersion;
            var secondBefore = _secondStore.DirtyPublishVersion;
            var committed = false;
            var observed = 0;
            _firstStore.DirtyPublishCompleted += _ => { Assert.That(committed, Is.True); observed++; };
            _secondStore.DirtyPublishCompleted += _ => { Assert.That(committed, Is.True); observed++; };
            var plan = PreparePrediction();
            Success(plan.Commit(() =>
            {
                Assert.That(committed, Is.False);
                Assert.That(_state.Head.Anchor.IsValid, Is.False);
                return RuntimeTemporalHistoryResult.Success;
            }, stamp =>
            {
                Assert.That(stamp, Is.EqualTo(_state.Head));
                Assert.That(stamp.Anchor, Is.EqualTo(_state.Confirmed));
                Assert.That(_firstStore.DirtyPublishVersion, Is.GreaterThan(firstBefore));
                Assert.That(_secondStore.DirtyPublishVersion, Is.GreaterThan(secondBefore));
                Assert.That(Live(_first).Grid.x, Is.EqualTo(100));
                Assert.That(Live(_second).Grid.x, Is.EqualTo(200));
                committed = true;
            }));
            Assert.That(committed, Is.True);
            Assert.That(observed, Is.EqualTo(2));
        }

        [Test]
        public void FailingPostCommitHookDoesNotUndoHeadOrSkipStoreObservers()
        {
            Success(_binding.TryCommitConfirmed(Sample(10, 100, 200), out _));
            var notifications = 0;
            _firstStore.DirtyPublishCompleted += _ => notifications++;
            _secondStore.DirtyPublishCompleted += _ => notifications++;
            LogAssert.Expect(LogType.Exception, new Regex("Intentional coherent commit notification failure"));
            Success(PreparePrediction().Commit(null, _ => throw new InvalidOperationException("Intentional coherent commit notification failure")));
            Assert.That(_state.Head.Anchor, Is.EqualTo(_state.Confirmed));
            Assert.That(notifications, Is.EqualTo(2));
        }

        [Test]
        public void FailedNativeParticipantDoesNotInvokeTheHeadCommittedAttestation()
        {
            Success(_binding.TryCommitConfirmed(Sample(10, 100, 200), out var confirmed));
            var oldHead = _state.Head;
            var committed = 0;
            Assert.That(PreparePrediction().Commit(() => RuntimeTemporalHistoryResult.InstallFailed, _ => committed++), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(committed, Is.Zero);
            Assert.That(_state.Head, Is.EqualTo(oldHead));
            Assert.That(_state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(Live(_first).Grid.x, Is.EqualTo(1));
            Assert.That(Live(_second).Grid.x, Is.EqualTo(2));
        }

        [Test]
        public void TrueNativeRecoveryFailureStillAllowsIndependentConfirmedIngest()
        {
            Success(_binding.TryCommitConfirmed(Sample(10, 100, 200, componentIncarnation: 2), out var ten));
            var oldHead = _state.Head;
            _lifecycle.FailApply = true;
            _lifecycle.UndoFailures = 1;
            Assert.That(PreparePrediction().Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Success(_binding.TryCommitConfirmed(Sample(11, 101, 201, componentIncarnation: 2), out var eleven));
            Assert.That(eleven.Version, Is.GreaterThan(ten.Version));
            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Assert.That(_state.Head, Is.EqualTo(oldHead));
            Assert.That(_state.BeginPrediction(eleven, 12, out _), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            Success(_state.TryReadConfirmed(eleven, out var values));
            using (values)
            {
                Assert.That(values.Copy<RuntimeInputConsumptionAtomTestCommand>(_firstComponent).Grid.x, Is.EqualTo(101));
            }
            _lifecycle.FailApply = false;
            Success(_state.Recover(SampleReferences().Context));
            Assert.That(_state.Confirmed, Is.EqualTo(eleven));
            Assert.That(_state.Head, Is.EqualTo(oldHead));
            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
        }

        private RuntimeCoherentSampleLease Sample(ulong sequence, int first, int second, ulong componentIncarnation = 1, ulong objectIncarnation = 1, bool absent = false, bool omitSecond = false, bool wrongEpoch = false, RuntimeCoherentSampleLease baseline = null)
        {
            var objects = new List<RuntimeCoherentObjectPresence> { new(FirstRef(), _first.InstanceId, objectIncarnation, absent ? RuntimeCoherentPresence.Absent : RuntimeCoherentPresence.Present) };
            if (!omitSecond)
                objects.Add(new RuntimeCoherentObjectPresence(SecondRef(), _second.InstanceId, objectIncarnation, absent ? RuntimeCoherentPresence.Absent : RuntimeCoherentPresence.Present));
            var values = objects.Select(slot => new RuntimeCoherentSampleValue(new RuntimeCoherentComponentPresence(slot.Store, slot.ObjectId, 1, componentIncarnation, slot.Presence), absent ? null : new RuntimeComponentValueSnapshot(_codecs, Value(slot.Store.Equals(FirstRef()) ? first : second)))).ToArray();
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(FirstRef(), wrongEpoch ? _firstStore.Epoch + 1 : _firstStore.Epoch), new RuntimeCoherentStoreEpoch(SecondRef(), _secondStore.Epoch) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_codecs, references.Context, objects, values);
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            var manifest = new RuntimeCoherentSampleManifest(new RuntimeCoherentSampleIdentity(_stream, sequence), new RuntimeCoherentSampleBoundary(1, 1, 1, sequence), sampleBase, _profile, hash, Hash(), new[] { new RuntimeCoherentStoreDependency(FirstRef(), sequence), new RuntimeCoherentStoreDependency(SecondRef(), sequence) }, objects, values.Select(value => value.Slot).ToArray(), Array.Empty<RuntimeCoherentDependency>());
            Success(_samples.TryStoreDecoded(manifest, references, values, out var lease));
            return Own(lease);
        }

        private RuntimeTemporalCapturedObject? ResolveInitialDefinition(RuntimeCoherentSampleFrame frame, RuntimeTemporalObjectHandle handle)
        {
            if (!_initial.TryFind(handle, out var definition))
                return null;
            var slot = frame.Manifest.Objects.Single(value => value.Store.StoreId.Equals(handle.StoreId) && value.ObjectId == handle.ObjectId);
            return definition.WithPresence(true, slot.Incarnation);
        }

        private RuntimeTemporalPublication PreparePrediction()
        {
            Success(_state.BeginPrediction(_state.Confirmed, _binding.AcceptedBoundary.CompletedTick + 1, out var workspace));
            using (workspace)
            {
                Success(workspace.Seal(out var candidate));
                Own(candidate);
                Success(_state.PreparePublication(candidate, SampleReferences().Context, out var publication));
                return Own(publication);
            }
        }

        private RuntimeCoherentSampleReferenceMap SampleReferences() => new(new[] { new RuntimeCoherentStoreEpoch(FirstRef(), _firstStore.Epoch), new RuntimeCoherentStoreEpoch(SecondRef(), _secondStore.Epoch) }, new[] { new RuntimeCoherentObjectPresence(FirstRef(), _first.InstanceId, 1, RuntimeCoherentPresence.Present), new RuntimeCoherentObjectPresence(SecondRef(), _second.InstanceId, 1, RuntimeCoherentPresence.Present) }, Array.Empty<RuntimeCoherentDependency>());
        private RuntimeTemporalStoreRevision[] Revisions(ulong revision) => new[] { new RuntimeTemporalStoreRevision(_firstStore, revision), new RuntimeTemporalStoreRevision(_secondStore, revision) };
        private GameRuntimeObject Create(RuntimeStore store, int value) { var result = store.Create(); result.AddOrReplaceById(1, Value(value)); store.SetDirty(result.InstanceId, 1); store.FlushToQuiescence(); return result; }
        private RuntimeInputConsumptionAtomTestCommand Value(int value) => new() { Grid = new int2(value, 0) };
        private static RuntimeInputConsumptionAtomTestCommand Live(GameRuntimeObject value) => (RuntimeInputConsumptionAtomTestCommand)value.GetById(1);
        private NetStoreRef FirstRef() => new(_firstStore.Id, _firstStore.StoreGeneration);
        private NetStoreRef SecondRef() => new(_secondStore.Id, _secondStore.StoreGeneration);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
        private static string Hash() => new('a', 64);
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}
