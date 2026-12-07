#if UNITY_EDITOR
using System;
using System.Linq;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalK2FaultTraceTests
    {
        [TestCase("tap")]
        [TestCase("two taps")]
        [TestCase("held release")]
        [TestCase("held cancel")]
        public void LostOriginalTransitionsRepairExactlyOnceAndKeepTheirCapturedAimAndTick(string trace)
        {
            using var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtTickInputPacket) ? info.TypeOrdinal == 1 ? new RuntimeTemporalFaultDecision(drop: true) : new RuntimeTemporalFaultDecision(duplicateCount: 1) : default);
            var transitions = trace == "two taps" ? new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 11), Edge(RuntimeInputConsumptionTestTransitionKind.Release, 12), Edge(RuntimeInputConsumptionTestTransitionKind.Press, 21), Edge(RuntimeInputConsumptionTestTransitionKind.Release, 22) } : trace == "tap" ? new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 11), Edge(RuntimeInputConsumptionTestTransitionKind.Release, 12) } : new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 11) };
            var submitted = harness.Submit(4, 5, transitions);
            Assert.That(submitted.Accepted, Is.True);
            Assert.That(harness.SendInputs(), Is.EqualTo(1));
            var lost = harness.Transport.Records.Single(value => value.Info.MessageType == typeof(RtTickInputPacket));
            Assert.That(lost.IsDropped, Is.True);
            var original = Read<RtTickInputPacket>(lost).Value;
            Assert.That(original.Origins.Single().Origin, Is.EqualTo(submitted.Origin));
            Assert.That(original.Origins.Single().Units.Select(value => value.Descriptor.Unit), Is.EquivalentTo(submitted.Units.Select(value => value.Unit)));
            harness.Drain();
            Assert.That(harness.Executions, Is.Empty);
            Assert.That(harness.SendInputs(), Is.EqualTo(1));
            harness.Drain();
            Assert.That(harness.Executions.Count, Is.EqualTo(2));
            var repair = harness.Transport.Records.First(value => value.Info.MessageType == typeof(RtTickInputPacket) && value.Info.TypeOrdinal == 2);
            Assert.That(Read<RtTickInputPacket>(repair).Value.Origins.Single().Origin, Is.EqualTo(submitted.Origin));
            Assert.That(harness.Transport.Records.Count(value => value.Info.MessageType == typeof(RtTickInputPacket) && value.Info.TypeOrdinal == 2), Is.EqualTo(2));
            harness.CompleteTick(106);
            harness.Drain();
            Assert.That(harness.Transitions.Select(value => value.Value.Aim), Is.EqualTo(transitions.Select(value => value.Aim)));
            Assert.That(harness.Transitions.All(value => value.Value.OriginalTick == 100 && value.AssignedTick == 106), Is.True);
            Assert.That(harness.ReadServerState().Axes, Is.EqualTo(4));
            Assert.That(harness.ReadServerState().Look, Is.EqualTo(5));
            var expectedPresses = trace == "two taps" ? 2 : 1;
            var expectedReleases = trace == "two taps" ? 2 : trace == "tap" ? 1 : 0;
            var expectedCancels = 0;
            if (trace.StartsWith("held", StringComparison.Ordinal))
            {
                var ending = trace == "held release" ? RuntimeInputConsumptionTestTransitionKind.Release : RuntimeInputConsumptionTestTransitionKind.Cancel;
                Assert.That(harness.ReadServerState().Releases, Is.Zero, "Held input does not invent a release transition.");
                Assert.That(harness.Submit(99, 99, new[] { Edge(ending, 31, 108) }, continuous: false, clientTick: 108).Accepted, Is.True);
                Assert.That(harness.SendInputs(), Is.EqualTo(1));
                harness.Drain();
                harness.CompleteTick(109);
                harness.Drain();
                expectedReleases = ending == RuntimeInputConsumptionTestTransitionKind.Release ? 1 : 0;
                expectedCancels = ending == RuntimeInputConsumptionTestTransitionKind.Cancel ? 1 : 0;
                Assert.That(harness.ReadServerState().Axes, Is.EqualTo(4), "The repaired required sibling cannot execute the full command's continuous fields.");
            }
            Assert.That(harness.ReadServerState().Presses, Is.EqualTo(expectedPresses));
            Assert.That(harness.ReadServerState().Releases, Is.EqualTo(expectedReleases));
            Assert.That(harness.ReadServerState().Cancels, Is.EqualTo(expectedCancels));
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.GreaterThan(0), "Receipts and decoded acknowledgement retain the replay trace.");
            Assert.That(harness.Apply(harness.LastCompletedTick + 1), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.Transitions.Count, Is.EqualTo(transitions.Length + (trace.StartsWith("held", StringComparison.Ordinal) ? 1 : 0)));
            Assert.That(harness.Transport.DroppedPackets, Is.EqualTo(1));
            Assert.That(harness.Transport.DuplicatedPackets, Is.GreaterThanOrEqualTo(1));
        }

        [Test]
        public void DelayedSameOriginRequiredUnitGetsTick109WhileNewerContinuousPassesItsGap()
        {
            using var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtTickInputPacket) && info.TypeOrdinal == 2 ? new RuntimeTemporalFaultDecision(delaySteps: 100, duplicateCount: 1) : default, inputUnitsPerPacket: 1);
            var submitted = harness.Submit(1, 2, new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 47), Edge(RuntimeInputConsumptionTestTransitionKind.Release, 48) });
            Assert.That(submitted.Accepted, Is.True);
            var groups = harness.Outbox.Schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            var continuousGroup = groups.Units.Single(value => value.Kind == RuntimeInputConsumptionKind.Continuous).UnitId;
            var requiredGroup = groups.Units.Single(value => value.Kind == RuntimeInputConsumptionKind.OrderedTransition).UnitId;
            var continuous = submitted.Units.Single(value => value.GroupId == continuousGroup);
            var required = submitted.Units.Single(value => value.GroupId == requiredGroup);
            Assert.That(harness.SendInputs(), Is.EqualTo(1));
            harness.Drain();
            var first = InputOffers(harness).Single();
            Assert.That(Read<RtTickInputPacket>(first).Value.Origins.Single().Units.Single().Descriptor.Unit, Is.EqualTo(continuous.Unit));
            Assert.That(harness.Executions.Single().Assignment.ServerTick, Is.EqualTo(106));
            harness.CompleteTick(106);
            harness.Drain();
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(1), "Applied capture 106 releases continuous C without consuming its still-unsent required sibling E.");
            Assert.That(harness.Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(submitted.Origin, new RuntimeCommandSchemaTestContext(), out var remaining), Is.True);
            Assert.That(remaining.ClientTick, Is.EqualTo(100));
            Assert.That(remaining.Units.Single().Unit, Is.EqualTo(required.Unit));
            Assert.That(remaining.Component.Transitions.Select(value => value.Aim), Is.EqualTo(new[] { 47, 48 }));
            Assert.That(remaining.Component.Transitions.All(value => value.OriginalTick == 100), Is.True);
            Assert.That(harness.ReplayedUnits, Is.EqualTo(1), "Only required E is replayed after the applied proof removes C.");
            Assert.That(harness.Executions.Count, Is.EqualTo(1), "Reconciliation does not execute continuous C through network command routing again.");
            Assert.That(harness.ReadClientState().Axes, Is.EqualTo(1));
            Assert.That(harness.ReadClientState().Look, Is.EqualTo(2));
            Assert.That(harness.Transitions, Is.Empty, "The server has not admitted or applied E merely because the client replayed it.");
            Assert.That(harness.SendInputs(), Is.EqualTo(1));
            var delayed = InputOffers(harness).Last();
            Assert.That(Read<RtTickInputPacket>(delayed).Value.Origins.Single().Units.Single().Descriptor.Unit, Is.EqualTo(required.Unit), "The delayed datagram actually contains this origin's required unit.");
            Assert.That(delayed.DueStep, Is.GreaterThan(harness.Step));
            var newer = harness.Submit(9, 10, continuous: true, ordered: false, clientTick: 108);
            Assert.That(newer.Accepted, Is.True);
            Assert.That(harness.SendInputs(), Is.EqualTo(1));
            var latest = Read<RtTickInputPacket>(InputOffers(harness).Last()).Value;
            Assert.That(latest.Origins.Single().Units.Single().Descriptor.Unit, Is.EqualTo(newer.Units.Single().Unit));
            Assert.That(latest.RequiredFrontier, Is.EqualTo(required.Unit.Sequence), "New continuous traffic still advertises the unresolved required frontier.");
            harness.Drain();
            harness.CompleteTick(108);
            harness.Drain();
            Assert.That(harness.ReadServerState().Axes, Is.EqualTo(9));
            Assert.That(harness.Transitions, Is.Empty);
            Assert.That(harness.Receipts.Any(value => value.Unit.Equals(required.Unit)), Is.False);
            Assert.That(harness.Registration.IsActive, Is.True);
            harness.Pump(200);
            harness.Drain();
            var admitted = harness.Executions.Single(value => value.Unit.Unit.Equals(required.Unit));
            Assert.That(admitted.Unit.Origin, Is.EqualTo(submitted.Origin));
            Assert.That(admitted.Unit.ClientTick, Is.EqualTo(100));
            Assert.That(admitted.Assignment.ServerTick, Is.EqualTo(109), "Assignment comes from actual late network admission after completed tick 108.");
            Assert.That(harness.Executions.Single(value => value.Unit.Unit.Equals(continuous.Unit)).Assignment.ServerTick, Is.EqualTo(106));
            harness.CompleteTick(109);
            harness.Drain();
            Assert.That(harness.ReadServerState().Axes, Is.EqualTo(9));
            Assert.That(harness.Transitions.Select(value => value.Value.Aim), Is.EqualTo(new[] { 47, 48 }));
            Assert.That(harness.Transitions.All(value => value.AssignedTick == 109 && value.Value.OriginalTick == 100), Is.True);
            Assert.That(harness.Executions.Count, Is.EqualTo(3), "Duplicate delayed repair cannot execute either sibling again.");
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Apply(110), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TotalInitialSampleLossRecoversThroughANewAbsoluteAndItsReliableFloorBeforeApplication(bool absoluteBeforeFloor)
        {
            var loseSamples = true;
            using var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtCoherentSampleFragment) && loseSamples ? new RuntimeTemporalFaultDecision(drop: true) : info.MessageType == typeof(RtCoherentSampleRetirement) && absoluteBeforeFloor ? new RuntimeTemporalFaultDecision(delaySteps: 40) : default, packetBudgetBytes: 400);
            harness.Submit(3, 4, new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 17) });
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            harness.Drain();
            var head = harness.LocalState.Head;
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            var lostIdentity = harness.LastCapturedIdentity;
            var lost = harness.Transport.Records.Where(value => value.Info.MessageType == typeof(RtCoherentSampleFragment)).ToArray();
            Assert.That(lost.Length, Is.GreaterThan(1));
            Assert.That(lost.All(value => value.IsDropped && Read<RtCoherentSampleFragment>(value).Value.Sample.Equals(lostIdentity)), Is.True);
            harness.Drain();
            Assert.That(harness.Decoded, Is.Empty);
            var requests = 0;
            harness.Sender.AbsoluteSampleRequested += _ => { requests++; Assert.That(harness.CaptureAndSend(forceAbsolute: true), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent)); };
            loseSamples = false;
            Assert.That(harness.RequestFreshSample(), Is.True);
            harness.Drain();
            Assert.That(requests, Is.EqualTo(1));
            Assert.That(harness.LastCapturedIdentity.Sequence, Is.GreaterThan(lostIdentity.Sequence));
            Assert.That(harness.LastCapture.Manifest.Base.Encoding, Is.EqualTo(RuntimeCoherentSampleEncoding.Absolute));
            Assert.That(harness.Decoded.Count, Is.EqualTo(1));
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.Applied, Is.Empty);
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(harness.Receiver.IsRecovering, Is.EqualTo(absoluteBeforeFloor));
            harness.Pump(harness.Step + 100);
            harness.Drain();
            Assert.That(harness.Receiver.IsRecovering, Is.False);
            Assert.That(harness.Sender.NeedsAbsolute, Is.False);
            Assert.That(harness.Receiver.RetiredThrough, Is.GreaterThanOrEqualTo(lostIdentity.Sequence));
            Assert.That(harness.Transport.Records.Where(value => value.Info.MessageType == typeof(RtCoherentSampleRecovery) || value.Info.MessageType == typeof(RtCoherentSampleRetirement) || value.Info.MessageType == typeof(RtCoherentSampleDecoded)).All(value => value.Info.Channel == RuntimeTransportDelivery.ReliableOrdered), Is.True);
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
            Assert.That(harness.Applied.Count, Is.EqualTo(1));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
        }

        [Test]
        public void CoherentPayloadCorruptionHardRetiresTheCohortWithoutDecodedOrAppliedSuccess()
        {
            var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtCoherentSampleFragment) && info.TypeOrdinal == 1 ? new RuntimeTemporalFaultDecision(corruptByteOffset: info.WovenBytes - 1, corruptXor: 0x80) : default, packetBudgetBytes: 400);
            try
            {
                harness.Submit(3, 4, new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 17) });
                harness.SendInputs();
                harness.Drain();
                harness.CompleteTick(106);
                harness.Drain();
                var head = harness.LocalState.Head;
                var client = harness.ReadClientState();
                Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                harness.Drain();
                Assert.That(harness.Transport.CorruptedPackets, Is.EqualTo(1));
                Assert.That(harness.Transport.MalformedPackets, Is.Zero);
                Assert.That(harness.Receiver.IsDisposed, Is.True);
                Assert.That(harness.Receiver.RetirementReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.ContentConflict));
                Assert.That(harness.Sender.IsDisposed, Is.True);
                Assert.That(harness.Registration.IsActive, Is.False);
                Assert.That(harness.Outbox.IsRetired, Is.True);
                Assert.That(harness.Decoded, Is.Empty);
                Assert.That(harness.Applied, Is.Empty);
                Assert.That(harness.LocalState.Head, Is.EqualTo(head));
                Assert.That(harness.ReadClientState(), Is.EqualTo(client));
                Assert.That(harness.RequestFreshSample(), Is.False, "Hard content conflict requires a new owner lifetime, not soft recovery of the corrupted stream.");
                Assert.That(harness.Receiver.RetainedCount, Is.Zero);
                Assert.That(harness.Sender.EmittedCount, Is.Zero);
                Assert.That(harness.Outbox.RetainedBytes, Is.Zero);
            }
            finally
            {
                harness.Dispose();
            }
            AssertReleased(harness);
        }

        [Test]
        public void PermanentSampleLossRetriesExactRecoveryPartitionsAndEndsWithinTheOriginalDeadline()
        {
            var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtCoherentSampleFragment) ? new RuntimeTemporalFaultDecision(drop: true) : default, packetBudgetBytes: 400);
            try
            {
                harness.Submit(1, 2, new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 7) });
                harness.SendInputs();
                harness.Drain();
                harness.CompleteTick(106);
                harness.Drain();
                var head = harness.LocalState.Head;
                harness.CaptureAndSend();
                var requests = 0;
                RuntimeCoherentSampleRetirementReason? senderReason = null;
                harness.Sender.Retired += reason => senderReason = reason;
                harness.Sender.AbsoluteSampleRequested += _ => { requests++; Assert.That(harness.CaptureAndSend(true), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent)); };
                Assert.That(harness.RequestFreshSample(), Is.True);
                harness.Drain();
                var started = harness.Now;
                for (var retry = 1; retry <= 3; retry++)
                {
                    harness.Advance(started + retry * 0.3);
                    harness.Drain();
                }
                Assert.That(requests, Is.EqualTo(1), "Reliable advisory retries cannot invent new captures.");
                var recovery = harness.OfferedFragments.Where(value => value.Sample.Sequence == 2).ToArray();
                Assert.That(recovery.Length, Is.GreaterThan(recovery.Select(value => value.Index).Distinct().Count()));
                foreach (var partition in recovery.GroupBy(value => value.Index))
                {
                    Assert.That(partition.Select(value => value.EncodedHash).Distinct().Count(), Is.EqualTo(1));
                    foreach (var fragment in partition)
                    {
                        Assert.That(fragment.CopyPayload(), Is.EqualTo(partition.First().CopyPayload()));
                        Assert.That(fragment.FragmentBytes, Is.EqualTo(partition.First().FragmentBytes));
                    }
                }
                Assert.That(harness.Receiver.IsRecovering, Is.True);
                Assert.That(harness.LocalState.Head, Is.EqualTo(head));
                Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2));
                harness.Advance(started + 10.01);
                harness.Drain();
                Assert.That(harness.Sender.IsDisposed, Is.True);
                Assert.That(senderReason, Is.EqualTo(RuntimeCoherentSampleRetirementReason.RecoveryFailed));
                Assert.That(harness.Receiver.IsDisposed, Is.True);
                Assert.That(harness.Registration.IsActive, Is.False);
                Assert.That(harness.Decoded, Is.Empty);
                Assert.That(harness.Applied, Is.Empty);
                Assert.That(harness.LocalState.Head, Is.EqualTo(head));
                Assert.That(harness.Receiver.RetainedCount, Is.Zero);
                Assert.That(harness.Sender.EmittedCount, Is.Zero);
                Assert.That(harness.OfferedFragments.Select(value => value.Sample.Sequence).Distinct(), Is.EqualTo(new ulong[] { 1, 2 }));
            }
            finally
            {
                harness.Dispose();
            }
            AssertReleased(harness);
        }

        [Test]
        public void QueuedOldPacketsReceiptsFragmentsAndLateDomainCompletionAreInertAfterClientRetirement()
        {
            var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtTickInputPacket) ? new RuntimeTemporalFaultDecision(duplicateCount: 1, duplicateSpacingSteps: 100) : info.MessageType == typeof(RtTickInputReceipt) || info.MessageType == typeof(RtCoherentSampleFragment) ? new RuntimeTemporalFaultDecision(delaySteps: 100) : default, packetBudgetBytes: 400);
            try
            {
                var submitted = harness.Submit(6, 7, new[] { Edge(RuntimeInputConsumptionTestTransitionKind.Press, 27) });
                var requiredId = harness.Outbox.Schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.Single(value => value.Kind == RuntimeInputConsumptionKind.OrderedTransition).UnitId;
                var required = submitted.Units.Single(value => value.GroupId == requiredId);
                harness.HeldUnits.Add(required.Unit.Sequence);
                harness.SendInputs();
                harness.Drain();
                var late = harness.Pending.Single(value => value.Context.Unit.Unit.Equals(required.Unit));
                Assert.That(late.Completion.IsPending, Is.True);
                harness.CompleteTick(106);
                Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                var queuedTypes = harness.Transport.Records.Where(value => value.DueStep > harness.Step).Select(value => value.Info.MessageType).ToArray();
                Assert.That(queuedTypes, Does.Contain(typeof(RtTickInputPacket)));
                Assert.That(queuedTypes, Does.Contain(typeof(RtTickInputReceipt)));
                Assert.That(queuedTypes, Does.Contain(typeof(RtCoherentSampleFragment)));
                var head = harness.LocalState.Head;
                var state = harness.ReadClientState();
                var executions = harness.Executions.Count;
                var receipts = harness.Receipts.Count;
                Assert.That(harness.Client.RetireTickInput(harness.Outbox.Binding, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.True);
                harness.Drain();
                Assert.That(harness.Registration.IsActive, Is.False);
                Assert.That(late.Completion.IsPending, Is.False);
                Assert.That(harness.Receiver.IsDisposed, Is.True);
                Assert.That(harness.Sender.IsDisposed, Is.True);
                harness.Pump(200);
                harness.Drain();
                late.Completion.Processed(harness.ServerStores);
                late.Completion.Reject(RuntimeCommandRejectCode.ValidationFailed);
                harness.TickServer.FlushCompletions();
                Assert.That(harness.Executions.Count, Is.EqualTo(executions));
                Assert.That(harness.Receipts.Count, Is.EqualTo(receipts));
                Assert.That(harness.Transitions, Is.Empty);
                Assert.That(harness.Decoded, Is.Empty);
                Assert.That(harness.Applied, Is.Empty);
                Assert.That(harness.LocalState.Head, Is.EqualTo(head));
                Assert.That(harness.ReadClientState(), Is.EqualTo(state));
                Assert.That(harness.Outbox.RetainedBytes, Is.Zero);
                Assert.That(harness.Receiver.RetainedCount, Is.Zero);
                Assert.That(harness.Sender.EmittedCount, Is.Zero);
            }
            finally
            {
                harness.Dispose();
            }
            AssertReleased(harness);
        }

        private static RuntimeTemporalFaultRecord[] InputOffers(RuntimeTemporalK2Harness harness) => harness.Transport.Records.Where(value => value.Info.MessageType == typeof(RtTickInputPacket) && value.CopyIndex == 0).ToArray();
        private static RuntimeInputConsumptionTestTransition Edge(RuntimeInputConsumptionTestTransitionKind kind, int aim, ulong tick = 100) => new(kind, aim, tick);

        private static T Read<T>(RuntimeTemporalFaultRecord record) where T : struct
        {
            var reader = new RuntimeWireReader(record.CopyWovenBytes());
            Assert.That(RuntimeWireCodec.UnpackId(reader, out var id), Is.True);
            Assert.That(id, Is.EqualTo(RuntimeWireCodec.GetMessageId<T>()));
            var value = reader.Read<T>();
            Assert.That(reader.Remaining, Is.Zero);
            return value;
        }

        private static void AssertReleased(RuntimeTemporalK2Harness harness)
        {
            Assert.That(harness.ServerBudget.RetainedBytes, Is.Zero);
            Assert.That(harness.ClientBudget.RetainedBytes, Is.Zero);
            Assert.That(harness.ServerBudget.ActiveReadLeases, Is.Zero);
            Assert.That(harness.ClientBudget.ActiveReadLeases, Is.Zero);
            Assert.That(harness.Transport.QueuedPackets, Is.Zero);
            Assert.That(harness.Transport.QueuedBytes, Is.Zero);
        }
    }
}
#endif
