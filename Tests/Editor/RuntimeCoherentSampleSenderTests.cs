using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleSenderRetiringCodec : RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1
    {
        public Action BeforeWrite;
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputConsumptionAtomTestCommand value, RuntimePatchCodecContext context)
        {
            BeforeWrite?.Invoke();
            base.WriteCanonicalTyped(writer, value, context);
        }
    }

    public class RuntimeCoherentSampleSenderTests
    {
        private readonly List<IDisposable> _owned = new();
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimePatchCodecRegistry _registry;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeCoherentSampleCache _cache;
        private RuntimeCoherentSampleCodec _codec;
        private RuntimeCoherentSampleSender _sender;
        private readonly RuntimeCoherentStreamIdentity _stream = new(1, 2, 3, 4);
        private readonly NetStoreRef _store = new(new FixedString32Bytes("sender"), 1);
        private readonly RuntimeCoherentSampleRecoveryLimits _recoveryLimits = new(4, 2, 0.5, 5);

        [SetUp]
        public void SetUp() => Initialize(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());

        [TearDown]
        public void TearDown()
        {
            Clear();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void OnlyAnExactPreviouslyOfferedSampleCanSelectTheDecodeBase()
        {
            var frame = Frame(1, out var inputs);
            var proof = Decoded(frame);
            Assert.That(_sender.ReceiveDecoded(proof), Is.EqualTo(RuntimeCoherentSampleProofResult.UnknownSample));
            Assert.That(_sender.TryReadAcknowledgedBase(out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            var fragments = new List<RuntimeCoherentSampleFragment>();
            Assert.That(_sender.SendCompleted(frame, inputs, 256, fragments.Add), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(fragments, Is.Not.Empty);
            Assert.That(_sender.ReceiveDecoded(new RuntimeCoherentDecodedProof(proof.Sample, new string('b', 64))), Is.EqualTo(RuntimeCoherentSampleProofResult.Conflict));
            Assert.That(_sender.LatestDecoded.IsValid, Is.False);
            Assert.That(_sender.ReceiveDecoded(proof), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.ReceiveDecoded(proof), Is.EqualTo(RuntimeCoherentSampleProofResult.Duplicate));
            Assert.That(_sender.TryReadAcknowledgedBase(out var baseline), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            using (baseline)
            {
                Assert.That(baseline.Frame.Manifest.Sample, Is.EqualTo(proof.Sample));
            }
        }

        [Test]
        public void AppliedBeforeDecodedDoesNotSelectOrImplyADecodeBase()
        {
            var frame = Frame(1, out var inputs);
            Send(frame, inputs);
            Assert.That(_sender.ReceiveApplied(Applied(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.LatestApplied.Sample.Sequence, Is.EqualTo(1));
            Assert.That(_sender.LatestDecoded.IsValid, Is.False);
            Assert.That(_sender.TryReadAcknowledgedBase(out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.TryReadAcknowledgedBase(out var baseline), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            baseline.Dispose();
        }

        [Test]
        public void DeltaUsesTheEarlierAcknowledgedRetainedBaseAndRoundTripsItsSealedManifest()
        {
            var first = Frame(1, out var firstInputs);
            Send(first, firstInputs);
            var delta = Frame(2, out var secondInputs, first, 20);
            Assert.That(_sender.SendCompleted(delta, secondInputs, 256, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.BaselineMismatch));
            _sender.ReceiveDecoded(Decoded(first));
            var parts = new List<RuntimeCoherentSampleFragment>();
            Assert.That(_sender.SendCompleted(delta, secondInputs, 256, parts.Add), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            using var assembler = new RuntimeCoherentSampleAssembler(_stream, _budget, new RuntimeCoherentSampleAssemblyLimits(8, 4, 100_000, 1024, 10));
            RuntimeCoherentSampleAssemblyLease assembled = null;
            foreach (var part in parts)
            {
                assembler.Receive(part, 0, out assembled);
            }
            using (assembled)
            {
                Assert.That(_codec.ReadHeader(assembled.CopyPayload()).SampleBase.Sample, Is.EqualTo(first.Frame.Manifest.Sample));
                Assert.That(_codec.ReadManifest(assembled.CopyPayload(), first).ManifestHash, Is.EqualTo(delta.Frame.Manifest.ManifestHash));
            }
        }

        [Test]
        public void ReentrantAcknowledgementsSeeTheEmissionBeforeItsFirstOutputCallback()
        {
            var frame = Frame(1, out var inputs);
            var callbacks = 0;
            Assert.That(_sender.SendCompleted(frame, inputs, 128, _ =>
            {
                if (callbacks++ != 0)
                    return;
                Assert.That(_sender.ReceiveApplied(Applied(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
                Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
                Assert.That(_sender.SendCompleted(frame, inputs, 128, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Busy));
            }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(callbacks, Is.GreaterThan(1));
            Assert.That(_sender.LatestDecoded.Sample.Sequence, Is.EqualTo(1));
            Assert.That(_sender.LatestApplied.Sample.Sequence, Is.EqualTo(1));
        }

        [Test]
        public void AFirstFragmentAuthorizationFailureDoesNotOfferOrAcknowledgeThePendingCertificate()
        {
            var frame = Frame(1, out var inputs);
            var authorizations = 0;
            Assert.That(_sender.BindProtocolOwner(() => true, _ =>
            {
                if (++authorizations != 3)
                    return true;
                Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.UnknownSample));
                Assert.That(_sender.ReceiveApplied(Applied(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.UnknownSample));
                return false;
            }), Is.True);
            var bytes = _budget.RetainedBytes;
            var pins = _budget.ActiveReadLeases;
            Assert.That(_sender.SendCompleted(frame, inputs, 128, _ => Assert.Fail("Authorization failed before the first fragment was offered.")), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Assert.That(_sender.LatestDecoded.IsValid, Is.False);
            Assert.That(_sender.LatestApplied.IsValid, Is.False);
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(pins));
            Send(frame, inputs);
            Assert.That(_sender.EmittedCount, Is.EqualTo(1), "A never-offered sample may be retried after authorization becomes ready.");
        }

        [Test]
        public void OwnerPredicateReentryCannotStartAnotherSendOrRecursivelyEvaluateItsOwner()
        {
            var frame = Frame(1, out var inputs);
            _sender.Dispose();
            var nestedSend = RuntimeCoherentSampleSendResult.Sent;
            var nestedRead = RuntimeTemporalHistoryResult.Success;
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(16), _recoveryLimits, () =>
            {
                nestedSend = _sender.SendCompleted(frame, inputs, 128, _ => Assert.Fail("The owner predicate cannot start a nested send."));
                nestedRead = _sender.TryReadAcknowledgedBase(out _);
                return true;
            }));
            Send(frame, inputs);
            Assert.That(nestedSend, Is.EqualTo(RuntimeCoherentSampleSendResult.Busy));
            Assert.That(nestedRead, Is.EqualTo(RuntimeTemporalHistoryResult.StaleOwner));
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
        }

        [Test]
        public void AuthorizationCannotEmitAPendingCertificatePrunedByReentrantNewerAcknowledgements()
        {
            var newer = Frame(5, out var newerInputs);
            var older = Frame(2, out var olderInputs);
            var olderAuthorizations = 0;
            Assert.That(_sender.BindProtocolOwner(() => true, manifest =>
            {
                if (manifest.Sample.Sequence != 2 || ++olderAuthorizations != 3)
                    return true;
                Assert.That(_sender.ReceiveDecoded(Decoded(newer)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
                Assert.That(_sender.ReceiveApplied(Applied(newer)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
                return true;
            }), Is.True);
            Send(newer, newerInputs);
            Assert.That(_sender.SendCompleted(older, olderInputs, 128, _ => Assert.Fail("A certificate pruned by the authorization callback cannot be offered.")), Is.EqualTo(RuntimeCoherentSampleSendResult.Stale));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(4));
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
            Assert.That(_sender.ReceiveDecoded(Decoded(older)), Is.EqualTo(RuntimeCoherentSampleProofResult.Stale));
        }

        [Test]
        public void AcknowledgementCursorsDoNotRegressAndOldCertificatesRetireOnlyAfterBothAdvance()
        {
            var first = Frame(1, out var firstInputs);
            var second = Frame(2, out var secondInputs);
            var third = Frame(3, out var thirdInputs);
            Send(first, firstInputs); Send(second, secondInputs); Send(third, thirdInputs);
            _sender.ReceiveDecoded(Decoded(third));
            Assert.That(_sender.ReceiveDecoded(Decoded(first)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.LatestDecoded.Sample.Sequence, Is.EqualTo(3));
            Assert.That(_sender.RetiredThrough, Is.Zero);
            _sender.ReceiveApplied(Applied(second));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(1));
            Assert.That(_sender.ReceiveApplied(Applied(first)), Is.EqualTo(RuntimeCoherentSampleProofResult.Stale));
            _sender.ReceiveApplied(Applied(third));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(2));
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
        }

        [Test]
        public void AnUndecodedSuccessorProtectsItsExactBaseFromTheRetirementFloor()
        {
            var first = Frame(1, out var firstInputs);
            var firstBorrowed = first.Frame;
            Send(first, firstInputs);
            _sender.ReceiveDecoded(Decoded(first));
            var delta = Frame(10, out var deltaInputs, first, 10);
            Send(delta, deltaInputs);
            var newer = Frame(5, out var newerInputs);
            Send(newer, newerInputs);
            _sender.ReceiveDecoded(Decoded(newer));
            _sender.ReceiveApplied(Applied(newer));
            Assert.That(_sender.RetiredThrough, Is.Zero, "The scalar floor cannot abandon the decode base of an allowed newer delta.");
            first.Dispose();
            for (ulong sequence = 20; sequence < 25; sequence++)
            {
                Frame(sequence, out _).Dispose();
            }
            Assert.That(_cache.TryRead(new RuntimeCoherentSampleIdentity(_stream, 1), delta.Frame.Manifest.Base.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(firstBorrowed.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion.x, Is.EqualTo(1));
            Assert.That(_cache.RetainedCount, Is.GreaterThan(_cache.IndexedCount), "The emitted delta's independent base pin must survive old index/certificate eviction.");
            Assert.That(_sender.ReceiveDecoded(Decoded(delta)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(4), "After complete decode the successor no longer depends on its old base.");
        }

        [Test]
        public void DuplicateEmissionDoesNotRepeatTransportAndConflictingIdentityRetiresTheSender()
        {
            var first = Frame(1, out var inputs);
            Send(first, inputs);
            Assert.That(_sender.SendCompleted(first, inputs, 256, _ => Assert.Fail("A duplicate must not emit another transport copy.")), Is.EqualTo(RuntimeCoherentSampleSendResult.Duplicate));
            var other = Own(new RuntimeCoherentSampleCache(_registry, _profile, _stream, _budget, 2, 8));
            var conflict = Frame(1, out var conflictInputs, value: 99, cache: other);
            Assert.That(_sender.SendCompleted(conflict, conflictInputs, 256, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.Conflict));
            Assert.That(_sender.IsDisposed, Is.True);
            Assert.That(_sender.EmittedCount, Is.Zero);
        }

        [Test]
        public void RetirementInsideAnOutputCallbackFencesTheRemainingFragmentsAndLateProofs()
        {
            var frame = Frame(1, out var inputs);
            var calls = 0;
            Assert.That(_sender.SendCompleted(frame, inputs, 64, _ => { calls++; _sender.Dispose(); }), Is.EqualTo(RuntimeCoherentSampleSendResult.Retired));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Retired));
        }

        [Test]
        public void AThrowingDomainRetirementObserverCannotSuppressTheFollowingProtocolObserver()
        {
            var notifications = 0;
            var observed = RuntimeCoherentSampleRetirementReason.OwnerRetired;
            _sender.Retired += _ => throw new InvalidOperationException("Injected coherent sender retirement observer failure");
            _sender.Retired += reason => { notifications++; observed = reason; };
            LogAssert.Expect(LogType.Exception, new Regex("Injected coherent sender retirement observer failure"));
            _sender.Retire(RuntimeCoherentSampleRetirementReason.AuthorizationChanged);
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(observed, Is.EqualTo(RuntimeCoherentSampleRetirementReason.AuthorizationChanged));
            Assert.That(_sender.IsDisposed, Is.True);
            _sender.Dispose();
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void RetirementDuringGeneratedEncodingCannotPublishAnEmission()
        {
            Clear();
            var codec = new RuntimeCoherentSampleSenderRetiringCodec();
            Initialize(codec);
            var frame = Frame(1, out var inputs);
            codec.BeforeWrite = _sender.Dispose;
            Assert.That(_sender.SendCompleted(frame, inputs, 256, _ => Assert.Fail("A retired owner cannot offer encoded bytes.")), Is.EqualTo(RuntimeCoherentSampleSendResult.Retired));
            Assert.That(_sender.EmittedCount, Is.Zero);
        }

        [Test]
        public void ProtocolBindingIsOneUseAndItsAuthorizationCannotBeBypassedByDirectSenderCalls()
        {
            var authorized = false;
            Assert.That(_sender.BindProtocolOwner(() => true, _ => authorized), Is.True);
            Assert.That(_sender.BindProtocolOwner(() => true, _ => true), Is.False);
            var frame = Frame(1, out var inputs);
            Assert.That(_sender.SendCompleted(frame, inputs, 256, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            authorized = true;
            Send(frame, inputs);
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
        }

        [Test]
        public void LimitsAndProofMismatchDoNotCreateFalseEmissionsOrConsumePins()
        {
            _sender.Dispose();
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(1), _recoveryLimits, () => true));
            var first = Frame(1, out var firstInputs);
            var second = Frame(2, out var secondInputs);
            Assert.That(_sender.SendCompleted(first, secondInputs, 256, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.InvalidSample));
            Assert.That(_sender.SendCompleted(first, firstInputs, 0, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.TransportUnavailable));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Send(first, firstInputs);
            var held = _budget.ActiveReadLeases;
            Assert.That(_sender.SendCompleted(second, secondInputs, 256, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.BudgetExceeded));
            Assert.That(_budget.ActiveReadLeases, Is.EqualTo(held));
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
        }

        [Test]
        public void WrongSessionFutureAndDefaultProofsDoNotAdvanceAnyCursor()
        {
            var frame = Frame(1, out var inputs);
            Send(frame, inputs);
            Assert.That(_sender.ReceiveDecoded(default), Is.EqualTo(RuntimeCoherentSampleProofResult.InvalidProof));
            Assert.That(_sender.ReceiveApplied(new RuntimeCoherentAppliedProof(new RuntimeCoherentSampleIdentity(_stream, 2), frame.Frame.Manifest.ManifestHash)), Is.EqualTo(RuntimeCoherentSampleProofResult.UnknownSample));
            Assert.That(_sender.ReceiveDecoded(new RuntimeCoherentDecodedProof(new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(2, 2, 3, 4), 1), frame.Frame.Manifest.ManifestHash)), Is.EqualTo(RuntimeCoherentSampleProofResult.InvalidProof));
            Assert.That(_sender.LatestDecoded.IsValid, Is.False);
            Assert.That(_sender.LatestApplied.IsValid, Is.False);
        }

        [Test]
        public void RecoveryContractsRejectDefaultUnknownAndUnboundedLifetimes()
        {
            Assert.That(default(RuntimeCoherentSampleRecoveryLimits).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentSampleRecoveryRequest).IsValid, Is.False);
            Assert.That(default(RuntimeCoherentSampleRetirement).IsValid, Is.False);
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryLimits(1, 1, double.NaN, 5));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryLimits(1, 1, 0.5, double.PositiveInfinity));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRecoveryRequest(_stream, 1, (RuntimeCoherentSampleRecoveryReason)255));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleRetirement(_stream, 0));
            Assert.That(new RuntimeCoherentSampleRetirement(_stream, 0, 1).IsValid, Is.True);
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(1), default, () => true));
        }

        [Test]
        public void InitialRecoveryPublishesTheZeroFloorBeforeAskingTheDomainForAFreshCapture()
        {
            var order = new List<string>();
            _sender.RetirementAdvanced += value => { Assert.That(value.RetiredThrough, Is.Zero); Assert.That(value.RequestId, Is.EqualTo(1)); order.Add("barrier"); };
            _sender.AbsoluteSampleRequested += value => { Assert.That(value.RequestId, Is.EqualTo(1)); order.Add("capture"); };
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            Assert.That(order, Is.EqualTo(new[] { "barrier", "capture" }));
            Assert.That(_sender.NeedsAbsolute, Is.True);
            var bytes = _budget.RetainedBytes;
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 1), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Duplicate));
            Assert.That(_budget.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(order.Count, Is.EqualTo(2));
            Assert.That(_sender.TryReadAcknowledgedBase(out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
        }

        [Test]
        public void RecoveryAbandonsTheFullWindowWithoutRevokingAnAlreadyBorrowedImmutableLease()
        {
            _sender.Dispose();
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(1), _recoveryLimits, () => true));
            var first = Frame(1, out var firstInputs);
            var second = Frame(2, out var secondInputs);
            Send(first, firstInputs);
            _sender.ReceiveDecoded(Decoded(first));
            Assert.That(_sender.SendCompleted(second, secondInputs, 64, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.BudgetExceeded));
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(1));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Assert.That(_sender.ReceiveDecoded(Decoded(first)), Is.EqualTo(RuntimeCoherentSampleProofResult.Stale));
            Assert.That(first.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion.x, Is.EqualTo(1));
            Assert.That(_sender.TryReadAcknowledgedBase(out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Send(second, secondInputs);
            Assert.That(_sender.EmittedCount, Is.EqualTo(1));
        }

        [Test]
        public void RecoveryRequiresANewAbsoluteAndDoesNotResendFullSnapshotsOnEverySubmission()
        {
            var first = Frame(1, out var firstInputs);
            Send(first, firstInputs); _sender.ReceiveDecoded(Decoded(first));
            var delta = Frame(2, out var deltaInputs, first);
            _sender.ReceiveRecovery(Recovery(1), 0);
            Assert.That(_sender.SendCompleted(delta, deltaInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.AbsoluteRequired));
            var absolute = Frame(3, out var absoluteInputs);
            Send(absolute, absoluteInputs);
            var later = Frame(4, out var laterInputs);
            Assert.That(_sender.SendCompleted(later, laterInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.RecoveryPending));
            Assert.That(_sender.SendCompleted(absolute, absoluteInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.Duplicate));
        }

        [Test]
        public void OnlyDecodedRecoveryAbsoluteRestoresBaselineSelectionAndAppliedDoesNotImplyIt()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var absolute = Frame(1, out var inputs);
            Send(absolute, inputs);
            Assert.That(_sender.ReceiveApplied(Applied(absolute)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.NeedsAbsolute, Is.True);
            Assert.That(_sender.TryReadAcknowledgedBase(out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            Assert.That(_sender.ReceiveDecoded(Decoded(absolute)), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_sender.NeedsAbsolute, Is.False);
            Assert.That(_sender.TryReadAcknowledgedBase(out var baseline), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            using (baseline)
            {
                Assert.That(baseline.Frame.Manifest.Sample.Sequence, Is.EqualTo(1));
            }
            var delta = Frame(2, out var deltaInputs, absolute);
            Send(delta, deltaInputs);
        }

        [Test]
        public void AControlObservedAtTheOriginalDeadlineCannotCompleteRecoveryOrAdvanceProofCursors()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            Send(frame, inputs);
            var retired = RuntimeCoherentSampleRetirementReason.OwnerRetired;
            _sender.Retired += reason => retired = reason;
            Assert.That(_sender.ObserveRecoveryTime(5), Is.False);
            Assert.That(retired, Is.EqualTo(RuntimeCoherentSampleRetirementReason.RecoveryFailed));
            Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Retired));
            Assert.That(_sender.ReceiveApplied(Applied(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Retired));
            Assert.That(_sender.LatestDecoded.IsValid, Is.False);
            Assert.That(_sender.LatestApplied.IsValid, Is.False);
        }

        [Test]
        public void ControlTimeObservationDoesNotScheduleOrConsumeRecoveryRetries()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            Send(frame, inputs);
            Assert.That(_sender.ObserveRecoveryTime(0.5), Is.True);
            Assert.That(_sender.ResendRecovery(256, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            Assert.That(_sender.MaintainRecovery(0.5), Is.EqualTo(1));
            Assert.That(_sender.ObserveRecoveryTime(0.6), Is.True);
            Assert.That(_sender.ResendRecovery(256, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_sender.ObserveRecoveryTime(0.4), Is.False);
            Assert.That(_sender.ObserveRecoveryTime(double.PositiveInfinity), Is.False);
        }

        [Test]
        public void RecoveryResendsTheOriginalImmutablePartitionsWithoutReencodingOrReframing()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            var original = new List<RuntimeCoherentSampleFragment>();
            Assert.That(_sender.SendCompleted(frame, inputs, 64, original.Add), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_sender.MaintainRecovery(0.49), Is.Zero);
            Assert.That(_sender.MaintainRecovery(0.5), Is.EqualTo(1));
            var retried = new List<RuntimeCoherentSampleFragment>();
            Assert.That(_sender.ResendRecovery(128, retried.Add), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(retried.Count, Is.EqualTo(original.Count));
            for (var i = 0; i < original.Count; i++)
            {
                Assert.That(retried[i], Is.SameAs(original[i]));
                Assert.That(retried[i].FragmentBytes, Is.EqualTo(64));
            }
            Assert.That(_sender.ResendRecovery(128, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            Assert.That(_sender.MaintainRecovery(0.5), Is.Zero);
        }

        [Test]
        public void RecoveryRefusesASmallerMtuRatherThanChangingAnExistingPartition()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            Assert.That(_sender.SendCompleted(frame, inputs, 64, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_sender.MaintainRecovery(0.5), Is.EqualTo(1));
            Assert.That(_sender.ResendRecovery(63, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.TransportUnavailable));
            Assert.That(_sender.MaintainRecovery(1), Is.EqualTo(1));
            Assert.That(_sender.ResendRecovery(64, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
        }

        [Test]
        public void DuplicateAndNewRequestIdsNeverExtendTheOriginalRecoveryDeadline()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            Assert.That(_sender.ReceiveRecovery(Recovery(2), 0.1), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.RateLimited));
            Assert.That(_sender.ReceiveRecovery(Recovery(2), 0.5), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 1), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Stale));
            Assert.That(_sender.ReceiveRecovery(Recovery(2), 4.9), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Duplicate));
            var retired = RuntimeCoherentSampleRetirementReason.OwnerRetired;
            _sender.Retired += reason => retired = reason;
            Assert.That(_sender.MaintainRecovery(5), Is.Zero);
            Assert.That(_sender.IsDisposed, Is.True);
            Assert.That(retired, Is.EqualTo(RuntimeCoherentSampleRetirementReason.RecoveryFailed));
        }

        [Test]
        public void RecoveryRetriesAndPeerRequestAmplificationHaveFiniteAttemptLimits()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            Send(frame, inputs);
            for (var i = 1; i <= _recoveryLimits.MaxRequests; i++)
            {
                Assert.That(_sender.MaintainRecovery(i * 0.5), Is.EqualTo(1));
                Assert.That(_sender.ResendRecovery(256, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            }
            Assert.That(_sender.MaintainRecovery(2.5), Is.Zero);
            Assert.That(_sender.IsDisposed, Is.True);
        }

        [Test]
        public void MalformedForeignAndBackwardsRecoveryRequestsHaveNoEffect()
        {
            Assert.That(_sender.ReceiveRecovery(default, 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
            Assert.That(_sender.ReceiveRecovery(new RuntimeCoherentSampleRecoveryRequest(new RuntimeCoherentStreamIdentity(2, 2, 3, 4), 1, RuntimeCoherentSampleRecoveryReason.MissingBase), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
            Assert.That(_sender.ReceiveRecovery(Recovery(1), double.NaN), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 1), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            Assert.That(_sender.ReceiveRecovery(Recovery(2), 0.5), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
            Assert.That(_sender.ReceiveRecovery(new RuntimeCoherentSampleRecoveryRequest(_stream, 1, RuntimeCoherentSampleRecoveryReason.NoProgress), 1), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
        }

        [Test]
        public void ReentrantRecoveryAbandonsAnActiveEmissionBeforeAnyFurtherFragment()
        {
            var frame = Frame(1, out var inputs);
            var fragments = 0;
            Assert.That(_sender.SendCompleted(frame, inputs, 64, _ =>
            {
                fragments++;
                Assert.That(_sender.ReceiveRecovery(Recovery(1), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            }), Is.EqualTo(RuntimeCoherentSampleSendResult.Stale));
            Assert.That(fragments, Is.EqualTo(1));
            Assert.That(_sender.RetiredThrough, Is.EqualTo(1));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Assert.That(_sender.ReceiveDecoded(Decoded(frame)), Is.EqualTo(RuntimeCoherentSampleProofResult.Stale));
        }

        [Test]
        public void RetirementDuringTheRecoveryBarrierPreventsTheFreshCaptureCallback()
        {
            _sender.RetirementAdvanced += _ => _sender.Dispose();
            _sender.AbsoluteSampleRequested += _ => Assert.Fail("A retired owner cannot request another completed capture.");
            Assert.That(_sender.ReceiveRecovery(Recovery(1), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Retired));
            Assert.That(_sender.IsDisposed, Is.True);
        }

        [Test]
        public void ARecoveryFloorKeepsActiveSendAndResendValuesPinnedUntilTheirCallbacksReturn()
        {
            var first = Frame(1, out var firstInputs);
            var borrowedFirst = first.Frame;
            Assert.That(_sender.SendCompleted(first, firstInputs, 64, _ =>
            {
                first.Dispose();
                Assert.That(_sender.ReceiveRecovery(Recovery(1), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
                Assert.That(borrowedFirst.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion.x, Is.EqualTo(1));
            }), Is.EqualTo(RuntimeCoherentSampleSendResult.Stale));
            Assert.Throws<ObjectDisposedException>(() => borrowedFirst.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1));
            var recovery = Frame(2, out var recoveryInputs);
            var borrowedRecovery = recovery.Frame;
            Assert.That(_sender.SendCompleted(recovery, recoveryInputs, 64, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            recovery.Dispose();
            Assert.That(_sender.MaintainRecovery(0.5), Is.EqualTo(1));
            Assert.That(_sender.ResendRecovery(64, _ =>
            {
                Assert.That(_sender.ReceiveRecovery(Recovery(2), 0.5), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
                Assert.That(borrowedRecovery.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1).Motion.x, Is.EqualTo(1));
            }), Is.EqualTo(RuntimeCoherentSampleSendResult.Stale));
            Assert.Throws<ObjectDisposedException>(() => borrowedRecovery.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, 1));
        }

        [Test]
        public void FirstValidInputRosterIsExactFrozenAndAvailableDuringHardRetirement()
        {
            var firstBinding = new RuntimeTickInputBindingIdentity(1, 4, 5, 6, new NetObjectRef(_store, 1), 1);
            var otherBinding = new RuntimeTickInputBindingIdentity(1, 4, 5, 7, new NetObjectRef(_store, 1), 1);
            var first = Frame(1, out var firstInputs, binding: firstBinding);
            Send(first, firstInputs);
            Assert.That(_sender.InputBindings, Is.EqualTo(new[] { firstBinding }));
            _sender.ReceiveRecovery(Recovery(1), 0);
            var replacement = Frame(2, out var replacementInputs, binding: otherBinding);
            Assert.That(_sender.SendCompleted(replacement, replacementInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.InvalidSample));
            var valid = Frame(3, out var validInputs, binding: firstBinding);
            Send(valid, validInputs);
            var callbacks = 0;
            _sender.Retired += _ => { callbacks++; Assert.That(_sender.InputBindings, Is.EqualTo(new[] { firstBinding })); };
            _sender.Dispose();
            Assert.That(callbacks, Is.EqualTo(1));
        }

        [Test]
        public void TheInputRosterIsReservedBeforeTheFirstAuthorizationCallbackAndCannotBeReplaced()
        {
            var firstBinding = new RuntimeTickInputBindingIdentity(1, 4, 5, 6, new NetObjectRef(_store, 1), 1);
            var otherBinding = new RuntimeTickInputBindingIdentity(1, 4, 5, 7, new NetObjectRef(_store, 1), 1);
            var first = Frame(1, out var firstInputs, binding: firstBinding);
            var other = Frame(2, out var otherInputs, binding: otherBinding);
            var authorizations = 0;
            Assert.That(_sender.BindProtocolOwner(() => true, _ =>
            {
                authorizations++;
                Assert.That(_sender.InputBindings, Is.EqualTo(new[] { firstBinding }));
                Assert.That(_sender.TryBindInputRoster(otherInputs), Is.False);
                return false;
            }), Is.True);
            Assert.That(_sender.SendCompleted(first, firstInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            Assert.That(authorizations, Is.EqualTo(1));
            Assert.That(_sender.EmittedCount, Is.Zero);
            Assert.That(_sender.InputBindings, Is.EqualTo(new[] { firstBinding }));
            Assert.That(_sender.SendCompleted(other, otherInputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.InvalidSample));
            Assert.That(authorizations, Is.EqualTo(1));
        }

        [Test]
        public void ExplicitInputRosterReservationDoesNotInvokeTheExternalOwnerPredicate()
        {
            Frame(1, out var inputs);
            _sender.Dispose();
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(4), _recoveryLimits, () => throw new InvalidOperationException("The pure roster reservation must not invoke owner callbacks")));
            Assert.That(_sender.TryBindInputRoster(inputs), Is.True);
            Assert.That(_sender.EmittedCount, Is.Zero);
            _sender.Dispose();
            Assert.That(_sender.TryBindInputRoster(inputs), Is.False);
        }

        [Test]
        public void ATemporaryRecoveryBudgetFailureDoesNotInventAnEmissionOrLoseTheRecoveryRequest()
        {
            _sender.ReceiveRecovery(Recovery(1), 0);
            var frame = Frame(1, out var inputs);
            var filler = _budget.MaxRetainedBytes - _budget.RetainedBytes - 512;
            Assert.That(_budget.TryReserve(filler), Is.True);
            try
            {
                Assert.That(_sender.SendCompleted(frame, inputs, 64, _ => Assert.Fail()), Is.EqualTo(RuntimeCoherentSampleSendResult.BudgetExceeded));
                Assert.That(_sender.EmittedCount, Is.Zero);
                Assert.That(_sender.NeedsAbsolute, Is.True);
            }
            finally { _budget.Release(filler); }
            Send(frame, inputs);
        }

        [Test]
        public void TheProtocolCloseFenceRunsBeforePreviouslyRegisteredDomainRetirementObservers()
        {
            var closed = false;
            var domainCalled = false;
            _sender.Retired += _ => { Assert.That(closed, Is.True); domainCalled = true; };
            Assert.That(_sender.BindProtocolOwner(() => true, _ => true, _ => closed = true), Is.True);
            _sender.Retire(RuntimeCoherentSampleRetirementReason.RecoveryFailed);
            Assert.That(domainCalled, Is.True);
        }

        [Test]
        public void MaintenanceRetiresAStaleOwnerAndContainsAnOwnerPredicateException()
        {
            var current = true;
            _sender.Dispose();
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(4), _recoveryLimits, () => current));
            current = false;
            Assert.That(_sender.MaintainRecovery(0), Is.Zero);
            Assert.That(_sender.IsDisposed, Is.True);
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(4), _recoveryLimits, () => throw new InvalidOperationException("Injected coherent sender owner predicate failure")));
            LogAssert.Expect(LogType.Exception, new Regex("Injected coherent sender owner predicate failure"));
            Assert.That(_sender.MaintainRecovery(0), Is.Zero);
            Assert.That(_sender.IsDisposed, Is.True);
        }

        [Test]
        public void NewRecoveryRequestIdsCannotProduceAnUnboundedSeriesOfCaptureCallbacks()
        {
            var callbacks = 0;
            _sender.AbsoluteSampleRequested += _ => callbacks++;
            for (var i = 1; i <= _recoveryLimits.MaxRequests; i++)
            {
                Assert.That(_sender.ReceiveRecovery(Recovery((ulong)i), i * 0.5), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            }
            Assert.That(_sender.ReceiveRecovery(Recovery(5), 2.5), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Retired));
            Assert.That(callbacks, Is.EqualTo(_recoveryLimits.MaxRequests));
            Assert.That(_sender.IsDisposed, Is.True);
        }

        private RuntimeCoherentSampleRecoveryRequest Recovery(ulong requestId) => new(_stream, requestId, RuntimeCoherentSampleRecoveryReason.MissingBase);

        private void Initialize(RuntimeComponentPatchCodec codec)
        {
            _budget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 512);
            _registry = new RuntimePatchCodecRegistry(new string('a', 64));
            _registry.Register(codec);
            _profile = new RuntimeCoherentSampleProfile("test/sender", 1, _registry.SchemaHash, "canonical", 1, new string('b', 64), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile); _profiles.Seal();
            _cache = new RuntimeCoherentSampleCache(_registry, _profile, _stream, _budget, 4, 32);
            _codec = new RuntimeCoherentSampleCodec(_registry, _profiles, _cache);
            _sender = Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(16), _recoveryLimits, () => true));
        }

        private void Clear()
        {
            for (var index = _owned.Count - 1; index >= 0; index--)
            {
                _owned[index].Dispose();
            }
            _owned.Clear();
            _cache.Dispose();
        }

        private RuntimeCoherentSampleLease Frame(ulong sequence, out RuntimeCoherentSampleInputProofSet inputs, RuntimeCoherentSampleLease baseline = null, int value = 1, RuntimeCoherentSampleCache cache = null, RuntimeTickInputBindingIdentity? binding = null)
        {
            cache ??= _cache;
            var sample = new RuntimeCoherentSampleIdentity(_stream, sequence);
            var boundary = new RuntimeCoherentSampleBoundary(7, 8, 9, sequence);
            inputs = new RuntimeCoherentSampleInputProofSet(sample, boundary, binding.HasValue ? new[] { new RuntimeTickInputConsumptionProof(binding.Value, sample, boundary, 0) } : Array.Empty<RuntimeTickInputConsumptionProof>());
            var objects = new[] { new RuntimeCoherentObjectPresence(_store, 1, 1, RuntimeCoherentPresence.Present) };
            var slot = new RuntimeCoherentComponentPresence(_store, 1, 1, 1, RuntimeCoherentPresence.Present);
            var values = new[] { new RuntimeCoherentSampleValue(slot, new RuntimeComponentValueSnapshot(_registry, new RuntimeInputConsumptionAtomTestCommand { Motion = new float2(value, value + 1) })) };
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(_store, 1) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, references.Context, objects, values);
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            var manifest = new RuntimeCoherentSampleManifest(sample, boundary, sampleBase, _profile, hash, inputs.ProofHash, new[] { new RuntimeCoherentStoreDependency(_store, sequence) }, objects, new[] { slot }, Array.Empty<RuntimeCoherentDependency>());
            Assert.That(cache.TryStoreDecoded(manifest, references, values, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            return Own(lease);
        }

        private void Send(RuntimeCoherentSampleLease frame, RuntimeCoherentSampleInputProofSet inputs) => Assert.That(_sender.SendCompleted(frame, inputs, 256, _ => { }), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
        private static RuntimeCoherentDecodedProof Decoded(RuntimeCoherentSampleLease frame) => new(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash);
        private static RuntimeCoherentAppliedProof Applied(RuntimeCoherentSampleLease frame) => new(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
    }
}
