using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputOutboxTests
    {
        [Test]
        public void RepetitionOwnsOriginalTypedPayloadTickIdentitiesAndFreshness()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = Input(31);
            var submission = box.Submit(input, 100, 1.25, Groups(schema));
            Assert.That(submission.Accepted, Is.True);
            input.Actor = 99;
            input.Motion = default;
            input.Transitions.Clear();
            var first = box.BuildPacket(1.5).Packet;
            var second = box.BuildPacket(1.75).Packet;
            Assert.That(first.Identity.Sequence, Is.EqualTo(1));
            Assert.That(second.Identity.Sequence, Is.EqualTo(2));
            Assert.That(second.Origins.Single().Origin, Is.EqualTo(submission.Origin));
            Assert.That(second.Origins.Single().ClientTick, Is.EqualTo(100));
            Assert.That(second.Origins.Single().Payload, Is.EqualTo(first.Origins.Single().Payload));
            var escaped = first.Origins.Single().Payload;
            Array.Clear(escaped, 0, escaped.Length);
            var copy = schema.Decode(box.CommandTypeId, second.Origins.Single().Payload, new RuntimeCommandSchemaTestContext()).Get<RuntimeInputConsumptionTestCommand>();
            Assert.That(copy.Actor, Is.EqualTo(7));
            Assert.That(copy.Motion.Axes, Is.EqualTo(3));
            Assert.That(copy.Transitions.Single().Aim, Is.EqualTo(31));
            Assert.That(box.TryGetCaptureTime(submission.Units[0].Unit, out var captured), Is.True);
            Assert.That(captured, Is.EqualTo(1.25));
            Assert.That(box.TryReadOrigin(submission.Origin, out var retained), Is.True);
            Assert.That(retained.Payload, Is.EqualTo(second.Origins.Single().Payload));
        }

        [Test]
        public void OnlyExplicitProducedGroupsExistAndOrderedChainBypassesContinuousGaps()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var groups = Groups(schema);
            var first = box.Submit(Input(1), 100, 0, new[] { groups[0] });
            var press = box.Submit(Input(2), 100, 0, new[] { groups[1] });
            var movement = box.Submit(Input(3), 101, 0, new[] { groups[0] });
            var release = box.Submit(Input(4, RuntimeInputConsumptionTestTransitionKind.Release), 101, 0, new[] { groups[1] });
            var packet = box.BuildPacket(0.1).Packet;
            Assert.That(packet.ProducedThrough, Is.EqualTo(4));
            Assert.That(packet.RequiredFrontier, Is.EqualTo(4));
            var units = packet.Origins.SelectMany(value => value.Units).ToDictionary(value => value.Descriptor.Unit.Sequence);
            Assert.That(units[first.Units.Single().Unit.Sequence].PreviousRequiredUnitSequence, Is.Zero);
            Assert.That(units[press.Units.Single().Unit.Sequence].PreviousRequiredUnitSequence, Is.Zero);
            Assert.That(units[movement.Units.Single().Unit.Sequence].PreviousRequiredUnitSequence, Is.Zero);
            Assert.That(units[release.Units.Single().Unit.Sequence].PreviousRequiredUnitSequence, Is.EqualTo(press.Units.Single().Unit.Sequence));
            Assert.That(first.Units.Single().GroupId, Is.EqualTo(groups[0].UnitId));
            Assert.That(press.Units.Single().GroupId, Is.EqualTo(groups[1].UnitId));
        }

        [Test]
        public void SparseCustodyStopsOnlyItsRepairWithoutReleasingOriginalTraceOrAnotherUnit()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var submission = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var bytes = box.RetainedBytes;
            var ack = new RuntimeTickInputOwnershipAck(box.Binding, 0, new[] { submission.Units[1].Unit.Sequence });
            Assert.That(box.ReceiveOwnershipAck(ack), Is.True);
            Assert.That(box.ReceiveOwnershipAck(ack), Is.True);
            var repair = box.BuildPacket(0.2).Packet;
            Assert.That(repair.Origins.SelectMany(value => value.Units).Select(value => value.Descriptor.Unit), Is.EqualTo(new[] { submission.Units[0].Unit }));
            Assert.That(box.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.TryReadOrigin(submission.Origin, out var original), Is.True);
            Assert.That(original.Units.Count, Is.EqualTo(2));
        }

        [Test]
        public void CustodyCannotCoverUnsentUnitsFutureSequencesOrAnotherEpoch()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxUnitsPerPacket: 1));
            var input = box.Submit(Input(1), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 2)), Is.False);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 2 })), Is.False);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 3)), Is.False);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(Binding(2), 1)), Is.False);
            Assert.That(box.ReceiveReceipt(new RuntimeTickInputReceiptEnvelope(input.Units[1].Unit, new RuntimeInputReceipt(2, 0, RuntimeCommandRejectCode.ValidationFailed, null))), Is.False);
            Assert.That(box.BuildPacket(0.2).Ready, Is.True);
        }

        [Test]
        public void LaterRejectDoesNotCompleteEarlierInputAndEarlierSuccessMayCarryAnHonestLowerPrefix()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(1), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var received = new List<ulong>();
            box.ReceiptReceived += value => received.Add(value.Unit.Sequence);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[1].Unit, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
            Assert.That(box.BuildPacket(0.2).Packet.Origins.SelectMany(value => value.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[0].Unit));
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.False);
            Assert.That(received, Is.EqualTo(new ulong[] { 2, 1 }));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2), "Final receipts do not retire physical history.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReceiptAndAppliedProofMayArriveInEitherOrderWithoutLosingCorrelation(bool receiptFirst)
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema);
            var input = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            box.BuildPacket(0.1);
            var callbacks = 0;
            box.ReceiptReceived += _ => callbacks++;
            if (receiptFirst)
                Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 1)), Is.True);
            if (!receiptFirst)
            {
                Assert.That(box.RetainedUnitCount, Is.EqualTo(1));
                Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            }
            Assert.That(callbacks, Is.EqualTo(1));
            Assert.That(box.RetainedUnitCount, Is.Zero);
            Assert.That(box.RetainedOriginCount, Is.Zero);
            Assert.That(box.RetainedBytes, Is.Zero);
            Assert.That(box.BuildPacket(0.2).Code, Is.EqualTo(RuntimeTickInputOutboxCode.NoPacket));
        }

        [Test]
        public void PartialOriginApplicationKeepsSiblingTraceAndCannotAdvanceAcrossItsHole()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[1].Unit)), Is.True);
            var second = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(input.Units[1].Unit, 7, 8, 9, 106));
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 0, new[] { second })), Is.True);
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.BuildPacket(0.2).Packet.Origins.SelectMany(value => value.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[0].Unit));
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 2)), Is.True);
            Assert.That(box.RetainedBytes, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExplicitSparseProofAndFinalReceiptCannotDisagreeInEitherOrder(bool receiptFirst)
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema);
            var input = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            box.BuildPacket(0.1);
            var reject = Receipt(input.Units[0].Unit, RuntimeCommandRejectCode.ValidationFailed);
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(input.Units[0].Unit, 7, 8, 9, 106));
            var proof = Proof(box.Binding, 0, new[] { consumed });
            if (receiptFirst)
            {
                Assert.That(box.ReceiveReceipt(reject), Is.True);
                Assert.That(box.ReleaseApplied(proof), Is.False);
                Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
            }
            else
            {
                Assert.That(box.ReleaseApplied(proof), Is.True);
                Assert.That(box.ReceiveReceipt(reject), Is.False);
                Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            }
        }

        [Test]
        public void LimitsRejectAtomicallyAndRetryAfterAppliedReleaseUsesNoSequenceGap()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema, Limits(maxUnits: 2, maxOrigins: 2));
            var first = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            var second = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 101, 0, SignalGroups(schema));
            var bytes = box.RetainedBytes;
            Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 102, 0, SignalGroups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.BudgetExceeded));
            Assert.That(box.ProducedThrough, Is.EqualTo(2));
            Assert.That(box.RetainedBytes, Is.EqualTo(bytes));
            box.BuildPacket(0.1);
            box.ReceiveReceipt(Receipt(first.Units[0].Unit));
            box.ReceiveReceipt(Receipt(second.Units[0].Unit));
            box.ReleaseApplied(Proof(box.Binding, 2));
            var retry = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 102, 0.2, SignalGroups(schema));
            Assert.That(retry.Units[0].Unit.Sequence, Is.EqualTo(3));
            Assert.That(retry.Origin.Sequence, Is.EqualTo(3));
        }

        [Test]
        public void ByteBudgetBoundsEvenFieldlessOriginsWithoutLeakingOnFailure()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            long one;
            using (var probe = SignalBox(schema))
            {
                probe.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
                one = probe.RetainedBytes;
            }
            using var box = SignalBox(schema, Limits(maxBytes: one - 1));
            Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.BudgetExceeded));
            Assert.That(box.ProducedThrough, Is.Zero);
            Assert.That(box.RetainedUnitCount, Is.Zero);
            Assert.That(box.RetainedOriginCount, Is.Zero);
            Assert.That(box.RetainedBytes, Is.Zero);
        }

        [Test]
        public void TransportBudgetChecksSingleOriginalBeforeReservingAnyIdentity()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var fits = false;
            using var box = Box(schema, fits: _ => fits);
            Assert.That(box.Submit(Input(1), 100, 0, Groups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.PayloadTooLarge));
            Assert.That(box.ProducedThrough, Is.Zero);
            fits = true;
            var retry = box.Submit(Input(1), 100, 0, Groups(schema));
            Assert.That(retry.Origin.Sequence, Is.EqualTo(1));
            Assert.That(retry.Units.Select(value => value.Unit.Sequence), Is.EqualTo(new ulong[] { 1, 2 }));
        }

        [Test]
        public void SessionInstallsActualTransportBudgetOnceBeforeAnyIdentityIsProduced()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema);
            var packetBudget = 20;
            Assert.That(box.BindTransportBudget(packet => packet.EncodedBytes <= packetBudget), Is.True);
            Assert.That(box.BindTransportBudget(_ => true), Is.False);
            Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.PayloadTooLarge));
            Assert.That(box.ProducedThrough, Is.Zero);
            Assert.That(box.RetainedBytes, Is.Zero);
            packetBudget = 1000;
            var retry = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            Assert.That(retry.Accepted, Is.True);
            Assert.That(retry.Units[0].Unit.Sequence, Is.EqualTo(1));
            Assert.That(retry.Origin.Sequence, Is.EqualTo(1));
            Assert.That(box.BindTransportBudget(_ => true), Is.False);
        }

        [Test]
        public void OneUnitDatagramsStillRepairOldRequiredInputDuringNewContinuousProduction()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxUnitsPerPacket: 1));
            var groups = Groups(schema);
            var edge = box.Submit(Input(31), 100, 0, new[] { groups[1] });
            var observed = new List<ulong>();
            for (var i = 0; i < 8; i++)
            {
                box.Submit(Input(i), (ulong)i + 101, 0, new[] { groups[0] });
                observed.Add(box.BuildPacket(0.1).Packet.Origins.SelectMany(value => value.Units).Single().Descriptor.Unit.Sequence);
            }
            Assert.That(observed, Does.Contain(edge.Units[0].Unit.Sequence));
            Assert.That(observed.Any(value => value >= 7), Is.True, "Repair does not hold the entire fresh continuous stream behind a gap.");
        }

        [Test]
        public void NewRequiredAndContinuousInputsCannotStarveAnObsoleteContinuousRepair()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxUnitsPerPacket: 2));
            var groups = Groups(schema);
            var old = box.Submit(Input(1), 100, 0, new[] { groups[0] });
            var observed = new HashSet<ulong>();
            ulong firstRequired = 0;
            for (var i = 0; i < 8; i++)
            {
                var input = box.Submit(Input(i), (ulong)i + 101, 0, new[] { groups[1], groups[0] });
                if (i == 0)
                    firstRequired = input.Units[0].Unit.Sequence;
                foreach (var unit in box.BuildPacket(0.1).Packet.Origins.SelectMany(value => value.Units))
                {
                    observed.Add(unit.Descriptor.Unit.Sequence);
                }
            }
            Assert.That(observed, Does.Contain(old.Units[0].Unit.Sequence));
            Assert.That(observed, Does.Contain(firstRequired));
            Assert.That(observed.Any(value => value >= 15), Is.True);
        }

        [Test]
        public void PacketFramingOverflowSplitsLargeOriginalsInsteadOfThrowingOrDroppingThem()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES));
            var ordered = Groups(schema)[1];
            var submitted = new List<ulong>();
            for (var i = 0; i < 3; i++)
            {
                var input = Input(i);
                input.Transitions = Enumerable.Range(0, 1700).Select(value => new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Press, value, 100)).ToList();
                var result = box.Submit(input, 100, 0, new[] { ordered });
                Assert.That(result.Accepted, Is.True);
                submitted.Add(result.Units[0].Unit.Sequence);
            }
            var observed = new HashSet<ulong>();
            for (var i = 0; i < 3; i++)
            {
                var build = box.BuildPacket(0.1);
                Assert.That(build.Ready, Is.True);
                Assert.That(build.Packet.EncodedBytes, Is.LessThanOrEqualTo(RuntimeTickInputPacketCodec.MAX_BYTES));
                foreach (var unit in build.Packet.Origins.SelectMany(value => value.Units))
                {
                    observed.Add(unit.Descriptor.Unit.Sequence);
                }
            }
            Assert.That(observed, Is.EquivalentTo(submitted));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(3));
        }

        [Test]
        public void ProtocolOriginCountLimitIsRespectedEvenForZeroByteCommands()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema, Limits(maxUnits: 300, maxOrigins: 300, maxUnitsPerPacket: 300, maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES));
            for (var i = 0; i < RuntimeTickInputPacketCodec.MAX_ORIGINS + 1; i++)
            {
                Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), (ulong)i, 0, SignalGroups(schema)).Accepted, Is.True);
            }
            var packet = box.BuildPacket(0.1).Packet;
            Assert.That(packet.Origins.Count, Is.EqualTo(RuntimeTickInputPacketCodec.MAX_ORIGINS));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(RuntimeTickInputPacketCodec.MAX_ORIGINS + 1));
        }

        [Test]
        public void RepetitionDoesNotRefreshRepairAgeAndFailurePreservesRequiredHistory()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema, Limits(repairAge: 1));
            var input = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 10, SignalGroups(schema));
            Assert.That(box.BuildPacket(10.5).Ready, Is.True);
            Assert.That(box.BuildPacket(10.9).Ready, Is.True);
            Assert.That(box.BuildPacket(11.1).Code, Is.EqualTo(RuntimeTickInputOutboxCode.RepairExpired));
            Assert.That(box.State, Is.EqualTo(RuntimeTickInputOutboxState.RepairUnavailable));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(1));
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
            Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 101, 11.1, SignalGroups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.RepairExpired));
        }

        [Test]
        public void OwnedPendingInputDoesNotInventAnInactivityTimeout()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            using var box = SignalBox(schema, Limits(repairAge: 1));
            var input = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            box.BuildPacket(0.1);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 1)), Is.True);
            Assert.That(box.BuildPacket(100).Code, Is.EqualTo(RuntimeTickInputOutboxCode.NoPacket));
            Assert.That(box.IsActive, Is.True);
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
        }

        [Test]
        public void ReplacementEpochRejectsOldAckReceiptAndAppliedProofAndDisposeReleasesOnce()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            var old = SignalBox(schema);
            var input = old.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            old.BuildPacket(0.1);
            var retired = 0;
            old.Retired += () => retired++;
            old.Dispose();
            old.Dispose();
            Assert.That(retired, Is.EqualTo(1));
            Assert.That(old.RetainedBytes, Is.Zero);
            using var next = SignalBox(schema, binding: Binding(2));
            next.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema));
            next.BuildPacket(0.1);
            Assert.That(next.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(old.Binding, 1)), Is.False);
            Assert.That(next.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.False);
            Assert.That(next.ReleaseApplied(Proof(old.Binding, 1)), Is.False);
            Assert.That(next.RetainedUnitCount, Is.EqualTo(1));
        }

        [Test]
        public void ExternalBudgetCallbackCannotReenterOrCommitIntoRetiredOwner()
        {
            var schema = RuntimeInputConsumptionSignalFixtureGenerated.CreateRegistry();
            RuntimeTickInputOutbox box = null;
            RuntimeTickInputOutboxCode reentrant = default;
            box = SignalBox(schema, fits: _ =>
            {
                reentrant = box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 101, 0, SignalGroups(schema)).Code;
                box.Dispose();
                return true;
            });
            using (box)
            {
                Assert.That(box.Submit(new RuntimeInputConsumptionSignalTestCommand(), 100, 0, SignalGroups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Retired));
                Assert.That(reentrant, Is.EqualTo(RuntimeTickInputOutboxCode.Busy));
                Assert.That(box.ProducedThrough, Is.Zero);
                Assert.That(box.RetainedBytes, Is.Zero);
            }
        }

        [Test]
        public void BudgetCallbackRetiringDuringPacketBuildCannotContinueIntoReleasedOrigins()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            RuntimeTickInputOutbox box = null;
            var retire = false;
            box = Box(schema, fits: _ =>
            {
                if (retire)
                    box.Dispose();
                return !retire;
            });
            using (box)
            {
                Assert.That(box.Submit(Input(31), 100, 0, Groups(schema)).Accepted, Is.True);
                retire = true;
                Assert.That(box.BuildPacket(0.1).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Retired));
                Assert.That(box.RetainedBytes, Is.Zero);
            }
        }

        [Test]
        public void RejectOneUnitExcludesOnlyThatContributionFromTypedReplay()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 1.25, Groups(schema));
            box.BuildPacket(1.5);
            var retained = box.RetainedBytes;
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[1].Unit, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Units.Select(value => value.Unit), Is.EqualTo(new[] { input.Units[0].Unit }));
            Assert.That(replay.ClientTick, Is.EqualTo(100));
            Assert.That(replay.CapturedAtSeconds, Is.EqualTo(1.25));
            Assert.That(replay.Component.Transitions.Single().Aim, Is.EqualTo(31));
            Assert.That(box.RetainedBytes, Is.EqualTo(retained));
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.True, "Successful receipt alone cannot retire the earlier contribution.");
        }

        [Test]
        public void PreparedAnchorFiltersMixedOriginWithoutReleasingUntilCommonCommit()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(input.Units[0].Unit, 7, 8, 9, 106));
            var proof = Proof(box.Binding, 0, new[] { consumed });
            var bytes = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(proof, out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(prepared.Validate(), Is.True);
            Assert.That(box.RetainedBytes, Is.GreaterThan(bytes));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out var replay, proof), Is.True);
            Assert.That(replay.Units.Single().Unit, Is.EqualTo(input.Units[1].Unit));
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
            prepared.Dispose();
            Assert.That(box.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay), Is.True);
            Assert.That(replay.Units.Count, Is.EqualTo(2));
            Assert.That(box.TryPrepareApplied(proof, out prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            prepared.Commit();
            prepared.Commit();
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay), Is.True);
            Assert.That(replay.Units.Single().Unit, Is.EqualTo(input.Units[1].Unit));
            Assert.That(box.RetainedBytes, Is.EqualTo(bytes), "The pending sibling still owns the original typed values.");
        }

        [Test]
        public void HeldRetirementFreezesEveryInputMutationAndCancellationRestoresIt()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var proof = Proof(box.Binding, 2);
            Assert.That(box.TryPrepareApplied(proof, out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(box.Submit(Input(32), 101, 0, Groups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Busy));
            Assert.That(box.BuildPacket(0.2).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Busy));
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.False);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 2)), Is.False);
            Assert.That(box.ReleaseApplied(proof), Is.False);
            prepared.Dispose();
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit)), Is.True);
            Assert.That(box.Submit(Input(32), 101, 0, Groups(schema)).Accepted, Is.True);
        }

        [Test]
        public void RetiredPreparedOwnerCannotReleaseReplacementInputs()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var old = Box(schema);
            var input = old.Submit(Input(31), 100, 0, Groups(schema));
            old.BuildPacket(0.1);
            Assert.That(old.TryPrepareApplied(Proof(old.Binding, 2), out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            old.Dispose();
            using var next = Box(schema);
            var replacement = next.Submit(Input(99), 100, 0, Groups(schema));
            prepared.Commit();
            Assert.That(prepared.IsCurrent, Is.False);
            Assert.That(old.RetainedBytes, Is.Zero);
            Assert.That(next.TryReadReplay<RuntimeInputConsumptionTestCommand>(replacement.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Component.Transitions.Single().Aim, Is.EqualTo(99));
            Assert.That(next.RetainedUnitCount, Is.EqualTo(input.Units.Count));
        }

        [Test]
        public void TwoStageRetirementClosesEverySiblingTraceBeforeAnyNotification()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var first = Box(schema);
            using var second = Box(schema, binding: Binding(2));
            first.Submit(Input(1), 100, 0, Groups(schema));
            second.Submit(Input(2), 100, 0, Groups(schema));
            var notifications = 0;
            void Observe()
            {
                notifications++;
                Assert.That(first.IsRetired && second.IsRetired, Is.True);
                Assert.That(first.RetainedBytes + second.RetainedBytes, Is.Zero);
                Assert.That(first.Submit(Input(3), 101, 0, Groups(schema)).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Retired));
                Assert.That(second.BuildPacket(1).Code, Is.EqualTo(RuntimeTickInputOutboxCode.Retired));
            }
            first.Retired += Observe;
            second.Retired += Observe;
            first.PrepareRetirement();
            second.PrepareRetirement();
            Assert.That(notifications, Is.Zero);
            first.PublishRetirement();
            second.Dispose();
            first.Dispose();
            second.PublishRetirement();
            Assert.That(notifications, Is.EqualTo(2));
        }

        [Test]
        public void ThrowingRetirementObserverCannotHideClosureOrRepeatPublication()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var observed = 0;
            box.Retired += () => throw new InvalidOperationException("outbox retirement observer");
            box.Retired += () =>
            {
                observed++;
                box.Dispose();
            };
            box.PrepareRetirement();
            Assert.That(observed, Is.Zero);
            LogAssert.Expect(LogType.Exception, new Regex("outbox retirement observer"));
            box.PublishRetirement();
            box.Dispose();
            box.PublishRetirement();
            Assert.That(observed, Is.EqualTo(1));
        }

        [Test]
        public void PriorityOwnerClosesSiblingsBeforeAnEarlierPublicObserver()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var first = Box(schema);
            using var second = Box(schema, binding: Binding(2));
            var observed = 0;
            first.Retired += () =>
            {
                observed++;
                Assert.That(second.IsRetired, Is.True);
                Assert.That(second.RetainedBytes, Is.Zero);
            };
            Assert.That(first.BindRetirementOwner(second.PrepareRetirement), Is.True);
            Assert.That(first.BindRetirementOwner(() => { }), Is.False);
            second.Submit(Input(2), 100, 0, Groups(schema));
            first.Dispose();
            Assert.That(observed, Is.EqualTo(1));
        }

        private RuntimeInputUnitSchema[] Groups(RuntimeCommandSchemaRegistry schema) => schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.ToArray();
        private RuntimeInputUnitSchema[] SignalGroups(RuntimeCommandSchemaRegistry schema) => schema.GetConsumption(typeof(RuntimeInputConsumptionSignalTestCommand)).Units.ToArray();
        private RuntimeInputConsumptionTestCommand Input(int aim, RuntimeInputConsumptionTestTransitionKind kind = RuntimeInputConsumptionTestTransitionKind.Press) => new() { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = 3, Look = 9 }, Transitions = new List<RuntimeInputConsumptionTestTransition> { new(kind, aim, 100) } };
        private RuntimeTickInputBindingIdentity Binding(ulong epoch = 1) => new(1, 2, epoch, 4, new NetObjectRef(new NetStoreRef("tick-input", 1), 7), 5);
        private RuntimeTickInputOutboxLimits Limits(int maxUnits = 64, int maxOrigins = 64, long maxBytes = 1024 * 1024, int maxUnitsPerPacket = 64, int maxPacketBytes = 1000, double repairAge = 10) => new(maxUnits, maxOrigins, maxBytes, maxUnitsPerPacket, maxPacketBytes, repairAge);
        private RuntimeTickInputOutbox Box(RuntimeCommandSchemaRegistry schema, RuntimeTickInputOutboxLimits limits = null, Func<RuntimeTickInputPacket, bool> fits = null, RuntimeTickInputBindingIdentity? binding = null) => new(schema, typeof(RuntimeInputConsumptionTestCommand), new RuntimeCommandSchemaTestContext(), binding ?? Binding(), limits ?? Limits(), fits);
        private RuntimeTickInputOutbox SignalBox(RuntimeCommandSchemaRegistry schema, RuntimeTickInputOutboxLimits limits = null, Func<RuntimeTickInputPacket, bool> fits = null, RuntimeTickInputBindingIdentity? binding = null) => new(schema, typeof(RuntimeInputConsumptionSignalTestCommand), new RuntimeCommandSchemaTestContext(), binding ?? Binding(), limits ?? Limits(), fits);
        private RuntimeTickInputReceiptEnvelope Receipt(RuntimeTickInputUnitIdentity unit, RuntimeCommandRejectCode reject = RuntimeCommandRejectCode.None) => new(unit, new RuntimeInputReceipt(unit.Sequence, 0, reject, null));
        private RuntimeTickInputConsumptionProof Proof(RuntimeTickInputBindingIdentity binding, ulong through, RuntimeTickInputUnitConsumption[] sparse = null) => new(binding, new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(binding.SessionId, 2, 3, 4), 1), new RuntimeCoherentSampleBoundary(7, 8, 9, 106), through, sparse);
    }
}
