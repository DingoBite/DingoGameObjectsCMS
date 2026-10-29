#if UNITY_EDITOR && MIRROR
using System;
using System.Linq;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using Mirror;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Executable domain inputs joined to real protocol, journal, K1 capture, replay and common publication. No native physics.</summary>
    public class RuntimeTemporalK2HarnessTests
    {
        [TestCase(0, true)]
        [TestCase(0, false)]
        [TestCase(1, true)]
        [TestCase(1, false)]
        public void ReceiptAndSampleArrivalOrdersConvergeOnlyAtCommonHeadCommit(int connectionId, bool receiptFirst)
        {
            using var harness = new RuntimeTemporalK2Harness(connectionId, info => !receiptFirst && info.MessageType == typeof(RtTickInputReceipt) ? new RuntimeTemporalFaultDecision(delaySteps: 100) : default);
            var submitted = harness.Submit(4, 5, Tap(31, 100));
            Assert.That(submitted.Accepted, Is.True);
            Assert.That(harness.SendInputs(), Is.GreaterThan(0));
            harness.Drain();
            harness.CompleteTick(106);
            harness.Drain();
            Assert.That(harness.Transport.Deliveries.Count(value => value.Record.Info.MessageType == typeof(RtTickInputReceipt)), Is.EqualTo(receiptFirst ? 2 : 0));
            var before = harness.LocalState.Head;
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2), "Successful receipt/custody cannot release replay before application.");
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Decoded.Count, Is.EqualTo(1));
            Assert.That(harness.Applied, Is.Empty);
            Assert.That(harness.LocalState.Head, Is.EqualTo(before));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Applied.Count, Is.EqualTo(1));
            Assert.That(harness.Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(submitted.Origin, new RuntimeCommandSchemaTestContext(), out _), Is.False, "Applied prediction is gone; final-receipt correlation metadata may still be retained.");
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
            harness.Pump(200);
            harness.Drain();
            Assert.That(harness.Receipts.Count, Is.EqualTo(2));
            Assert.That(harness.Transport.Deliveries.Count(value => value.Record.Info.MessageType == typeof(RtTickInputReceipt)), Is.EqualTo(2));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.Applied.Count, Is.EqualTo(1));
        }

        [Test]
        public void PendingTenSurvivesRejectElevenAndItsOwnLateSuccessIsStillAccepted()
        {
            using var harness = new RuntimeTemporalK2Harness();
            for (var i = 1; i <= 11; i++)
            {
                Assert.That(harness.Submit(0, 0, Tap(i, (ulong)i), continuous: false, clientTick: (ulong)i).Accepted, Is.True);
            }
            harness.HeldUnits.Add(10);
            for (var i = 0; i < 11; i++)
            {
                harness.SendInputs();
                harness.Drain();
            }
            Assert.That(harness.RejectUnit(11), Is.True);
            harness.CompleteTick(106);
            harness.Drain();
            Assert.That(harness.Receipts.Any(value => value.Unit.Sequence == 11 && value.Receipt.RejectCode == RuntimeCommandRejectCode.ValidationFailed), Is.True);
            Assert.That(harness.Receipts.Any(value => value.Unit.Sequence == 10), Is.False);
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(harness.Submissions[10].Origin, new RuntimeCommandSchemaTestContext(), out _), Is.False);
            var tenth = harness.Submissions[9];
            Assert.That(harness.Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(tenth.Origin, new RuntimeCommandSchemaTestContext(), out var remaining), Is.True);
            Assert.That(remaining.Units.Single().Unit.Sequence, Is.EqualTo(10));
            harness.HeldUnits.Remove(10);
            harness.CompleteTick(109);
            harness.Drain();
            Assert.That(harness.Receipts.Any(value => value.Unit.Sequence == 10 && value.Receipt.RejectCode == RuntimeCommandRejectCode.None), Is.True);
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Apply(110), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
        }

        [Test]
        public void OneOriginsContinuousCommitPreservesItsDeferredRequiredSiblingForReplay()
        {
            using var harness = new RuntimeTemporalK2Harness();
            var submitted = harness.Submit(9, 12, Tap(47, 100));
            var orderedGroup = harness.Outbox.Schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.Single(value => value.Kind == RuntimeInputConsumptionKind.OrderedTransition).UnitId;
            var ordered = submitted.Units.Single(value => value.GroupId == orderedGroup);
            harness.HeldUnits.Add(ordered.Unit.Sequence);
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            harness.CaptureAndSend();
            harness.Drain();
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(1));
            Assert.That(harness.Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(submitted.Origin, new RuntimeCommandSchemaTestContext(), out var remaining), Is.True);
            Assert.That(remaining.ClientTick, Is.EqualTo(100));
            Assert.That(remaining.Units.Single().Unit, Is.EqualTo(ordered.Unit));
            Assert.That(remaining.Component.Transitions[0].Aim, Is.EqualTo(47));
            harness.HeldUnits.Remove(ordered.Unit.Sequence);
            harness.CompleteTick(109);
            harness.CaptureAndSend();
            harness.Drain();
            Assert.That(harness.Apply(110), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.Executions.Count, Is.EqualTo(2), "Replay and repair never execute network commands again.");
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
        }

        [Test]
        public void PartialTwoStoreFragmentsCannotIngestOrPublishUntilTheWholeSampleArrives()
        {
            using var harness = new RuntimeTemporalK2Harness(schedule: info => info.MessageType == typeof(RtCoherentSampleFragment) && info.TypeOrdinal > 1 ? new RuntimeTemporalFaultDecision(delaySteps: 100, duplicateCount: 1) : default, packetBudgetBytes: 400);
            harness.Submit(7, 8, Tap(21, 100));
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            var head = harness.LocalState.Head;
            var value = harness.ReadClientState().ToString();
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(harness.Transport.Records.Count(record => record.Info.MessageType == typeof(RtCoherentSampleFragment)), Is.GreaterThan(1));
            harness.Drain();
            Assert.That(harness.Decoded, Is.Empty);
            Assert.That(harness.Applied, Is.Empty);
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(value));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2));
            harness.Pump(200);
            harness.Drain();
            Assert.That(harness.Decoded.Select(proof => proof.Sample).Distinct().Count(), Is.EqualTo(1));
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Applied.Count, Is.EqualTo(1));
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailedReplayOrCompletionDoesNotPublishButItsConfirmedBaseStillDecodesANewDelta(bool failCompletion)
        {
            using var harness = new RuntimeTemporalK2Harness();
            harness.Submit(2, 3, Tap(19, 100));
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            harness.CaptureAndSend();
            harness.Drain();
            var head = harness.LocalState.Head;
            var value = harness.ReadClientState().ToString();
            Assert.That(harness.Apply(107, failCompletion: failCompletion, failReplay: !failCompletion), Is.Not.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(value));
            Assert.That(harness.Applied, Is.Empty);
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(2));
            Assert.That(harness.Sender.LatestDecoded.IsValid, Is.True);
            harness.CompleteTick(109);
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Decoded.Count, Is.EqualTo(2));
            Assert.That(harness.Apply(110), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Applied.Count, Is.EqualTo(1));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
        }

        [Test]
        public void AcceptedNoOpUsesCurrentRevisionsAndStillHasATerminalSampleBarrier()
        {
            using var harness = new RuntimeTemporalK2Harness();
            var revisions = harness.ServerStores.Select(store => store.StoreRevision).ToArray();
            harness.Submit(0, 0, continuous: true, ordered: false);
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            harness.Drain();
            Assert.That(harness.Receipts.Count, Is.EqualTo(1));
            Assert.That(harness.Receipts[0].Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.None));
            Assert.That(harness.ServerStores.Select(store => store.StoreRevision), Is.EqualTo(revisions));
            Assert.That(harness.Outbox.RetainedUnitCount, Is.EqualTo(1));
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Apply(107), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.ServerStores.Select(store => store.StoreRevision), Is.EqualTo(revisions));
            Assert.That(harness.ReadClientState().ToString(), Is.EqualTo(harness.ReadServerState().ToString()));
        }

        [Test]
        public void DelayedDecodeProofUsesTheExactOldBaseRetainedOutsideTheClientCacheIndex()
        {
            using var harness = new RuntimeTemporalK2Harness(clientCacheCapacity: 1, schedule: info => info.MessageType == typeof(RtCoherentSampleDecoded) ? new RuntimeTemporalFaultDecision(delaySteps: info.TypeOrdinal == 1 ? 100 : info.TypeOrdinal == 2 ? 300 : 0) : default);
            harness.Submit(2, 3, Tap(11, 100));
            harness.SendInputs();
            harness.Drain();
            harness.CompleteTick(106);
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Decoded.Count, Is.EqualTo(1));
            Assert.That(harness.Sender.LatestDecoded.IsValid, Is.False);
            harness.CompleteTick(109);
            Assert.That(harness.CaptureAndSend(forceAbsolute: true), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            harness.Drain();
            Assert.That(harness.Decoded.Count, Is.EqualTo(2));
            Assert.That(harness.ClientCache.IndexedCount, Is.EqualTo(1));
            harness.Pump(200);
            Assert.That(harness.Sender.LatestDecoded.Sample.Sequence, Is.EqualTo(1));
            var head = harness.LocalState.Head;
            harness.CompleteTick(112);
            Assert.That(harness.CaptureAndSend(), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(harness.LastCapture.Manifest.Base.Encoding, Is.EqualTo(RuntimeCoherentSampleEncoding.Delta));
            Assert.That(harness.LastCapture.Manifest.Base.Sample.Sequence, Is.EqualTo(1));
            harness.Drain();
            Assert.That(harness.Receiver.LastReceive.Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.Decoded));
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.Recoveries, Is.Empty, "An evicted cache index is not a missing receiver-owned canonical baseline.");
            harness.Pump(400);
            harness.Drain();
            Assert.That(harness.Receiver.IsRecovering, Is.False);
            Assert.That(harness.LocalState.Head, Is.EqualTo(head));
            Assert.That(harness.Apply(113), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            harness.Drain();
            Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
            Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
        }

        private static RuntimeInputConsumptionTestTransition[] Tap(int aim, ulong tick) => new[] { new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Press, aim, tick), new RuntimeInputConsumptionTestTransition(RuntimeInputConsumptionTestTransitionKind.Release, aim, tick) };
    }
}
#endif
