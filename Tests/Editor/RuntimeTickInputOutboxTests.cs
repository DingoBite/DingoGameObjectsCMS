using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTickInputOutboxTests
    {
        [TestCase(0)]
        [TestCase(-1)]
        public void PacketSizePrecheckKeepsExactBoundaryAndTriesSmallerCandidatesAfterAnOversizedOrigin(int budgetAdjustment)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var groups = Groups(schema);
            var inputs = new[] { Input(1), Input(2), Input(3), Input(4) };
            inputs[1].Transitions = Enumerable.Range(0, 8).Select(value => new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Press, value, 100)).ToList();
            RuntimeTickInputSubmission[] SubmitAll(RuntimeTickInputOutbox target)
            {
                var submissions = new RuntimeTickInputSubmission[inputs.Length];
                for (var i = 0; i < inputs.Length; i++)
                {
                    submissions[i] = target.Submit(inputs[i], (ulong)i, 0, new[] { groups[i == 2 ? 0 : 1] });
                    Assert.That(submissions[i].Accepted, Is.True);
                }
                return submissions;
            }
            using var reference = Box(schema, Limits(maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES));
            var produced = SubmitAll(reference);
            Assert.That(reference.TryReadOrigin(produced[0].Origin, out var first), Is.True);
            Assert.That(reference.TryReadOrigin(produced[2].Origin, out var third), Is.True);
            Assert.That(reference.TryReadOrigin(produced[3].Origin, out var fourth), Is.True);
            var expected = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(reference.Binding, 1), reference.CommandTypeId, 4, 4, new[] { first, third, fourth });
            var exactBytes = RuntimeTickInputPacketCodec.Encode(expected).Length;
            var collecting = false;
            var trace = new List<string>();
            using var box = Box(schema, Limits(maxPacketBytes: exactBytes + budgetAdjustment), packet =>
            {
                if (collecting)
                    trace.Add(string.Join(",", packet.Origins.SelectMany(origin => origin.Units).Select(unit => unit.Descriptor.Unit.Sequence)));
                return true;
            });
            SubmitAll(box);
            collecting = true;
            var built = box.BuildPacket(0.1);
            Assert.That(built.Ready, Is.True);
            Assert.That(trace, Is.EqualTo(budgetAdjustment == 0 ? new[] { "3", "1,3", "1,3,4" } : new[] { "3", "1,3" }));
            Assert.That(built.Packet.EncodedBytes, Is.LessThanOrEqualTo(exactBytes + budgetAdjustment));
            if (budgetAdjustment == 0)
                Assert.That(RuntimeTickInputPacketCodec.Encode(built.Packet), Is.EqualTo(RuntimeTickInputPacketCodec.Encode(expected)));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(4));
        }

        [Test]
        public void PacketTrialsPreserveCandidateOrderAndEscapedImmutablePacketsAcrossRefusedCandidate()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var collecting = false;
            var trials = new List<RuntimeTickInputPacket>();
            var encoded = new List<byte[]>();
            var trace = new List<string>();
            using var box = Box(schema, Limits(maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES), packet =>
            {
                if (!collecting)
                    return true;
                var units = packet.Origins.SelectMany(origin => origin.Units).Select(unit => unit.Descriptor.Unit.Sequence).ToArray();
                trials.Add(packet);
                encoded.Add(RuntimeTickInputPacketCodec.Encode(packet));
                trace.Add(string.Join(",", units));
                var escapedPayload = packet.Origins[0].Payload;
                Array.Clear(escapedPayload, 0, escapedPayload.Length);
                return !units.Contains(3UL);
            });
            for (var i = 0; i < 3; i++)
            {
                Assert.That(box.Submit(Input(i), (ulong)i, 0, Groups(schema)).Accepted, Is.True);
            }
            collecting = true;
            var build = box.BuildPacket(0.1);
            Assert.That(build.Ready, Is.True);
            Assert.That(trace, Is.EqualTo(new[] { "5", "1,5", "1,2,5", "1,2,3,5", "1,2,4,5", "1,2,4,5,6" }));
            Assert.That(build.Packet, Is.SameAs(trials[trials.Count - 1]));
            for (var i = 0; i < trials.Count; i++)
            {
                Assert.That(RuntimeTickInputPacketCodec.Encode(trials[i]), Is.EqualTo(encoded[i]));
            }
            Assert.That(box.RetainedUnitCount, Is.EqualTo(6));
        }

        [Test]
        public void PreparedReplayUsesExactHeldProofAndUnpreparedReplayStillRejectsUnsentCoverage()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var proof = Proof(box.Binding, 1);
            Assert.That(box.TryPrepareApplied(proof, out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            var equivalent = Proof(box.Binding, 1);
            Assert.That(equivalent, Is.Not.SameAs(proof));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out var replay, equivalent), Is.True);
            Assert.That(replay.Units.Single().Unit, Is.EqualTo(input.Units[1].Unit));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out _, Proof(box.Binding, 0)), Is.False);
            prepared.Dispose();
            var unsent = box.Submit(Input(32), 101, 0, Groups(schema));
            Assert.That(unsent.Accepted, Is.True);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out _, Proof(box.Binding, unsent.Units[0].Unit.Sequence)), Is.False);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay), Is.True);
            Assert.That(replay.Units.Count, Is.EqualTo(2));
        }

        [TestCase("cancel")]
        [TestCase("commit")]
        [TestCase("retire")]
        public void PreparedReplayCannotEscapeAfterItsDecoderClosesTheHeldLifetime(string action)
        {
            var source = RuntimeInputConsumptionFixtureGenerated.CreateRegistry().GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            var codec = new RuntimeTickInputOutboxReadProbe();
            var schema = new RuntimeCommandSchemaRegistry();
            schema.Register(codec, source.CommandVersion, source.CommandLayoutHash);
            schema.RegisterConsumption(source);
            schema.Seal();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            var before = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(Proof(box.Binding, 1), out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            codec.OnRead = () =>
            {
                codec.OnRead = null;
                if (action == "cancel")
                    prepared.Dispose();
                else if (action == "commit")
                    prepared.Commit();
                else
                    box.Dispose();
            };
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.False);
            Assert.That(replay, Is.Null);
            Assert.That(prepared.IsCurrent, Is.False);
            Assert.That(box.RetainedBytes, Is.EqualTo(action == "retire" ? 0 : before));
            if (action != "retire")
            {
                Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay), Is.True);
                Assert.That(replay.Units.Count, Is.EqualTo(action == "commit" ? 1 : 2));
            }
        }

        [TestCase(RuntimeCommandRejectCode.None)]
        [TestCase(RuntimeCommandRejectCode.ValidationFailed)]
        public void ReceiptScalarsAgreeWithDefensiveReceiptCopy(RuntimeCommandRejectCode reject)
        {
            var unit = new RuntimeTickInputUnitIdentity(Binding(), 1);
            var stores = reject == RuntimeCommandRejectCode.None ? new[] { new RuntimeInputStoreRevision(new NetStoreRef("tick-input", 1), 7) } : null;
            var envelope = new RuntimeTickInputReceiptEnvelope(unit, new RuntimeInputReceipt(1, 0, reject, stores));
            var copy = envelope.Receipt;
            if (copy.Stores.Length != 0)
                copy.Stores[0] = default;
            Assert.That(envelope.Accepted, Is.EqualTo(reject == RuntimeCommandRejectCode.None));
            Assert.That(envelope.RejectCode, Is.EqualTo(reject));
            if (stores != null)
                Assert.That(envelope.Receipt.Stores[0].StoreRevision, Is.EqualTo(7));
        }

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

        [TestCase(false)]
        [TestCase(true)]
        public void MixedCustodyRejectsUnsentOrFutureSparseUnitsBeforeOwningItsValidPrefix(bool futureSparse)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxUnitsPerPacket: 1));
            var input = box.Submit(Input(1), 100, 0, Groups(schema));
            var first = box.BuildPacket(0.1).Packet;
            Assert.That(first.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit.Sequence, Is.EqualTo(1));
            var invalid = new RuntimeTickInputOwnershipAck(box.Binding, 1, new[] { futureSparse ? 3UL : 2UL });
            Assert.That(box.ReceiveOwnershipAck(invalid), Is.False);
            var repeat = box.BuildPacket(0.2).Packet;
            Assert.That(repeat.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[0].Unit), "Rejected sparse coverage must leave even the valid prefix in repair.");
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 1)), Is.True);
            var remaining = box.BuildPacket(0.3).Packet;
            Assert.That(remaining.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[1].Unit));
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 2)), Is.True);
            Assert.That(box.BuildPacket(0.4).Code, Is.EqualTo(RuntimeTickInputOutboxCode.NoPacket));
        }

        [Test]
        public void CustodyCanRepeatRetiredCoverageWithoutOwningUnsentOrUnknownSuccessors()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var retired = box.Submit(Input(1), 100, 0, Groups(schema));
            Assert.That(box.BuildPacket(0.1).Ready, Is.True);
            foreach (var unit in retired.Units)
            {
                Assert.That(box.ReceiveReceipt(Receipt(unit.Unit)), Is.True);
            }
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 2)), Is.True);
            Assert.That(box.RetainedUnitCount, Is.Zero);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 1, 2 })), Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 3 })), Is.False);
            var current = box.Submit(Input(2), 101, 0, Groups(schema));
            var bytes = box.RetainedBytes;
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 1, 3 })), Is.False);
            Assert.That(box.BuildPacket(0.2).Ready, Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 1, 2, 3 })), Is.True);
            var remaining = box.BuildPacket(0.3).Packet;
            Assert.That(remaining.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(current.Units[1].Unit));
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 4)), Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 1)), Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 0, new ulong[] { 5 })), Is.False);
            Assert.That(box.BuildPacket(0.4).Code, Is.EqualTo(RuntimeTickInputOutboxCode.NoPacket));
            Assert.That(box.RetainedBytes, Is.EqualTo(bytes));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.TryReadOrigin(current.Origin, out _), Is.True);
        }

        [Test]
        public void CustodyAfterReceiptAndAppliedProofRemovesOnlyRemainingRepairNodes()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var first = box.Submit(Input(1), 100, 0, Groups(schema));
            var second = box.Submit(Input(2), 101, 0, Groups(schema));
            Assert.That(box.BuildPacket(0.1).Ready, Is.True);
            Assert.That(box.ReceiveReceipt(Receipt(first.Units[0].Unit)), Is.True);
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(first.Units[1].Unit, 7, 8, 9, 106));
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 0, new[] { consumed })), Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 3)), Is.True);
            var repair = box.BuildPacket(0.2).Packet;
            Assert.That(repair.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(second.Units[1].Unit));
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 4)), Is.True);
            Assert.That(box.BuildPacket(0.3).Code, Is.EqualTo(RuntimeTickInputOutboxCode.NoPacket));
            Assert.That(box.RetainedUnitCount, Is.EqualTo(4));
            Assert.That(box.ReceiveReceipt(Receipt(first.Units[1].Unit)), Is.True, "A previous applied proof keeps its late receipt correlation after custody stops all remaining repair.");
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 2)), Is.True);
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.TryReadOrigin(second.Origin, out _), Is.True);
        }

        [Test]
        public void ReceiptRejectsUnsentPrefixThenFinalizesOnlyItsOwnUnitAfterThePrefixIsSent()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxUnitsPerPacket: 1));
            var input = box.Submit(Input(1), 100, 0, Groups(schema));
            Assert.That(box.BuildPacket(0.1).Packet.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[0].Unit));
            var callbacks = 0;
            box.ReceiptReceived += _ => callbacks++;
            var receipt = new RuntimeTickInputReceiptEnvelope(input.Units[0].Unit, new RuntimeInputReceipt(1, 2, RuntimeCommandRejectCode.None, null));
            Assert.That(box.ReceiveReceipt(receipt), Is.False);
            Assert.That(callbacks, Is.Zero);
            Assert.That(box.BuildPacket(0.2).Packet.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[0].Unit), "An invalid cumulative prefix must not finalize or own even the receipt's sent unit.");
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 1)), Is.True);
            Assert.That(box.BuildPacket(0.3).Packet.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[1].Unit));
            Assert.That(box.ReceiveReceipt(receipt), Is.True);
            Assert.That(callbacks, Is.EqualTo(1));
            Assert.That(box.BuildPacket(0.4).Packet.Origins.SelectMany(origin => origin.Units).Single().Descriptor.Unit, Is.EqualTo(input.Units[1].Unit), "A receipt prefix validates published coverage but does not acknowledge or finalize a sibling's transport ownership.");
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.TryReadOrigin(input.Origin, out _), Is.True);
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

        [TestCase(false)]
        [TestCase(true)]
        public void SiblingSubmissionTrialsRemainIndependentAcrossCallbackMutationAndRefusal(bool rejectSecond)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var input = Input(31);
            var trials = new List<RuntimeTickInputPacket>();
            var encoded = new List<byte[]>();
            using var box = Box(schema, fits: packet =>
            {
                trials.Add(packet);
                encoded.Add(RuntimeTickInputPacketCodec.Encode(packet));
                packet.Origins[0].Payload[0] ^= 0xff;
                input.Actor = 99;
                input.Transitions.Clear();
                return !rejectSecond || trials.Count != 2;
            });
            var result = box.Submit(input, 100, 0, Groups(schema));
            Assert.That(result.Accepted, Is.EqualTo(!rejectSecond));
            Assert.That(trials.Count, Is.EqualTo(2));
            for (var i = 0; i < trials.Count; i++)
            {
                CollectionAssert.AreEqual(encoded[i], RuntimeTickInputPacketCodec.Encode(trials[i]));
                var decoded = schema.Decode(trials[i].CommandTypeId, trials[i].Origins[0].Payload, new RuntimeCommandSchemaTestContext()).Get<RuntimeInputConsumptionTestCommand>();
                Assert.That(decoded.Actor, Is.EqualTo(7));
                Assert.That(decoded.Transitions[0].Aim, Is.EqualTo(31));
                Assert.That(trials[i].Origins[0].Units[0].Descriptor.Unit.Sequence, Is.EqualTo((ulong)i + 1));
                Assert.That(trials[i].Origins[0].FirstUnitSequence, Is.EqualTo(1));
                Assert.That(trials[i].Origins[0].LastUnitSequence, Is.EqualTo(2));
            }
            if (rejectSecond)
            {
                Assert.That(box.ProducedThrough, Is.Zero);
                Assert.That(box.RetainedBytes, Is.Zero);
                var retry = box.Submit(Input(42), 101, 0, Groups(schema));
                Assert.That(retry.Accepted, Is.True);
                Assert.That(retry.Origin.Sequence, Is.EqualTo(1));
            }
            else
            {
                Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(result.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
                Assert.That(replay.Component.Actor, Is.EqualTo(7));
                Assert.That(replay.Component.Transitions[0].Aim, Is.EqualTo(31));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WholeOriginPrefixCoverageSkipsDecodeAndLeavesIndependentTailReplay(bool preparedRead)
        {
            var reads = 0;
            var probe = new RuntimeTickInputOutboxReadProbe { OnRead = () => reads++ };
            var schema = ReplayProbeSchema(probe);
            using var box = Box(schema);
            var first = box.Submit(Input(11), 100, 1.25, Groups(schema));
            var tail = box.Submit(Input(22), 101, 2.5, Groups(schema));
            box.BuildPacket(3);
            var before = box.RetainedBytes;
            var proof = Proof(box.Binding, 2);
            RuntimeTickInputAppliedRelease prepared = null;
            if (preparedRead)
                Assert.That(box.TryPrepareApplied(proof, out prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            try
            {
                Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(first.Origin, new RuntimeCommandSchemaTestContext(), out _, proof), Is.False);
                Assert.That(reads, Is.Zero);
                Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(tail.Origin, new RuntimeCommandSchemaTestContext(), out var replay, proof), Is.True);
                Assert.That(replay.Units.Select(value => value.Unit), Is.EqualTo(tail.Units.Select(value => value.Unit)));
                Assert.That(replay.CapturedAtSeconds, Is.EqualTo(2.5));
                replay.Component.Transitions.Clear();
                Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(tail.Origin, new RuntimeCommandSchemaTestContext(), out replay, proof), Is.True);
                Assert.That(replay.Component.Transitions.Single().Aim, Is.EqualTo(22));
                Assert.That(reads, Is.EqualTo(2));
            }
            finally { prepared?.Dispose(); }
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(first.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EmptyReplaySelectionFromSparseCoverageOrRejectionNeverDecodes(bool sparseCoverage)
        {
            var reads = 0;
            var probe = new RuntimeTickInputOutboxReadProbe { OnRead = () => reads++ };
            var schema = ReplayProbeSchema(probe);
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            RuntimeTickInputConsumptionProof proof = null;
            if (sparseCoverage)
                proof = Proof(box.Binding, 0, input.Units.Select(value => Consumed(value.Unit)).ToArray());
            else
            {
                foreach (var unit in input.Units)
                {
                    Assert.That(box.ReceiveReceipt(Receipt(unit.Unit, RuntimeCommandRejectCode.ValidationFailed)), Is.True);
                }
            }
            var before = box.RetainedBytes;
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out _, proof), Is.False);
            Assert.That(reads, Is.Zero);
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
        }

        [Test]
        public void ReplaySelectionKeepsSubmittedGroupOrderAcrossPartialPrefixAndSparseCoverage()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var groups = Groups(schema).Reverse().ToArray();
            var input = box.Submit(Input(31), 100, 1.25, groups);
            box.BuildPacket(1.5);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Units.Select(value => value.GroupId), Is.EqualTo(groups.Select(value => value.UnitId)));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay, Proof(box.Binding, 1)), Is.True);
            Assert.That(replay.Units.Single().Unit, Is.EqualTo(input.Units[1].Unit));
            var sparse = Proof(box.Binding, 0, new[] { Consumed(input.Units[1].Unit) });
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(input.Origin, new RuntimeCommandSchemaTestContext(), out replay, sparse), Is.True);
            Assert.That(replay.Units.Single().Unit, Is.EqualTo(input.Units[0].Unit));
            Assert.That(replay.CapturedAtSeconds, Is.EqualTo(1.25));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AppliedProofCannotCoverAnUnsentPrefixOrSparseMember(bool sparse)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            box.Submit(Input(11), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 2)), Is.True);
            var unsent = box.Submit(Input(22), 101, 0, Groups(schema));
            var proof = sparse ? Proof(box.Binding, 1, new[] { Consumed(unsent.Units[1].Unit) }) : Proof(box.Binding, 3);
            var before = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(proof, out var rejected), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(rejected, Is.Null);
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
            Assert.That(box.BuildPacket(0.2).Ready, Is.True);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 4)), Is.True);
            Assert.That(box.TryPrepareApplied(proof, out var accepted), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(box.RetainedBytes, Is.EqualTo(before + 256 + (sparse ? 2 : 3) * 16));
            accepted.Dispose();
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
        }

        [Test]
        public void InvalidSparseProofElsewhereStillRejectsBeforeDecodingAnUncoveredOrigin()
        {
            var reads = 0;
            var probe = new RuntimeTickInputOutboxReadProbe { OnRead = () => reads++ };
            var schema = ReplayProbeSchema(probe);
            using var box = Box(schema);
            var first = box.Submit(Input(11), 100, 0, Groups(schema));
            var tail = box.Submit(Input(22), 101, 0, Groups(schema));
            box.BuildPacket(0.1);
            var unsent = box.Submit(Input(33), 102, 0, Groups(schema));
            var proof = Proof(box.Binding, 2, new[] { Consumed(unsent.Units[0].Unit) });
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(first.Origin, new RuntimeCommandSchemaTestContext(), out _, proof), Is.False);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(tail.Origin, new RuntimeCommandSchemaTestContext(), out _, proof), Is.False);
            Assert.That(reads, Is.Zero);
        }

        [TestCase(0UL, 2)]
        [TestCase(4UL, 3)]
        public void PreparedSelectionCountsRetiredPrefixAndSparseFactsWithoutChargingForgottenUnits(ulong through, int retainedCount)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES));
            var inputs = Enumerable.Range(0, 4).Select(value => box.Submit(Input(value), (ulong)value, 0, Groups(schema))).ToArray();
            Assert.That(box.BuildPacket(0.1).Packet.Origins.SelectMany(origin => origin.Units).Count(), Is.EqualTo(8));
            foreach (var unit in inputs[0].Units)
            {
                Assert.That(box.ReceiveReceipt(Receipt(unit.Unit)), Is.True);
            }
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 2)), Is.True);
            Assert.That(box.RetainedUnitCount, Is.EqualTo(6));
            var sparse = through == 0 ? new[] { Consumed(inputs[0].Units[0].Unit), Consumed(inputs[1].Units[0].Unit), Consumed(inputs[3].Units[1].Unit) } : new[] { Consumed(inputs[2].Units[1].Unit) };
            var proof = Proof(box.Binding, through, sparse);
            var before = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(proof, out var prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(box.RetainedBytes, Is.EqualTo(before + 256 + retainedCount * 16));
            prepared.Dispose();
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
            Assert.That(box.TryReadOrigin(inputs[1].Origin, out _), Is.True);
            Assert.That(box.TryPrepareApplied(proof, out prepared), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            prepared.Commit();
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(inputs[3].Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Units.Count, Is.EqualTo(through == 0 ? 1 : 2));
        }

        [TestCase(-1)]
        [TestCase(0)]
        public void PreparedSelectionKeepsTheExactByteBudgetBoundary(int adjustment)
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var reference = Box(schema);
            reference.Submit(Input(11), 100, 0, Groups(schema));
            reference.Submit(Input(22), 101, 0, Groups(schema));
            var expectedBytes = reference.RetainedBytes + 256 + 3 * 16;
            using var box = Box(schema, Limits(maxBytes: expectedBytes + adjustment));
            box.Submit(Input(11), 100, 0, Groups(schema));
            var second = box.Submit(Input(22), 101, 0, Groups(schema));
            box.BuildPacket(0.1);
            var proof = Proof(box.Binding, 1, second.Units.Select(value => Consumed(value.Unit)).ToArray());
            var before = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(proof, out var prepared), Is.EqualTo(adjustment == 0 ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(box.RetainedBytes, Is.EqualTo(adjustment == 0 ? expectedBytes : before));
            prepared?.Dispose();
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(second.Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Units.Count, Is.EqualTo(2));
        }

        [Test]
        public void OwnedSparseAssignmentConflictIsRejectedAndPrefixDoesNotEraseItsDisposition()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema);
            var input = box.Submit(Input(31), 100, 0, Groups(schema));
            box.BuildPacket(0.1);
            Assert.That(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(box.Binding, 2)), Is.True);
            var consumed = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(input.Units[1].Unit, 7, 8, 9, 105));
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 0, new[] { consumed })), Is.True);
            var before = box.RetainedBytes;
            Assert.That(box.TryPrepareApplied(Proof(box.Binding, 0, new[] { Consumed(input.Units[1].Unit) }), out var conflict), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(conflict, Is.Null);
            Assert.That(box.RetainedBytes, Is.EqualTo(before));
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 2)), Is.True);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[1].Unit, RuntimeCommandRejectCode.ValidationFailed)), Is.False);
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[0].Unit, RuntimeCommandRejectCode.ValidationFailed)), Is.True, "A covered prefix does not invent an explicit disposition for a unit without a sparse fact.");
            Assert.That(box.ReceiveReceipt(Receipt(input.Units[1].Unit)), Is.True);
            Assert.That(box.RetainedBytes, Is.Zero);
        }

        [Test]
        public void AppliedReleaseDropsOnlyCompleteTouchedOriginsAndPreservesLateReceiptCorrelation()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            using var box = Box(schema, Limits(maxPacketBytes: RuntimeTickInputPacketCodec.MAX_BYTES));
            var inputs = Enumerable.Range(0, 3).Select(value => box.Submit(Input(value), (ulong)value, 0, Groups(schema))).ToArray();
            Assert.That(box.BuildPacket(0.1).Packet.Origins.SelectMany(origin => origin.Units).Count(), Is.EqualTo(6));
            Assert.That(box.TryReadOrigin(inputs[0].Origin, out var first), Is.True);
            Assert.That(box.TryReadOrigin(inputs[1].Origin, out var second), Is.True);
            var before = box.RetainedBytes;
            var firstProof = Proof(box.Binding, 1, new[] { Consumed(inputs[0].Units[1].Unit), Consumed(inputs[1].Units[0].Unit) });
            Assert.That(box.ReleaseApplied(firstProof), Is.True);
            Assert.That(box.RetainedBytes, Is.EqualTo(before - first.PayloadLength));
            Assert.That(box.TryReadOrigin(inputs[0].Origin, out _), Is.False);
            Assert.That(box.TryReadOrigin(inputs[1].Origin, out _), Is.True);
            Assert.That(box.TryReadOrigin(inputs[2].Origin, out _), Is.True);
            Assert.That(box.ReleaseApplied(firstProof), Is.True);
            Assert.That(box.RetainedBytes, Is.EqualTo(before - first.PayloadLength));
            Assert.That(box.ReleaseApplied(Proof(box.Binding, 0, new[] { Consumed(inputs[1].Units[1].Unit) })), Is.True);
            Assert.That(box.RetainedBytes, Is.EqualTo(before - first.PayloadLength - second.PayloadLength));
            Assert.That(box.TryReadOrigin(inputs[1].Origin, out _), Is.False);
            Assert.That(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(inputs[2].Origin, new RuntimeCommandSchemaTestContext(), out var replay), Is.True);
            Assert.That(replay.Units.Count, Is.EqualTo(2));
            foreach (var unit in inputs.Take(2).SelectMany(input => input.Units))
            {
                Assert.That(box.ReceiveReceipt(Receipt(unit.Unit)), Is.True);
            }
            Assert.That(box.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(box.RetainedOriginCount, Is.EqualTo(1));
            Assert.That(box.TryReadOrigin(inputs[2].Origin, out _), Is.True);
        }

        private RuntimeCommandSchemaRegistry ReplayProbeSchema(RuntimeTickInputOutboxReadProbe codec)
        {
            var source = RuntimeInputConsumptionFixtureGenerated.CreateRegistry().GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            var schema = new RuntimeCommandSchemaRegistry();
            schema.Register(codec, source.CommandVersion, source.CommandLayoutHash);
            schema.RegisterConsumption(source);
            schema.Seal();
            return schema;
        }

        private RuntimeTickInputUnitConsumption Consumed(RuntimeTickInputUnitIdentity unit) => RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(unit, 7, 8, 9, 106));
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

    public class RuntimeTickInputOutboxReadProbe : RuntimeInputConsumptionFixtureGenerated_CommandCodec_1
    {
        public Action OnRead;

        protected override RuntimeInputConsumptionTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context)
        {
            var command = base.ReadCanonicalTyped(reader, context);
            OnRead?.Invoke();
            return command;
        }
    }
}
