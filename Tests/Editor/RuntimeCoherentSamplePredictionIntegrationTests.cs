using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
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
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Real K1 publication, fragmented canonical samples and generated input codecs; no native simulation or gameplay acceptance.</summary>
    public class RuntimeCoherentSamplePredictionIntegrationTests
    {
        private readonly List<IDisposable> _owned = new();
        private readonly List<RuntimeCoherentDecodedProof> _decoded = new();
        private readonly List<RuntimeCoherentAppliedProof> _applied = new();
        private readonly List<RuntimeCoherentSampleRecoveryRequest> _recoveries = new();
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeCommandSchemaRegistry _commands;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalState _state;
        private RuntimeTemporalReadLease _initial;
        private RuntimeTemporalComponentHandle _component;
        private RuntimeTemporalStructureOwnerProbe _lifecycle;
        private RuntimeCoherentSampleCache _serverSamples, _clientSamples;
        private RuntimeCoherentSampleCodec _encoder;
        private RuntimeCoherentSampleReceiver _receiver;
        private RuntimeTickInputOutbox _box;
        private RuntimeTickInputSubmission _submitted;
        private RuntimeStore _store;
        private GameRuntimeObject _live;
        private World _world;
        private GameObject _coroutineParent;
        private bool _protocolAlive;
        private Func<RuntimeCoherentSampleManifest, RuntimeTemporalHistoryResult> _decodeDependencies;
        private Action _onDecode;
        private Action _onCanonicalWrite;
        private Action _onOwnerCheck;
        private double _deliveryTime;
        private bool _skipDelivery;
        private IReadOnlyList<RuntimeCoherentSampleFragment> _lastFragments;
        private RuntimeTemporalHeadStamp _deadlineHead;
        private readonly RuntimeCoherentStreamIdentity _stream = new(11, 12, 13, 14);

        [SetUp]
        public void SetUp()
        {
            _decoded.Clear();
            _applied.Clear();
            _recoveries.Clear();
            _deliveryTime = 0;
            _skipDelivery = false;
            _lastFragments = null;
            _protocolAlive = true;
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.Success;
            _onDecode = null;
            _onCanonicalWrite = null;
            _onOwnerCheck = null;
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentSamplePredictionIntegrationTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeCoherentSamplePredictionIntegrationTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _budget = new RuntimeTemporalHistoryBudget(64_000_000, 256);
            _codecs = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
            _codecs.Register(new RuntimeCoherentPredictionReadProbe { OnRead = () => _onDecode?.Invoke(), OnWrite = () => _onCanonicalWrite?.Invoke() });
            _profile = new RuntimeCoherentSampleProfile("test/prediction-integration", 1, _codecs.SchemaHash, "cms/canonical", 1, Hash(), 1);
            var profiles = new RuntimeCoherentSampleProfileRegistry();
            profiles.Register(_profile);
            profiles.Seal();
            _store = RuntimeStores.GetOrAddRuntimeStore("coherent-input-integration");
            _live = _store.Create();
            _live.AddOrReplaceById(1, Value(1));
            _store.SetDirty(_live.InstanceId, 1);
            _store.FlushToQuiescence();
            _history = Own(new RuntimeTemporalHistory(_codecs, _budget, 4, 8, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeInputConsumptionAtomTestCommand))));
            Success(_history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(_store, _live.InstanceId, out _component));
            _lifecycle = new RuntimeTemporalStructureOwnerProbe();
            Success(_history.TryOwnObject(_store, _live.InstanceId, _lifecycle, out _));
            Success(_history.CaptureCompleted(0, out var capture));
            Success(_history.TryRead(capture, out _initial));
            Own(_initial);
            Success(_history.TryCreateState(capture, out _state));
            Own(_state);
            _serverSamples = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, _budget, 16, 32));
            _clientSamples = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, _budget, 16, 32));
            _encoder = new RuntimeCoherentSampleCodec(_codecs, profiles, _serverSamples);
            var binding = new RuntimeCoherentTemporalBinding(_state, _profile, _stream, (frame, handle) => _initial.TryFind(handle, out var definition) ? definition.WithPresence(true, frame.Manifest.Objects.Single().Incarnation) : null);
            _receiver = Own(new RuntimeCoherentSampleReceiver(binding, _clientSamples, profiles, new RuntimeCoherentSampleAssemblyLimits(32, 8, 1024 * 1024, 1024, 10), new RuntimeCoherentSampleRecoveryLimits(4, 2, 0.25, 20), manifest => _decodeDependencies(manifest)));
            _commands = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var identity = new RuntimeTickInputBindingIdentity(_stream.SessionId, 20, 21, 22, new NetObjectRef(StoreRef(), _live.InstanceId), 1);
            _box = Own(new RuntimeTickInputOutbox(_commands, typeof(RuntimeInputConsumptionTestCommand), new RuntimeCommandSchemaTestContext(), identity, new RuntimeTickInputOutboxLimits(64, 64, 1024 * 1024, 64, 1200, 10)));
            Assert.That(_receiver.RegisterInput(_box), Is.True);
            Assert.That(_receiver.BindProtocolOwner(() => { _onOwnerCheck?.Invoke(); return _protocolAlive; }), Is.True);
            _receiver.DecodedProof += proof => _decoded.Add(proof);
            _receiver.AppliedProof += proof => _applied.Add(proof);
            _receiver.RecoveryRequested += request => _recoveries.Add(request);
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
            _coroutineParent = null;
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReceiptBeforeOrAfterSampleProducesOneCommittedHeadAndOneRetirement(bool receiptFirst)
        {
            Submit(false);
            var head = _state.Head;
            if (receiptFirst)
                Assert.That(_box.ReceiveReceipt(Receipt(0)), Is.True);
            Deliver(1, 100, 100, 1);
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.True);
            Success(_receiver.TryApplyLatest(101, Replay));
            Assert.That(LiveValue(), Is.EqualTo(100));
            Assert.That(_applied.Count, Is.EqualTo(1));
            Assert.That(_receiver.AppliedHead, Is.EqualTo(_state.Head));
            Assert.That(_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.False);
            if (!receiptFirst)
                Assert.That(_box.ReceiveReceipt(Receipt(0)), Is.True);
            Assert.That(_box.RetainedUnitCount, Is.Zero);
        }

        [Test]
        public void RejectLaterUnitPreservesEarlierPendingAndLateEarlierSuccess()
        {
            Submit(true);
            Assert.That(_box.ReceiveReceipt(Receipt(1, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
            var rejected = RuntimeTickInputUnitConsumption.Rejected(_submitted.Units[1].Unit, RuntimeCommandRejectCode.ValidationFailed);
            Deliver(1, 100, 100, 0, rejected);
            Success(_receiver.TryApplyLatest(101, Replay));
            Assert.That(LiveValue(), Is.EqualTo(110));
            Assert.That(_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out var remaining), Is.True);
            Assert.That(remaining.Units.Single().Unit, Is.EqualTo(_submitted.Units[0].Unit));
            Assert.That(_box.ReceiveReceipt(Receipt(0)), Is.True);
            Deliver(2, 106, 110, 2);
            Success(_receiver.TryApplyLatest(107, Replay));
            Assert.That(LiveValue(), Is.EqualTo(110));
            Assert.That(_box.RetainedUnitCount, Is.Zero);
            Assert.That(_applied.Count, Is.EqualTo(2));
        }

        [Test]
        public void AppliedContinuousUnitLeavesItsOriginsOrderedSiblingForReplay()
        {
            Submit(true);
            var continuous = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(_submitted.Units[0].Unit, 7, 8, 9, 100));
            Deliver(1, 100, 100, 0, continuous);
            Success(_receiver.TryApplyLatest(101, Replay));
            Assert.That(LiveValue(), Is.EqualTo(110));
            Assert.That(_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out var remaining), Is.True);
            Assert.That(remaining.Units.Single().Unit, Is.EqualTo(_submitted.Units[1].Unit));
            Assert.That(remaining.Component.Transitions.Single().Aim, Is.EqualTo(31));
            Assert.That(remaining.ClientTick, Is.EqualTo(100));
            Assert.That(_box.ReceiveReceipt(Receipt(1, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
            Assert.That(_receiver.NeedsReconciliation, Is.True);
            Success(_receiver.TryApplyLatest(102, Replay));
            Assert.That(LiveValue(), Is.EqualTo(100), "The same confirmed anchor can be replayed again after an exact outstanding unit is rejected.");
        }

        [Test]
        public void OwnerRetiredInsideParticipantCallbackCannotPublishAppliedProofOrRetireInput()
        {
            Submit(false);
            Deliver(1, 100, 100, 1);
            var oldHead = _state.Head;
            var result = _receiver.TryApplyLatest(101, Replay, () => { _protocolAlive = false; return RuntimeTemporalHistoryResult.Success; });
            Assert.That(result, Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(_state.Head, Is.EqualTo(oldHead));
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.True);
        }

        [Test]
        public void RetainedDecodedPendingSampleRechecksLateConflictingReceiptBeforeConfirmedCommit()
        {
            Submit(false);
            Success(_state.BeginConfirmed(_state.Confirmed, 0, new[] { new RuntimeTemporalStoreRevision(_store, 0) }, out var blocked));
            using (blocked)
            {
                var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(_submitted.Units[0].Unit, 7, 8, 9, 100));
                Deliver(1, 100, 100, 0, consumed);
                Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Busy));
                Assert.That(_clientSamples.IndexedCount, Is.EqualTo(1), "Canonical values were fully decoded before the busy K1 boundary.");
                Assert.That(_state.Confirmed.IsValid, Is.False);
                Assert.That(_box.ReceiveReceipt(Receipt(0, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
            }
            Assert.That(_receiver.RetryPending(1), Is.Zero);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.InvalidSample));
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_decoded, Is.Empty);
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ProtocolOwnerPredicateCannotReenterApplicationOrReviveItsDisposedReceiver(bool retire)
        {
            Submit(false);
            var checks = 0;
            var nested = RuntimeTemporalHistoryResult.Success;
            _onOwnerCheck = () =>
            {
                checks++;
                if (checks > 1)
                    return;
                nested = _receiver.TryApplyLatest(101, Replay);
                if (retire)
                    _receiver.Dispose();
                _onOwnerCheck = null;
            };
            Deliver(1, 100, 100, 1);
            Assert.That(checks, Is.EqualTo(1));
            Assert.That(nested, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(retire ? RuntimeCoherentSampleReceiveCode.StaleOwner : RuntimeCoherentSampleReceiveCode.Decoded));
            Assert.That(_decoded.Count, Is.EqualTo(retire ? 0 : 1));
            Assert.That(_state.Confirmed.IsValid, Is.EqualTo(!retire));
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void ApplyDependencyCallbackCannotReplaceTheAcceptedConfirmedAnchor()
        {
            Submit(false);
            Deliver(1, 100, 100, 1);
            var oldHead = _state.Head;
            var accepted = _state.Confirmed;
            RuntimeTemporalConfirmedHandle unrelated = default;
            var result = _receiver.TryApplyLatest(101, Replay, validateApplyDependencies: _ =>
            {
                Success(_state.BeginConfirmed(_state.Confirmed, 100, new[] { new RuntimeTemporalStoreRevision(_store, 2) }, out var ingest));
                using (ingest)
                {
                    Success(ingest.Set(_component, Value(999)));
                    Success(ingest.CommitConfirmed(out unrelated));
                }
                return RuntimeTemporalHistoryResult.Success;
            });
            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(unrelated.IsValid, Is.True);
            Assert.That(unrelated, Is.Not.EqualTo(accepted));
            Assert.That(_state.Confirmed, Is.EqualTo(unrelated));
            Assert.That(_receiver.Binding.AcceptedConfirmed, Is.EqualTo(accepted));
            Assert.That(_state.Head, Is.EqualTo(oldHead));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingDecodeDependenciesRetryWithinTheOriginalAbsoluteLifetime(bool expire)
        {
            Submit(false);
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.HistoryUnavailable;
            Deliver(1, 100, 100, 1);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.MissingDependencies));
            Assert.That(_decoded, Is.Empty);
            Assert.That(_receiver.RetryPending(9), Is.Zero);
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.Success;
            Assert.That(_receiver.RetryPending(expire ? 10.1 : 9.5), Is.EqualTo(expire ? 0 : 1));
            if (expire)
            {
                Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Expired));
                Assert.That(_receiver.RetainedCount, Is.Zero);
                Assert.That(_decoded, Is.Empty);
            }
            else
                Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void LateOldDeltaIsRetainedAsABaseWithoutRegressingConfirmedOrAppliedCursors()
        {
            Submit(false);
            var first = Deliver(1, 100, 100, 1);
            Deliver(3, 102, 300, 1);
            Success(_receiver.TryApplyLatest(103, Replay));
            var confirmed = _state.Confirmed;
            var head = _state.Head;
            var applied = _receiver.AppliedSample;
            var older = DeliverFromBase(2, 101, 200, 1, first);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Decoded));
            Assert.That(_state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_receiver.AppliedSample, Is.EqualTo(applied));
            Assert.That(_receiver.Binding.AcceptedSample.Sequence, Is.EqualTo(3));
            Assert.That(LiveValue(), Is.EqualTo(300));
            DeliverFromBase(4, 104, 400, 1, older);
            Success(_receiver.TryApplyLatest(105, Replay));
            Assert.That(LiveValue(), Is.EqualTo(400));
            Assert.That(_receiver.AppliedSample.Sequence, Is.EqualTo(4));
        }

        [Test]
        public void FailedReplayPreservesHeadWhileItsConfirmedBaseDecodesTheNextDelta()
        {
            Submit(false);
            var first = Deliver(1, 100, 100, 1);
            var head = _state.Head;
            var firstConfirmed = _state.Confirmed;
            Assert.That(_receiver.TryApplyLatest(101, (_, _) => RuntimeTemporalHistoryResult.InstallFailed), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            DeliverFromBase(2, 106, 200, 1, first);
            Assert.That(_state.Confirmed.Version, Is.GreaterThan(firstConfirmed.Version));
            Assert.That(_state.Head, Is.EqualTo(head));
            Success(_receiver.TryApplyLatest(107, Replay));
            Assert.That(LiveValue(), Is.EqualTo(200));
            Assert.That(_decoded.Count, Is.EqualTo(2));
            Assert.That(_applied.Count, Is.EqualTo(1));
        }

        [Test]
        public void FailedNativeParticipantRollsBackCmsAndDoesNotRetirePrediction()
        {
            Submit(false);
            Deliver(1, 100, 100, 1);
            var head = _state.Head;
            var confirmed = _state.Confirmed;
            Assert.That(_receiver.TryApplyLatest(101, Replay, () => RuntimeTemporalHistoryResult.InstallFailed), Is.EqualTo(RuntimeTemporalHistoryResult.InstallFailed));
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_state.Confirmed, Is.EqualTo(confirmed));
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
        }

        [Test]
        public void StoreObserversSeeInputRetiredAtTheSameCommittedHead()
        {
            Submit(false);
            Assert.That(_box.ReceiveReceipt(Receipt(0)), Is.True);
            Deliver(1, 100, 100, 1);
            var observed = 0;
            _store.DirtyPublishCompleted += publication =>
            {
                observed++;
                Assert.That(_receiver.AppliedHead, Is.EqualTo(_state.Head));
                Assert.That(_box.RetainedUnitCount, Is.Zero);
                Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.False);
                Assert.That(LiveValue(), Is.EqualTo(100));
            };
            Success(_receiver.TryApplyLatest(101, Replay));
            Assert.That(observed, Is.EqualTo(1));
        }

        [Test]
        public void RetirementInsideValueDecodeReleasesTheDetachedNewLeaseAndProofMetadata()
        {
            Submit(false);
            _onDecode = _receiver.Dispose;
            Deliver(1, 100, 100, 1);
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.StaleOwner));
            Assert.That(_decoded, Is.Empty);
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            // TearDown verifies the shared byte budget and pin count return exactly to zero.
        }

        [Test]
        public void RetirementInsideDecodedCallbackPreservesTheActiveReplayAnchorAndExternalPins()
        {
            Submit(false);
            RuntimeCoherentSampleLease retained = null;
            _receiver.DecodedProof += proof =>
            {
                Success(_clientSamples.TryRead(proof.Sample, proof.ManifestHash, out retained));
                Own(retained);
                Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, proof.Sample.Sequence), _deliveryTime), Is.True);
            };
            var source = Deliver(1, 100, 100, 1);
            Assert.That(_receiver.RetiredThrough, Is.EqualTo(1));
            Assert.That(_clientSamples.RetiredThrough, Is.EqualTo(1));
            Assert.That(_clientSamples.TryRead(source.Frame.Manifest.Sample, source.Frame.Manifest.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(_clientSamples.TryStoreDecoded(source.Frame.Manifest, source.Frame.ReferenceMap, new[] { source.Frame.ComponentAt(0) }, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(_receiver.RetainedCount, Is.Zero);
            Success(retained.TryRetain(out var operation));
            using (operation)
                Assert.That(operation.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(StoreRef(), _live.InstanceId).Grid.x, Is.EqualTo(100));
            Assert.That(_receiver.Receive(_lastFragments[0], 0).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.StaleStream));
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Success(_receiver.TryApplyLatest(101, Replay));
            Assert.That(LiveValue(), Is.EqualTo(100));
            Assert.That(_applied.Count, Is.EqualTo(1));
        }

        [Test]
        public void ALongSuccessfulStreamReclaimsRetiredPinsWithoutApplyingOrLosingItsLatestAnchor()
        {
            Submit(false);
            long steadyBytes = 0;
            for (ulong sequence = 1; sequence <= 80; sequence++)
            {
                Deliver(sequence, 100 + sequence, checked((int)sequence), 1).Dispose();
                Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, sequence), _deliveryTime), Is.True);
                Assert.That(_receiver.RetainedCount, Is.Zero);
                if (sequence == 20)
                    steadyBytes = _budget.RetainedBytes;
            }
            Assert.That(_budget.RetainedBytes, Is.LessThanOrEqualTo(steadyBytes + 4096));
            Assert.That(_receiver.Binding.AcceptedSample.Sequence, Is.EqualTo(80));
            Assert.That(_recoveries, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Success(_receiver.TryApplyLatest(181, Replay));
            Assert.That(LiveValue(), Is.EqualTo(80));
        }

        [Test]
        public void DependencyReadinessIsRecheckedAfterDecodedValuesWaitAtTheK1Boundary()
        {
            Submit(false);
            Success(_state.BeginConfirmed(_state.Confirmed, 0, new[] { new RuntimeTemporalStoreRevision(_store, 0) }, out var blocked));
            using (blocked)
            {
                Deliver(1, 100, 100, 1);
                Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Busy));
                Assert.That(_clientSamples.IndexedCount, Is.EqualTo(1));
                _decodeDependencies = _ => RuntimeTemporalHistoryResult.HistoryUnavailable;
            }
            Assert.That(_receiver.RetryPending(1), Is.Zero);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.MissingDependencies));
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_decoded, Is.Empty);
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.Success;
            Assert.That(_receiver.RetryPending(1.25), Is.EqualTo(1));
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
        }

        [Test]
        public void DependencyRevokedByResourceRetentionIsFencedAtTheFinalConfirmedTransfer()
        {
            Submit(false);
            _lifecycle.OnRetain = (definition, components) => _decodeDependencies = manifest => RuntimeTemporalHistoryResult.HistoryUnavailable;
            Deliver(1, 100, 100, 1);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.MissingDependencies));
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_state.HasOpenOperation, Is.False);
            Assert.That(_decoded, Is.Empty);
            Assert.That(_applied, Is.Empty);
            _lifecycle.OnRetain = null;
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.Success;
            Assert.That(_receiver.RetryPending(1), Is.EqualTo(1));
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void IncompleteAssemblyExpirationRequestsRecoveryWithoutRefreshingItsFirstFragmentDeadline()
        {
            Submit(false);
            _skipDelivery = true;
            Deliver(1, 100, 100, 1);
            Assert.That(_lastFragments.Count, Is.GreaterThan(1));
            _receiver.Receive(_lastFragments[0], 0);
            Assert.That(_receiver.RetryPending(9), Is.Zero);
            _receiver.Receive(_lastFragments[0], 9.9);
            Assert.That(_recoveries, Is.Empty);
            _receiver.RetryPending(10);
            Assert.That(_recoveries.Count, Is.EqualTo(1));
            Assert.That(_recoveries[0].Reason, Is.EqualTo(RuntimeCoherentSampleRecoveryReason.AssemblyExpired));
            Assert.That(_decoded, Is.Empty);
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
        }

        [Test]
        public void RecoveryRetriesKeepOneIdentityAndStopAtTheExplicitRequestLimit()
        {
            Submit(false);
            _skipDelivery = true;
            var baseline = Deliver(1, 100, 100, 1);
            _skipDelivery = false;
            DeliverFromBase(2, 101, 200, 1, baseline);
            Assert.That(_recoveries.Count, Is.EqualTo(1));
            _receiver.RetryPending(0.1);
            Assert.That(_recoveries.Count, Is.EqualTo(1));
            _receiver.RetryPending(0.25);
            _receiver.RetryPending(0.5);
            _receiver.RetryPending(0.75);
            Assert.That(_recoveries.Count, Is.EqualTo(4));
            Assert.That(_recoveries.All(value => value.RequestId == _recoveries[0].RequestId && value.Reason == RuntimeCoherentSampleRecoveryReason.MissingBase), Is.True);
            _receiver.RetryPending(1);
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.WindowExceeded));
            Assert.That(_box.IsActive, Is.True);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void FreshAbsoluteBeforeItsReliableFloorCompletesRecoveryWithoutPublishingTheHead()
        {
            Submit(false);
            _skipDelivery = true;
            var baseline = Deliver(1, 100, 100, 1);
            _skipDelivery = false;
            DeliverFromBase(2, 101, 200, 1, baseline);
            Assert.That(_receiver.IsRecovering, Is.True);
            var request = _recoveries.Single();
            Deliver(3, 102, 300, 1);
            Assert.That(_receiver.IsRecovering, Is.True, "An in-flight absolute alone does not attest the server recovery barrier.");
            Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 2, request.RequestId), 0), Is.True);
            Assert.That(_receiver.IsRecovering, Is.False);
            Assert.That(_receiver.Binding.AcceptedSample.Sequence, Is.EqualTo(3));
            Assert.That(_receiver.RetainedCount, Is.EqualTo(1));
            Assert.That(_receiver.RetryPending(1), Is.Zero);
            Assert.That(_recoveries.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Success(_receiver.TryApplyLatest(103, Replay));
            Assert.That(LiveValue(), Is.EqualTo(300));
        }

        [Test]
        public void DuePendingRetriesAreBoundedAndFairAcrossSamples()
        {
            Submit(false);
            var attempts = new List<ulong>();
            _decodeDependencies = manifest => { attempts.Add(manifest.Sample.Sequence); return RuntimeTemporalHistoryResult.HistoryUnavailable; };
            Deliver(1, 100, 100, 1);
            Deliver(2, 101, 200, 1);
            Deliver(3, 102, 300, 1);
            Assert.That(attempts.Count, Is.EqualTo(3));
            _receiver.RetryPending(0.1);
            Assert.That(attempts.Count, Is.EqualTo(3));
            _receiver.RetryPending(0.25);
            Assert.That(attempts.Count, Is.EqualTo(5));
            _receiver.RetryPending(0.25);
            Assert.That(attempts.Count, Is.EqualTo(6));
            Assert.That(attempts.Skip(3), Is.EquivalentTo(new ulong[] { 1, 2, 3 }));
            Assert.That(_decoded, Is.Empty);
        }

        [Test]
        public void RefusedCompletedAdmissionNeedsAFreshIdentityInsteadOfResurrectingItsCertificate()
        {
            Submit(false);
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.HistoryUnavailable;
            for (ulong sequence = 1; sequence <= 9; sequence++)
            {
                Deliver(sequence, 100 + sequence, checked((int)sequence), 1);
            }
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.BudgetExceeded));
            var failed = _lastFragments;
            var request = _recoveries.Single();
            Assert.That(request.Reason, Is.EqualTo(RuntimeCoherentSampleRecoveryReason.WindowExceeded));
            Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 8, request.RequestId), 0), Is.True);
            _decodeDependencies = _ => RuntimeTemporalHistoryResult.Success;
            foreach (var fragment in failed)
            {
                _receiver.Receive(fragment, 0);
            }
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Duplicate));
            Assert.That(_decoded, Is.Empty);
            Deliver(10, 110, 1000, 1);
            Assert.That(_receiver.IsRecovering, Is.False);
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void ConflictingImmutableFragmentRetiresTheStreamWithoutReleasingInputTrace()
        {
            Submit(false);
            Deliver(1, 100, 100, 1);
            var original = _lastFragments[0];
            var payload = original.CopyPayload();
            payload[0] ^= 1;
            var conflict = new RuntimeCoherentSampleFragment(original.Sample, original.ManifestHash, original.EncodedHash, original.TotalBytes, original.FragmentBytes, original.Index, payload);
            Assert.That(_receiver.Receive(conflict, 0).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Conflict));
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.ContentConflict));
            Assert.That(_recoveries, Is.Empty);
            Assert.That(_box.IsActive, Is.True);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void DeltaWithIncompatibleClockBoundaryRetiresReceiverAndReleasesPendingAssembly(int field)
        {
            Submit(false);
            var baseline = Deliver(1, 100, 100, 0);
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Decoded));
            _skipDelivery = true;
            var current = DeliverFromBase(2, 101, 101, 0, baseline);
            var encoded = _lastFragments.OrderBy(value => value.Index).SelectMany(value => value.CopyPayload()).ToArray();
            var reader = new CanonicalPatchBinaryReader(encoded);
            var magic = reader.ReadUInt32();
            var version = reader.ReadUInt32();
            var metadata = reader.ReadBytes();
            var values = reader.ReadBytes();
            var proofs = reader.ReadBytes();
            reader.RequireEnd();
            var header = new CanonicalPatchBinaryReader(metadata);
            header.ReadUInt32(); header.ReadUInt32();
            for (var i = 0; i < 5; i++)
            {
                header.ReadUInt64();
            }
            // The exact base identity/hash stay intact; each case violates one subsequent lifetime/clock check.
            var boundaryOffset = header.Position;
            if (field == 0)
                BinaryPrimitives.WriteUInt64LittleEndian(metadata.AsSpan(boundaryOffset, sizeof(ulong)), 70);
            else if (field == 1)
                BinaryPrimitives.WriteUInt64LittleEndian(metadata.AsSpan(boundaryOffset + sizeof(ulong), sizeof(ulong)), 80);
            else if (field == 2)
                BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(boundaryOffset + sizeof(ulong) * 2, sizeof(uint)), 90);
            else
                BinaryPrimitives.WriteUInt64LittleEndian(metadata.AsSpan(boundaryOffset + sizeof(ulong) * 2 + sizeof(uint), sizeof(ulong)), 99);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(magic); writer.WriteUInt32(version); writer.WriteBytes(metadata); writer.WriteBytes(values); writer.WriteBytes(proofs);
            var before = _budget.RetainedBytes;
            foreach (var fragment in RuntimeCoherentSampleFragmenter.Split(current.Frame.Manifest.Sample, current.Frame.Manifest.ManifestHash, writer.ToArray(), 128))
            {
                _receiver.Receive(fragment, 0);
            }
            Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.InvalidSample));
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.ContentConflict));
            Assert.That(_receiver.RetainedCount, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.LessThan(before));
            Assert.That(_decoded.Count, Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void TheOwnerCanExplicitlyRecoverTotalLossWithoutAnAutomaticIdleTimeout()
        {
            Submit(false);
            _receiver.RetryPending(4);
            Assert.That(_recoveries, Is.Empty);
            Assert.That(_receiver.RequestFreshSample(4), Is.True);
            Assert.That(_receiver.RequestFreshSample(3), Is.False);
            Assert.That(_receiver.RequestFreshSample(double.NaN), Is.False);
            var request = _recoveries.Single();
            Assert.That(request.Reason, Is.EqualTo(RuntimeCoherentSampleRecoveryReason.NoProgress));
            Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 0, request.RequestId), 4), Is.True);
            _deliveryTime = 4;
            Deliver(1, 100, 100, 1);
            Assert.That(_receiver.IsRecovering, Is.False);
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AnOldInflightAbsoluteCannotCompleteRecoveryAcrossTheMatchingBarrier(bool freshBeforeFloor)
        {
            Submit(false);
            Assert.That(_receiver.RequestFreshSample(0), Is.True);
            var request = _recoveries.Single();
            Deliver(12, 112, 1200, 1);
            Assert.That(_receiver.IsRecovering, Is.True);
            _skipDelivery = true;
            Deliver(13, 113, 1300, 1);
            _skipDelivery = false;
            var fresh = _lastFragments;
            if (freshBeforeFloor)
            {
                foreach (var fragment in fresh)
                {
                    _receiver.Receive(fragment, 0);
                }
                Assert.That(_receiver.IsRecovering, Is.True);
            }
            Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 12, request.RequestId), 0), Is.True);
            if (!freshBeforeFloor)
            {
                Assert.That(_receiver.IsRecovering, Is.True);
                _receiver.RetryPending(0.25);
                Assert.That(_recoveries.Count, Is.EqualTo(2));
                Assert.That(_recoveries[1].RequestId, Is.EqualTo(request.RequestId));
                foreach (var fragment in fresh)
                {
                    _receiver.Receive(fragment, 0.25);
                }
            }
            Assert.That(_receiver.IsRecovering, Is.False);
            Assert.That(_receiver.Binding.AcceptedSample.Sequence, Is.EqualTo(13));
            Assert.That(_applied, Is.Empty);
            Assert.That(LiveValue(), Is.EqualTo(1));
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
        }

        [Test]
        public void ReentrantCanonicalHashCannotReadmitAnIdentityBelowTheNewCacheFloor()
        {
            Submit(false);
            _skipDelivery = true;
            var source = Deliver(1, 100, 100, 1);
            _onCanonicalWrite = () => { _onCanonicalWrite = null; _clientSamples.RetireThrough(1); };
            Assert.That(_clientSamples.TryStoreDecoded(source.Frame.Manifest, source.Frame.ReferenceMap, new[] { source.Frame.ComponentAt(0) }, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(rejected, Is.Null);
            Assert.That(_clientSamples.RetiredThrough, Is.EqualTo(1));
            Assert.That(_clientSamples.IndexedCount, Is.Zero);
            Assert.That(_decoded, Is.Empty);
            Assert.That(_state.Confirmed.IsValid, Is.False);
        }

        [TestCase("cache")]
        [TestCase("state")]
        [TestCase("binding")]
        public void MaintenanceClosesAReceiverWhoseRequiredOwnerWasDisposed(string owner)
        {
            Submit(false);
            Deliver(1, 100, 100, 1);
            _decodeDependencies = manifest => RuntimeTemporalHistoryResult.HistoryUnavailable;
            Deliver(2, 101, 200, 1);
            var decodedBefore = _decoded.Count;
            var retired = 0;
            _receiver.Retired += () => retired++;
            switch (owner)
            {
                case "cache": _clientSamples.Dispose(); break;
                case "state": _state.Dispose(); break;
                case "binding": _receiver.Binding.Dispose(); break;
                default: throw new ArgumentException(nameof(owner));
            }
            Assert.That(_receiver.RetryPending(1), Is.Zero);
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.OwnerRetired));
            Assert.That(_receiver.RetainedCount, Is.Zero);
            Assert.That(retired, Is.EqualTo(1));
            Assert.That(_receiver.RetryPending(2), Is.Zero);
            Assert.That(retired, Is.EqualTo(1));
            Assert.That(_decoded.Count, Is.EqualTo(decodedBefore));
            Assert.That(_applied, Is.Empty);
            Assert.That(_recoveries, Is.Empty);
            Assert.That(_box.IsActive, Is.True);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        [Test]
        public void CompleteSingleFragmentAfterTheRecoveryDeadlineCannotCommitOrAcknowledge()
        {
            BeginDeadlineRecovery(true);
            _skipDelivery = true;
            Deliver(1, 100, 100, 1);
            var bytes = _lastFragments.OrderBy(value => value.Index).SelectMany(value => value.CopyPayload()).ToArray();
            var first = _lastFragments[0];
            var complete = new RuntimeCoherentSampleFragment(first.Sample, first.ManifestHash, first.EncodedHash, bytes.Length, bytes.Length, 0, bytes);
            Assert.That(_receiver.Receive(complete, 20.1).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.RecoveryRequired));
            AssertExpiredDeadlineRecovery();
            Assert.That(_state.Confirmed.IsValid, Is.False);
            Assert.That(_clientSamples.IndexedCount, Is.Zero);
        }

        [Test]
        public void AFinalFragmentAfterTheRecoveryDeadlineCannotCompleteAnOtherwiseFreshAssembly()
        {
            BeginDeadlineRecovery(true);
            _skipDelivery = true;
            Deliver(1, 100, 100, 1);
            var fragments = _lastFragments;
            Assert.That(fragments.Count, Is.GreaterThan(1));
            for (var index = 0; index < fragments.Count - 1; index++)
            {
                _receiver.Receive(fragments[index], 19.9);
            }
            Assert.That(_receiver.IsDisposed, Is.False);
            Assert.That(_receiver.Receive(fragments[fragments.Count - 1], 20.1).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.RecoveryRequired));
            AssertExpiredDeadlineRecovery();
            Assert.That(_state.Confirmed.IsValid, Is.False);
        }

        [Test]
        public void ADecodedBusySampleCannotCommitFromRetryAfterTheRecoveryDeadline()
        {
            BeginDeadlineRecovery(true);
            Success(_state.BeginConfirmed(_state.Confirmed, 0, new[] { new RuntimeTemporalStoreRevision(_store, 0) }, out var blocked));
            using (blocked)
            {
                _deliveryTime = 19.9;
                Deliver(1, 100, 100, 1);
                Assert.That(_receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Busy));
                Assert.That(_clientSamples.IndexedCount, Is.EqualTo(1));
            }
            Assert.That(_receiver.RetryPending(20.1), Is.Zero);
            AssertExpiredDeadlineRecovery();
            Assert.That(_state.Confirmed.IsValid, Is.False);
        }

        [Test]
        public void ALateMatchingBarrierCannotCompleteRecoveryForAnAlreadyAcceptedAbsolute()
        {
            BeginDeadlineRecovery(false);
            _deliveryTime = 19.9;
            Deliver(1, 100, 100, 1);
            Assert.That(_receiver.IsRecovering, Is.True);
            Assert.That(_decoded.Count, Is.EqualTo(1));
            var confirmed = _state.Confirmed;
            Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 0, _recoveries[0].RequestId), 20.1), Is.False);
            AssertExpiredDeadlineRecovery(1);
            Assert.That(_state.Confirmed, Is.EqualTo(confirmed));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ARecoveryDeadlineWithoutIntermediateMaintenanceExpiresBeforeProcessingOrSendingAgain(bool explicitRequest)
        {
            BeginDeadlineRecovery(false);
            if (explicitRequest)
                Assert.That(_receiver.RequestFreshSample(20.1), Is.False);
            else
                Assert.That(_receiver.RetryPending(20.1), Is.Zero);
            AssertExpiredDeadlineRecovery();
            Assert.That(_recoveries.Count, Is.EqualTo(1), "The deadline expires with attempts still available; it is independent of the request-count limit.");
        }

        private void BeginDeadlineRecovery(bool barrier)
        {
            Submit(false);
            _deadlineHead = _state.Head;
            Assert.That(_receiver.RequestFreshSample(0), Is.True);
            if (barrier)
                Assert.That(_receiver.ReceiveRetirement(new RuntimeCoherentSampleRetirement(_stream, 0, _recoveries[0].RequestId), 0), Is.True);
        }

        private void AssertExpiredDeadlineRecovery(int decodedBeforeExpiry = 0)
        {
            Assert.That(_receiver.IsDisposed, Is.True);
            Assert.That(_receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.WindowExceeded));
            Assert.That(_decoded.Count, Is.EqualTo(decodedBeforeExpiry));
            Assert.That(_applied, Is.Empty);
            Assert.That(_box.IsActive, Is.True);
            Assert.That(_box.TryReadOrigin(_submitted.Origin, out _), Is.True);
            Assert.That(_state.Head, Is.EqualTo(_deadlineHead));
            Assert.That(LiveValue(), Is.EqualTo(1));
        }

        private void Submit(bool orderedSibling)
        {
            var command = new RuntimeInputConsumptionTestCommand { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = 3, Look = 9 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, 31, 100) } };
            var groups = _commands.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.Where(value => orderedSibling || value.Kind == RuntimeInputConsumptionKind.Continuous).ToArray();
            _submitted = _box.Submit(command, 100, 1.25, groups);
            Assert.That(_submitted.Accepted, Is.True);
            Assert.That(_box.BuildPacket(1.5).Ready, Is.True);
        }

        private RuntimeCoherentSampleLease Deliver(ulong sequence, ulong tick, int value, ulong coveredThrough, params RuntimeTickInputUnitConsumption[] sparse) => DeliverFromBase(sequence, tick, value, coveredThrough, null, sparse);

        private RuntimeCoherentSampleLease DeliverFromBase(ulong sequence, ulong tick, int value, ulong coveredThrough, RuntimeCoherentSampleLease baseline, params RuntimeTickInputUnitConsumption[] sparse)
        {
            var identity = new RuntimeCoherentSampleIdentity(_stream, sequence);
            var boundary = new RuntimeCoherentSampleBoundary(7, 8, 9, tick);
            var proof = new RuntimeTickInputConsumptionProof(_box.Binding, identity, boundary, coveredThrough, sparse);
            var proofs = new RuntimeCoherentSampleInputProofSet(identity, boundary, new[] { proof });
            var objects = new[] { new RuntimeCoherentObjectPresence(StoreRef(), _live.InstanceId, 1, RuntimeCoherentPresence.Present) };
            var values = new[] { new RuntimeCoherentSampleValue(new RuntimeCoherentComponentPresence(StoreRef(), _live.InstanceId, 1, 1, RuntimeCoherentPresence.Present), new RuntimeComponentValueSnapshot(_codecs, Value(value))) };
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(StoreRef(), _store.Epoch) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_codecs, references.Context, objects, values);
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            var manifest = new RuntimeCoherentSampleManifest(identity, boundary, sampleBase, _profile, hash, proofs.ProofHash, new[] { new RuntimeCoherentStoreDependency(StoreRef(), sequence) }, objects, values.Select(item => item.Slot).ToArray(), Array.Empty<RuntimeCoherentDependency>());
            Success(_serverSamples.TryStoreDecoded(manifest, references, values, out var sample));
            Own(sample);
            var encoded = _encoder.Encode(sample, baseline, proofs);
            var fragments = RuntimeCoherentSampleFragmenter.Split(identity, manifest.ManifestHash, encoded, 128);
            _lastFragments = fragments;
            foreach (var fragment in fragments.Reverse())
            {
                if (!_skipDelivery)
                    _receiver.Receive(fragment, _deliveryTime);
            }
            return sample;
        }

        private RuntimeTemporalHistoryResult Replay(RuntimeTemporalWorkspace workspace, RuntimeCoherentSampleInputProofSet proofs)
        {
            Assert.That(proofs.TryGet(_box.Binding, out var anchor), Is.True);
            if (!_box.TryReadReplay<RuntimeInputConsumptionTestCommand>(_submitted.Origin, new RuntimeCommandSchemaTestContext(), out var replay, anchor))
                return RuntimeTemporalHistoryResult.Success;
            return workspace.Mutate<RuntimeInputConsumptionAtomTestCommand>(_component, component => component.Grid += new int2(replay.Units.Count * 10, 0));
        }

        private RuntimeTickInputReceiptEnvelope Receipt(int index, RuntimeCommandRejectCode reject = RuntimeCommandRejectCode.None) => new(_submitted.Units[index].Unit, new RuntimeInputReceipt(_submitted.Units[index].Unit.Sequence, 0, reject, null));
        private static RuntimeInputConsumptionAtomTestCommand Value(int value) => new() { Grid = new int2(value, 0) };
        private int LiveValue() => ((RuntimeInputConsumptionAtomTestCommand)_store.TakeRO(_live.InstanceId).GetById(1)).Grid.x;
        private NetStoreRef StoreRef() => new(_store.Id, _store.StoreGeneration);
        private static string Hash() => new('a', 64);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }

    public class RuntimeCoherentPredictionReadProbe : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        public Action OnRead;
        public Action OnWrite;

        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputConsumptionAtomTestCommand value, RuntimePatchCodecContext context)
        {
            base.WriteCanonicalTyped(writer, value, context);
            OnWrite?.Invoke();
        }

        protected override RuntimeInputConsumptionAtomTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            var value = base.ReadCanonicalTyped(reader, context);
            OnRead?.Invoke();
            return value;
        }
    }
}
