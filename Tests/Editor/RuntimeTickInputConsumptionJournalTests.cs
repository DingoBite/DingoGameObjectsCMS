using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoUnityExtensions;
using NUnit.Framework;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Uses emitted codecs as isolated immutable values; executable command types are never installed in a live Store catalog.</summary>
    public class RuntimeTickInputConsumptionJournalTests
    {
        private const string HASH = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private RuntimeCommandSchemaRegistry _schema;
        private RuntimeTickInputServerCoordinator _server;
        private RuntimeTickInputServerRegistration _registration;
        private RuntimeTickInputConsumptionJournal _journal;
        private RuntimeTickInputOutbox _box;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeCoherentSampleCache _cache;
        private GameObject _coroutineParent;
        private Action _onCurrent;
        private readonly List<RuntimeTickInputCompletion> _pending = new();
        private readonly RuntimeCoherentStreamIdentity _stream = new(1, 9, 8, 7);
        private readonly NetStoreRef _store = new("journal-values", 1);

        [SetUp]
        public void SetUp()
        {
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTickInputConsumptionJournalTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _pending.Clear();
            _onCurrent = null;
            _schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            _server = new RuntimeTickInputServerCoordinator(_schema);
            _budget = new RuntimeTemporalHistoryBudget(10_000_000, 64);
            _registration = _server.Register<RuntimeInputConsumptionTestCommand>(Binding(), 37, (component, context, completion) => component.Executor = () => _pending.Add(completion), Accept, unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, 106), new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 10), new RuntimeCommandRatePolicy(10000, 10000), () => { _onCurrent?.Invoke(); return true; });
            _journal = Journal();
            _box = new RuntimeTickInputOutbox(_schema, typeof(RuntimeInputConsumptionTestCommand), new RuntimeCommandSchemaTestContext(), Binding(), new RuntimeTickInputOutboxLimits(64, 64, 1024 * 1024, 64, 1200, 10));
            var codecs = new RuntimePatchCodecRegistry(HASH);
            codecs.Register(new RuntimeInputConsumptionSignalFixtureGenerated_CommandCodec_1());
            var profile = new RuntimeCoherentSampleProfile("journal/noop-cohort", 1, HASH, "canonical", 1, HASH, 1);
            _cache = new RuntimeCoherentSampleCache(codecs, profile, _stream, _budget, 4, 8);
        }

        [TearDown]
        public void TearDown()
        {
            _journal.Dispose();
            _registration.Dispose();
            _server.Dispose();
            _box.Dispose();
            _cache.Dispose();
            if (_coroutineParent != null)
                UnityEngine.Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
            Assert.That(_budget.RetainedBytes, Is.Zero);
        }

        [Test]
        public void LaterRejectIsSparseAndPendingPredecessorNeverAdvancesTheCompletedPrefix()
        {
            Submit();
            _pending[1].Reject(RuntimeCommandRejectCode.ValidationFailed);
            using (var capture = Prepare(1, 105))
            {
                var proof = capture.Proofs.Proofs.Single();
                Assert.That(proof.CoveredThrough, Is.Zero);
                Assert.That(proof.SparseStatuses.Single().Unit.Sequence, Is.EqualTo(2));
                Assert.That(proof.SparseStatuses.Single().Disposition, Is.EqualTo(RuntimeTickInputUnitDisposition.Rejected));
                using var sample = Sample(capture.Proofs);
                Success(capture.MarkCaptured(sample));
            }
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out _), Is.False);
            _pending[0].Processed();
            _server.FlushCompletions();
            using (var capture = Prepare(2, 106))
            {
                Assert.That(capture.Proofs.Proofs.Single().CoveredThrough, Is.EqualTo(2));
                using var sample = Sample(capture.Proofs);
                Success(capture.MarkCaptured(sample));
            }
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out var first), Is.True);
            Assert.That(first.Sequence, Is.EqualTo(2));
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 2), out var rejected), Is.True);
            Assert.That(rejected.Sequence, Is.EqualTo(1));
        }

        [TestCase(0, 1, 106, 0, 2)]
        [TestCase(1, 2, 105, 0, 2)]
        [TestCase(2, 1, 105, 1, 0)]
        [TestCase(1, 0, 106, 1, 0)]
        [TestCase(1, 1, 106, 2, 0)]
        [TestCase(2, 2, 105, 2, 0)]
        public void ProofSelectionPreservesMissingFutureAndRejectedSuccessorBoundaries(int first, int second, int tick, int expectedThrough, int expectedSparse)
        {
            Submit();
            var states = new[] { first, second };
            for (var i = 0; i < states.Length; i++)
            {
                if (states[i] == 1)
                    _pending[i].Processed();
                else if (states[i] == 2)
                    _pending[i].Reject(RuntimeCommandRejectCode.ValidationFailed);
            }
            _server.FlushCompletions();
            using var capture = Prepare(1, (ulong)tick);
            var proof = capture.Proofs.Proofs.Single();
            Assert.That(proof.CoveredThrough, Is.EqualTo((ulong)expectedThrough));
            Assert.That(proof.SparseStatuses.Select(value => value.Unit.Sequence), Is.EqualTo(expectedSparse == 0 ? Array.Empty<ulong>() : new[] { (ulong)expectedSparse }));
            var statuses = expectedSparse == 0 ? Array.Empty<RuntimeTickInputUnitConsumption>() : new[] { states[expectedSparse - 1] == 2 ? RuntimeTickInputUnitConsumption.Rejected(_pending[expectedSparse - 1].Unit.Unit, RuntimeCommandRejectCode.ValidationFailed) : RuntimeTickInputUnitConsumption.Consumed(_pending[expectedSparse - 1].Assignment) };
            var expected = new RuntimeTickInputConsumptionProof(Binding(), proof.Sample, proof.Boundary, (ulong)expectedThrough, statuses);
            Assert.That(proof.ProofHash, Is.EqualTo(expected.ProofHash), "Prefix and sparse selection must retain the exact canonical proof identity.");
            using var sample = Sample(capture.Proofs);
            Success(capture.MarkCaptured(sample));
            for (var i = 0; i < states.Length; i++)
            {
                var sequence = (ulong)i + 1;
                Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), sequence), out _), Is.EqualTo(sequence <= (ulong)expectedThrough || sequence == (ulong)expectedSparse));
            }
        }

        [Test]
        public void LongSparseTailBecomesPrefixWithoutChangingEarlierFirstIncludedSamples()
        {
            for (var origin = 0; origin < 8; origin++)
            {
                var value = new RuntimeInputConsumptionTestCommand { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = origin, Look = 9 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, origin, 100) } };
                Assert.That(_box.Submit(value, 100, 0, _schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units).Accepted, Is.True);
                var authority = new RuntimeCommandAuthority(37, true, generation => generation == 1, 1, target => target.Equals(Binding().Actor));
                Assert.That(_server.Receive(_box.BuildPacket(0.1).Packet, authority, 0, ack => Assert.That(_box.ReceiveOwnershipAck(ack), Is.True), _ => { }, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.Accepted));
            }
            Assert.That(_pending.Count, Is.EqualTo(16));
            foreach (var pending in _pending)
            {
                if (pending.Unit.Unit.Sequence != 6)
                    pending.Processed();
            }
            _server.FlushCompletions();
            using (var first = Prepare(1, 106))
            {
                var proof = first.Proofs.Proofs.Single();
                Assert.That(proof.CoveredThrough, Is.EqualTo(5UL));
                Assert.That(proof.SparseStatuses.Select(value => value.Unit.Sequence), Is.EqualTo(Enumerable.Range(7, 10).Select(value => (ulong)value)));
                using var sample = Sample(first.Proofs);
                Success(first.MarkCaptured(sample));
            }
            _pending.Single(value => value.Unit.Unit.Sequence == 6).Processed();
            _server.FlushCompletions();
            using (var second = Prepare(2, 106))
            {
                var proof = second.Proofs.Proofs.Single();
                Assert.That(proof.CoveredThrough, Is.EqualTo(16UL));
                Assert.That(proof.SparseStatuses, Is.Empty);
                using var sample = Sample(second.Proofs);
                Success(second.MarkCaptured(sample));
            }
            for (ulong sequence = 1; sequence <= 16; sequence++)
            {
                Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), sequence), out var first), Is.True);
                Assert.That(first.Sequence, Is.EqualTo(sequence == 6 ? 2UL : 1UL));
            }
        }

        [Test]
        public void FinalReceiptBeforeAssignedTickCompletionCannotProducePhysicalCoverage()
        {
            Submit();
            foreach (var pending in _pending)
            {
                pending.Processed();
            }
            _server.FlushCompletions();
            using var early = Prepare(1, 105);
            Assert.That(early.Proofs.Proofs.Single().CoveredThrough, Is.Zero);
            Assert.That(early.Proofs.Proofs.Single().SparseStatuses, Is.Empty);
            Assert.That(_journal.FactCount, Is.EqualTo(2));
        }

        [Test]
        public void CancelledCaptureAndWrongManifestNeverClaimFirstIncludedSample()
        {
            Submit();
            _pending[0].Processed();
            _server.FlushCompletions();
            using (var cancelled = Prepare(1, 106))
            {
                Assert.That(cancelled.Proofs.Proofs.Single().CoveredThrough, Is.EqualTo(1));
            }
            Assert.That(_journal.IsSealed, Is.False);
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out _), Is.False);
            using var capture = Prepare(1, 106);
            var other = new RuntimeCoherentSampleInputProofSet(new RuntimeCoherentSampleIdentity(_stream, 2), capture.Proofs.Boundary, Array.Empty<RuntimeTickInputConsumptionProof>());
            using var wrong = Sample(other);
            Assert.That(capture.MarkCaptured(wrong), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(capture.IsCurrent, Is.True);
            Assert.That(_journal.IsSealed, Is.False);
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out _), Is.False);
        }

        [Test]
        public void NewTerminalFactInvalidatesPreparedCaptureBeforeItsCommit()
        {
            Submit();
            _pending[0].Processed();
            _server.FlushCompletions();
            using var capture = Prepare(1, 106);
            using var sample = Sample(capture.Proofs);
            _pending[1].Reject(RuntimeCommandRejectCode.ValidationFailed);
            Assert.That(capture.IsCurrent, Is.False);
            Assert.That(capture.MarkCaptured(sample), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out _), Is.False);
        }

        [Test]
        public void RetiredRegistrationCannotCertifyItsOldPreparedCapture()
        {
            Submit();
            using var capture = Prepare(1, 106);
            using var sample = Sample(capture.Proofs);
            _registration.Dispose();
            Assert.That(capture.IsCurrent, Is.False);
            Assert.That(capture.MarkCaptured(sample), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOperation));
            Assert.That(_journal.BindingCount, Is.Zero);
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
        }

        [Test]
        public void ForeignCoordinatorRegistrationCannotAttachEvenWithTheSameBindingIdentity()
        {
            using var foreign = new RuntimeTickInputServerCoordinator(_schema);
            using var registration = Registration(foreign, Binding());
            Assert.That(_journal.Register(registration), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            _journal.Dispose();
            _journal = new RuntimeTickInputConsumptionJournal(_server, _stream, _budget, new RuntimeTickInputConsumptionJournalLimits(4, 64, 4));
            Assert.That(_journal.Register(registration), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_journal.BindingCount, Is.Zero);
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [Test]
        public void RegistrationWithAlreadyAdmittedInputsCannotStartANewJournal()
        {
            Submit();
            _journal.Dispose();
            _journal = new RuntimeTickInputConsumptionJournal(_server, _stream, _budget, new RuntimeTickInputConsumptionJournalLimits(4, 64, 4));
            Assert.That(_journal.Register(_registration), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_journal.BindingCount, Is.Zero);
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
        }

        [Test]
        public void FirstSuccessfulCaptureSealsTheRosterAndLaterEnrollmentFailsTheCohort()
        {
            using (var capture = Prepare(1, 106))
            using (var sample = Sample(capture.Proofs))
            {
                Assert.That(_journal.IsSealed, Is.False);
                Success(capture.MarkCaptured(sample));
            }
            Assert.That(_journal.IsSealed, Is.True);
            Assert.That(_journal.Register(_registration), Is.EqualTo(RuntimeTemporalHistoryResult.AlreadyEnrolled));
            using var next = Registration(_server, Binding(5));
            var failed = new List<RuntimeTemporalHistoryResult>();
            _journal.Failed += failed.Add;
            Assert.That(_journal.Register(next), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_journal.BindingCount, Is.EqualTo(1));
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_journal.PrepareCapture(new RuntimeCoherentSampleIdentity(_stream, 2), new RuntimeCoherentSampleBoundary(7, 8, 9, 107), out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            _registration.Dispose();
            Assert.That(failed, Is.EqualTo(new[] { RuntimeTemporalHistoryResult.StaleBinding }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RegisteredRetirementInvalidatesTheWholeCohortExactlyOnce(bool captured)
        {
            if (captured)
            {
                using var capture = Prepare(1, 106);
                using var sample = Sample(capture.Proofs);
                Success(capture.MarkCaptured(sample));
            }
            var failed = new List<RuntimeTemporalHistoryResult>();
            _journal.Failed += failed.Add;
            _registration.Dispose();
            _registration.Dispose();
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(_journal.PrepareCapture(new RuntimeCoherentSampleIdentity(_stream, 2), new RuntimeCoherentSampleBoundary(7, 8, 9, 107), out _), Is.EqualTo(RuntimeTemporalHistoryResult.StaleBinding));
            Assert.That(failed, Is.EqualTo(new[] { RuntimeTemporalHistoryResult.StaleBinding }));
        }

        [Test]
        public void FailureOwnerMayDisposeTheJournalWithoutLeakingThePreparedCapture()
        {
            using var capture = Prepare(1, 106);
            using var sample = Sample(capture.Proofs);
            var calls = 0;
            _journal.Failed += result =>
            {
                calls++;
                _journal.Dispose();
            };
            _registration.Dispose();
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(capture.IsCurrent, Is.False);
            Assert.That(capture.MarkCaptured(sample), Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_journal.BindingCount, Is.Zero);
        }

        [Test]
        public void BoundedMappingHistoryPrunesOldFactsWithoutLosingItsTerminalPrefix()
        {
            _journal.Dispose();
            _journal = Journal(maxSamples: 1);
            Submit();
            foreach (var pending in _pending)
            {
                pending.Processed();
            }
            _server.FlushCompletions();
            using (var first = Prepare(1, 106))
            using (var sample = Sample(first.Proofs))
            {
                Success(first.MarkCaptured(sample));
            }
            using (var second = Prepare(2, 106))
            using (var sample = Sample(second.Proofs))
            {
                Success(second.MarkCaptured(sample));
            }
            Assert.That(_journal.FactCount, Is.Zero);
            Assert.That(_journal.TryGetFirstIncluded(new RuntimeTickInputUnitIdentity(Binding(), 1), out _), Is.False);
            using var next = Prepare(3, 107);
            Assert.That(next.Proofs.Proofs.Single().CoveredThrough, Is.EqualTo(2));
        }

        [Test]
        public void ExhaustedFactBudgetFailsExplicitlyInsteadOfDroppingATerminalHole()
        {
            _journal.Dispose();
            _journal = Journal(maxFacts: 1);
            var failed = new List<RuntimeTemporalHistoryResult>();
            _journal.Failed += failed.Add;
            Submit();
            _pending[1].Reject(RuntimeCommandRejectCode.ValidationFailed);
            _pending[0].Processed();
            _server.FlushCompletions();
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(_journal.PrepareCapture(new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 8, 9, 106), out _), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            _registration.Dispose();
            Assert.That(_journal.Failure, Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(failed, Is.EqualTo(new[] { RuntimeTemporalHistoryResult.BudgetExceeded }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OwnerPredicateRetiringJournalCannotRegisterOrPrepareAfterRetirement(bool register)
        {
            if (register)
            {
                _journal.Dispose();
                _journal = new RuntimeTickInputConsumptionJournal(_server, _stream, _budget, new RuntimeTickInputConsumptionJournalLimits(4, 64, 4));
            }
            _onCurrent = _journal.Dispose;
            var result = register ? _journal.Register(_registration) : _journal.PrepareCapture(new RuntimeCoherentSampleIdentity(_stream, 1), new RuntimeCoherentSampleBoundary(7, 8, 9, 106), out _);
            Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_journal.BindingCount, Is.Zero);
            Assert.That(_journal.FactCount, Is.Zero);
        }

        private RuntimeTickInputConsumptionJournal Journal(int maxFacts = 64, int maxSamples = 4)
        {
            var journal = new RuntimeTickInputConsumptionJournal(_server, _stream, _budget, new RuntimeTickInputConsumptionJournalLimits(4, maxFacts, maxSamples));
            Success(journal.Register(_registration));
            return journal;
        }

        private void Submit()
        {
            var value = new RuntimeInputConsumptionTestCommand { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = 3, Look = 9 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(RuntimeInputConsumptionTestTransitionKind.Press, 31, 100) } };
            Assert.That(_box.Submit(value, 100, 0, _schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units).Accepted, Is.True);
            var authority = new RuntimeCommandAuthority(37, true, generation => generation == 1, 1, target => target.Equals(Binding().Actor));
            Assert.That(_server.Receive(_box.BuildPacket(0.1).Packet, authority, 0, _ => { }, _ => { }, () => true), Is.EqualTo(RuntimeTickInputReceiveResult.Accepted));
            Assert.That(_pending.Count, Is.EqualTo(2));
        }

        private RuntimeTickInputProofCapture Prepare(ulong sequence, ulong tick)
        {
            Success(_journal.PrepareCapture(new RuntimeCoherentSampleIdentity(_stream, sequence), new RuntimeCoherentSampleBoundary(7, 8, 9, tick), out var capture));
            return capture;
        }

        private RuntimeCoherentSampleLease Sample(RuntimeCoherentSampleInputProofSet proofs)
        {
            var objects = Array.Empty<RuntimeCoherentObjectPresence>();
            var values = Array.Empty<RuntimeCoherentSampleValue>();
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(_store, 1) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_cache.Codecs, references.Context, objects, values);
            var manifest = new RuntimeCoherentSampleManifest(proofs.Sample, proofs.Boundary, new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), _cache.Profile, hash, proofs.ProofHash, new[] { new RuntimeCoherentStoreDependency(_store, 0) }, objects, Array.Empty<RuntimeCoherentComponentPresence>(), Array.Empty<RuntimeCoherentDependency>());
            Success(_cache.TryStoreDecoded(manifest, references, values, out var sample));
            return sample;
        }

        private static RuntimeCommandRejectCode Accept(in RuntimeInputConsumptionTestCommand component, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;
        private static RuntimeTickInputServerRegistration Registration(RuntimeTickInputServerCoordinator server, RuntimeTickInputBindingIdentity binding) => server.Register<RuntimeInputConsumptionTestCommand>(binding, 37, (component, context, completion) => component.Executor = () => { }, Accept, unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, 106), new RuntimeTickInputServerPolicy(64, 64, 1024 * 1024, 256, 10), new RuntimeCommandRatePolicy(10000, 10000), () => true);
        private static RuntimeTickInputBindingIdentity Binding(ulong registrationEpoch = 4) => new(1, 2, 3, registrationEpoch, new NetObjectRef(new NetStoreRef("journal-actor", 1), 7), 1);
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}
