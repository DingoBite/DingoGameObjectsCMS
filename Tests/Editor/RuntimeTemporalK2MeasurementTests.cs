#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using Newtonsoft.Json;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalK2MeasurementTests
    {
        public const int PACKET_BUDGET_BYTES = 1200;
        public const string FAULT_SCHEDULE = "k2-metric-faults/1: duplicate first unreliable Input at delay1/spacing1; drop all fragments emitted at completed tick2; domain requests fresh sample; all other traffic clean";

        [Test]
        public void LifetimeBudgetHighWaterIncludesReleasedWorkspaceAndLeaseCharges()
        {
            var budget = new RuntimeTemporalHistoryBudget(1024, 2);
            Assert.That(budget.TryReserve(200), Is.True);
            Assert.That(budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(budget.HighWaterRetainedBytes, Is.EqualTo(200 + 2 * RuntimeTemporalHistoryBudget.LEASE_BYTES));
            Assert.That(budget.HighWaterReadLeases, Is.EqualTo(2));
            Assert.That(budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.LeaseLimitExceeded));
            Assert.That(budget.TryReserve(1024), Is.False);
            budget.ReleaseLease();
            budget.ReleaseLease();
            Assert.That(budget.TryReserve(800), Is.True);
            budget.Release(1000);
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.HighWaterRetainedBytes, Is.EqualTo(1000));
            Assert.That(budget.HighWaterReadLeases, Is.EqualTo(2));
        }

        [Test]
        public void RefusedByteReservationCannotInventALeaseOrHighWater()
        {
            var budget = new RuntimeTemporalHistoryBudget(RuntimeTemporalHistoryBudget.LEASE_BYTES - 1, 1);
            Assert.That(budget.TryAcquireLease(), Is.EqualTo(RuntimeTemporalHistoryResult.BudgetExceeded));
            Assert.That(budget.RetainedBytes, Is.Zero);
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            Assert.That(budget.HighWaterRetainedBytes, Is.Zero);
            Assert.That(budget.HighWaterReadLeases, Is.Zero);
        }

        [Test]
        public void ReportPercentilesUseNearestRankAndDoNotTurnUnavailableAllocationsIntoZero()
        {
            var raw = Enumerable.Range(1, 15).Select(value => new RuntimeTemporalK2PhaseSample("decode", 0, value * Stopwatch.Frequency, null, 1, true)).ToArray();
            var summary = new RuntimeTemporalK2PhaseSummary("decode", raw);
            Assert.That(summary.Count, Is.EqualTo(15));
            Assert.That(summary.P50Milliseconds, Is.EqualTo(8000));
            Assert.That(summary.P95Milliseconds, Is.EqualTo(15000));
            Assert.That(summary.AllocationSamples, Is.Zero);
            Assert.That(summary.P50AllocatedBytes, Is.Null);
            Assert.That(summary.P95AllocatedBytes, Is.Null);
        }

        [Test, Explicit("Editor measurement report. Run this exact test name or the DingoCMS technical menu; no performance threshold is asserted.")]
        public void MeasureJoinedProtocolTraceAndRecovery()
        {
            var calibration = new RuntimeTemporalK2AllocationCalibration();
            for (var iteration = 0; iteration < RuntimeTemporalK2MeasurementReport.WARMUP_ITERATIONS; iteration++)
            {
                RunIteration(iteration, calibration, null);
            }
            var runs = new List<RuntimeTemporalK2MeasurementRun>();
            for (var iteration = 0; iteration < RuntimeTemporalK2MeasurementReport.MEASURED_ITERATIONS; iteration++)
            {
                RunIteration(iteration, calibration, runs);
            }
            var report = new RuntimeTemporalK2MeasurementReport(calibration, runs);
            Directory.CreateDirectory(RuntimeTemporalK2TechnicalTestMenu.RESULT_DIRECTORY);
            File.WriteAllText(RuntimeTemporalK2TechnicalTestMenu.MEASUREMENT_PATH, JsonConvert.SerializeObject(report, Formatting.Indented));
            TestContext.WriteLine($"K2: {runs.Count} measured runs; raw phases, woven/batched traffic, recovery and lifetime budget highwaters: {RuntimeTemporalK2TechnicalTestMenu.MEASUREMENT_PATH}");
        }

        private void RunIteration(int iteration, RuntimeTemporalK2AllocationCalibration calibration, List<RuntimeTemporalK2MeasurementRun> runs)
        {
            var routes = new Dictionary<(string Encoding, string Faults), RuntimeTemporalK2MeasurementRun>();
            foreach (var connectionId in new[] { 0, 1 })
            {
                foreach (var faults in new[] { false, true })
                {
                    var absolute = RunTrace(iteration, connectionId, true, faults, calibration);
                    var delta = RunTrace(iteration, connectionId, false, faults, calibration);
                    Assert.That(delta.SourceTraceHash, Is.EqualTo(absolute.SourceTraceHash), "Absolute and delta must encode the same original typed command parameters.");
                    Assert.That(delta.LogicalTraceHash, Is.EqualTo(absolute.LogicalTraceHash), "The comparison must use identical logical values and completed boundaries.");
                    Assert.That(AssignmentSignature(delta), Is.EqualTo(AssignmentSignature(absolute)), "Equal client ticks alone do not establish equal authoritative assignments.");
                    foreach (var run in new[] { absolute, delta })
                    {
                        var key = (run.Encoding, run.FaultSchedule);
                        if (connectionId == 0)
                            routes.Add(key, run);
                        else
                        {
                            var local = routes[key];
                            Assert.That(run.SourceTraceHash, Is.EqualTo(local.SourceTraceHash), "Both connection routes must consume identical original command parameters.");
                            Assert.That(run.LogicalTraceHash, Is.EqualTo(local.LogicalTraceHash), "The woven connection0/1 routes must produce identical coherent states.");
                            Assert.That(AssignmentSignature(run), Is.EqualTo(AssignmentSignature(local)));
                        }
                    }
                    runs?.Add(absolute);
                    runs?.Add(delta);
                }
            }
        }

        private RuntimeTemporalK2MeasurementRun RunTrace(int iteration, int connectionId, bool absolute, bool faults, RuntimeTemporalK2AllocationCalibration calibration)
        {
            var dropSample = false;
            RuntimeTemporalFaultDecision Schedule(RuntimeTemporalFaultOfferInfo info)
            {
                if (faults && dropSample && info.MessageType == typeof(RtCoherentSampleFragment))
                    return new RuntimeTemporalFaultDecision(drop: true);
                if (faults && info.Channel == RuntimeTransportDelivery.Unreliable && info.MessageType == typeof(RtTickInputPacket) && info.TypeOrdinal == 1)
                    return new RuntimeTemporalFaultDecision(delaySteps: 1, duplicateCount: 1, duplicateSpacingSteps: 1);
                return default;
            }
            var run = new RuntimeTemporalK2MeasurementRun { Iteration = iteration, ProtocolVersion = RuntimeProtocol.VERSION, ConnectionId = connectionId, Encoding = absolute ? "absolute" : "exact-acknowledged-base-delta", FaultSchedule = faults ? FAULT_SCHEDULE : "clean/1", PacketBudgetBytes = PACKET_BUDGET_BYTES, CommandCatalogHash = RuntimeInputConsumptionFixtureGenerated.CATALOG_HASH, ConsumptionCatalogHash = RuntimeInputConsumptionFixtureGenerated.CONSUMPTION_CATALOG_HASH };
            var measurements = new RuntimeTemporalK2PhaseMeasurements(calibration) { Iteration = iteration };
            var harness = new RuntimeTemporalK2Harness(connectionId, Schedule, packetBudgetBytes: PACKET_BUDGET_BYTES) { Measurements = measurements, OpenTick = 1 };
            try
            {
                run.ComponentSchemaHash = harness.ServerCache.Codecs.SchemaHash;
                run.CoherentProfileHash = harness.Sender.Profile.ProfileHash;
                var logicalTrace = new StringBuilder();
                var sourceTrace = new StringBuilder(RuntimeTemporalK2Harness.FIXTURE_VERSION).Append('|').Append(run.ConsumptionCatalogHash).Append('\n');
                var kinds = new[] { RuntimeInputConsumptionTestTransitionKind.Press, RuntimeInputConsumptionTestTransitionKind.Release, RuntimeInputConsumptionTestTransitionKind.Cancel, RuntimeInputConsumptionTestTransitionKind.Press };
                for (var index = 0; index < kinds.Length; index++)
                {
                    var tick = (ulong)index + 1;
                    sourceTrace.Append("actor=7;axes=").Append(index + 1).Append(";look=").Append(10 + index).Append(";kind=").Append(kinds[index]).Append(";aim=").Append(20 + index).Append(";original/client=").Append(100 + index).Append(";completed=").Append(tick).Append('\n');
                    harness.Submit(index + 1, 10 + index, new[] { new RuntimeInputConsumptionTestTransition(kinds[index], 20 + index, 100 + (ulong)index) }, clientTick: 100 + (ulong)index);
                    harness.SendInputs();
                    harness.Drain();
                    harness.CompleteTick(tick);
                    logicalTrace.Append(tick).Append(':').Append(harness.ReadServerState()).Append('\n');
                    dropSample = faults && tick == 2;
                    Assert.That(harness.CaptureAndSend(absolute), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                    dropSample = false;
                    harness.Drain();
                    if (faults && tick == 2)
                    {
                        var requestedAt = harness.Transport.CurrentStep;
                        long? completedElapsed = null;
                        long appliedStep = 0;
                        var started = Stopwatch.GetTimestamp();
                        void ObserveApplied(RuntimeCoherentAppliedProof proof)
                        {
                            completedElapsed = Stopwatch.GetTimestamp() - started;
                            appliedStep = harness.Step;
                        }
                        harness.Receiver.AppliedProof += ObserveApplied;
                        try
                        {
                            Assert.That(harness.RequestFreshSample(), Is.True);
                            harness.Drain();
                            Assert.That(harness.CaptureAndSend(absolute), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                            harness.Drain();
                            Assert.That(harness.Apply(tick), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                            harness.Drain();
                        }
                        finally
                        {
                            harness.Receiver.AppliedProof -= ObserveApplied;
                        }
                        Assert.That(completedElapsed.HasValue, Is.True, "Recovery ends at the real common-head applied proof callback.");
                        Assert.That(harness.Sender.LatestApplied.Sample, Is.EqualTo(harness.LastCapturedIdentity));
                        run.Recoveries.Add(new RuntimeTemporalK2RecoverySample("whole-sample-loss/domain-expectation", requestedAt, appliedStep, RuntimeTemporalK2Harness.STEP_SECONDS, completedElapsed.Value));
                    }
                    else
                    {
                        Assert.That(harness.Apply(tick), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                        harness.Drain();
                    }
                    Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
                }
                var finalState = harness.ReadServerState();
                Assert.That(finalState.Axes, Is.EqualTo(4));
                Assert.That(finalState.Look, Is.EqualTo(13));
                Assert.That(finalState.Presses, Is.EqualTo(2));
                Assert.That(finalState.Releases, Is.EqualTo(1));
                Assert.That(finalState.Cancels, Is.EqualTo(1));
                Assert.That(finalState.AimSum, Is.EqualTo(86));
                Assert.That(finalState.TransitionCount, Is.EqualTo(4));
                Assert.That(finalState.TraceHash, Is.EqualTo(4936705));
                sourceTrace.Append("actor=7;axes=9;look=19;continuous-only;client=200;assigned/completed=5\n");
                harness.Submit(9, 19, ordered: false, clientTick: 200);
                harness.SendInputs();
                harness.Drain();
                Assert.That(harness.Apply(5), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                harness.Drain();
                Assert.That(harness.ReadClientState().Axes, Is.EqualTo(9));
                Assert.That(harness.ReadServerState().Axes, Is.EqualTo(4), "The tail must perform genuine prediction replay before its authoritative completion.");
                Assert.That(harness.ReplayedUnits, Is.GreaterThan(0));
                harness.CompleteTick(5);
                logicalTrace.Append("5:").Append(harness.ReadServerState()).Append('\n');
                Assert.That(harness.CaptureAndSend(absolute), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                harness.Drain();
                Assert.That(harness.Apply(5), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                harness.Drain();
                Assert.That(harness.ReadClientState(), Is.EqualTo(harness.ReadServerState()));
                run.LogicalTraceHash = Hash(logicalTrace.ToString());
                run.SourceTraceHash = Hash(sourceTrace.ToString());
                run.ReplayedUnits = harness.ReplayedUnits;
                foreach (var capture in harness.Captures)
                {
                    var manifest = capture.Manifest;
                    run.Captures.Add(new RuntimeTemporalK2CaptureSample(manifest.Sample.Sequence, manifest.Boundary.CompletedTick, manifest.Base.Encoding.ToString(), manifest.Base.Sample.Sequence, manifest.CanonicalStateHash, capture.State.ToString()));
                }
                Assert.That(run.Captures[0].Encoding, Is.EqualTo(RuntimeCoherentSampleEncoding.Absolute.ToString()));
                if (absolute)
                    Assert.That(run.Captures.All(value => value.Encoding == RuntimeCoherentSampleEncoding.Absolute.ToString()), Is.True);
                else
                    Assert.That(run.Captures.Any(value => value.Encoding == RuntimeCoherentSampleEncoding.Delta.ToString()), Is.True, "The delta measurement must actually emit exact-base delta samples.");
                run.ExecutedRequiredUnits = harness.Executions.Count(value => value.Kind == RuntimeInputConsumptionKind.OrderedTransition);
                Assert.That(run.ExecutedRequiredUnits, Is.EqualTo(4));
                Assert.That(harness.Executions.Count(value => value.Kind == RuntimeInputConsumptionKind.Continuous), Is.EqualTo(5));
                foreach (var execution in harness.Executions)
                {
                    run.Assignments.Add(new RuntimeTemporalK2AssignmentSample(execution.Unit.Unit.Sequence, execution.Unit.ClientTick, execution.Assignment.ServerTick, execution.Kind.ToString()));
                }
                run.Phases.AddRange(measurements.Samples);
                Assert.That(harness.Outbox.RetainedUnitCount, Is.Zero);
                Assert.That(run.Phases.Select(value => value.Phase), Does.Contain("capture"));
                Assert.That(run.Phases.Select(value => value.Phase), Does.Contain("encode-send"));
                Assert.That(run.Phases.Select(value => value.Phase), Does.Contain("decode-confirmed"));
                Assert.That(run.Phases.Select(value => value.Phase), Does.Contain("apply"));
                Assert.That(run.Phases.Select(value => value.Phase), Does.Contain("replay"));
            }
            finally
            {
                harness.Dispose();
            }
            foreach (var record in harness.Transport.Records)
            {
                long? delivered = null;
                foreach (var delivery in harness.Transport.Deliveries)
                {
                    if (ReferenceEquals(delivery.Record, record))
                    {
                        delivered = delivery.DeliveredStep;
                        break;
                    }
                }
                run.Traffic.Add(new RuntimeTemporalK2TrafficSample(record.Info.Direction.ToString(), record.Info.MessageType?.Name ?? "unknown", (int)record.Info.Channel, record.Info.OfferedStep, record.DueStep, record.CopyIndex, record.WovenBytes, record.BatchedBytes, record.IsDropped, record.IsCorrupted, record.IsAdversarial, delivered));
            }
            run.PeakQueuedPackets = harness.Transport.PeakQueuedPackets;
            run.PeakQueuedBytes = harness.Transport.PeakQueuedBytes;
            run.OfferedPackets = harness.Transport.OfferedPackets;
            run.OfferedWovenBytes = harness.Transport.OfferedWovenBytes;
            run.OfferedBatchedBytes = harness.Transport.OfferedBatchedBytes;
            run.DeliveredPackets = harness.Transport.DeliveredPackets;
            run.DeliveredWovenBytes = harness.Transport.DeliveredWovenBytes;
            run.DeliveredBatchedBytes = harness.Transport.DeliveredBatchedBytes;
            run.DroppedPackets = harness.Transport.DroppedPackets;
            run.DuplicatedPackets = harness.Transport.DuplicatedPackets;
            run.RetainedRecordBytes = harness.Transport.RetainedRecordBytes;
            run.ClearedPackets = harness.Transport.ClearedPackets;
            run.ClearedWovenBytes = harness.Transport.ClearedWovenBytes;
            run.AppliedProofs = run.Traffic.Count(value => value.MessageType == "RtCoherentSampleApplied" && value.DeliveredStep.HasValue);
            run.Budgets.Add(Budget("server-history-cache-journal-sender", harness.ServerBudget));
            run.Budgets.Add(Budget("client-history-state-cache-receiver", harness.ClientBudget));
            run.FinalQueuedPackets = harness.Transport.QueuedPackets;
            run.FinalQueuedBytes = harness.Transport.QueuedBytes;
            run.CleanupComplete = run.Budgets.All(value => value.FinalBytes == 0 && value.FinalReadLeases == 0) && run.FinalQueuedPackets == 0 && run.FinalQueuedBytes == 0;
            Assert.That(run.Budgets.All(value => value.HighWaterBytes <= value.MaximumBytes && value.HighWaterReadLeases <= value.MaximumReadLeases), Is.True);
            Assert.That(run.PeakQueuedPackets, Is.LessThanOrEqualTo(run.MaximumQueuedPackets));
            Assert.That(run.PeakQueuedBytes, Is.LessThanOrEqualTo(run.MaximumQueuedBytes));
            Assert.That(run.CleanupComplete, Is.True, "All K1/K2 charges, read pins and queued datagrams must have a terminal cleanup path.");
            return run;
        }

        private static RuntimeTemporalK2BudgetSample Budget(string owner, RuntimeTemporalHistoryBudget budget) => new(owner, budget.MaxRetainedBytes, budget.MaxReadLeases, budget.HighWaterRetainedBytes, budget.HighWaterReadLeases, budget.RetainedBytes, budget.ActiveReadLeases);
        private static string AssignmentSignature(RuntimeTemporalK2MeasurementRun run) => string.Join(";", run.Assignments.Select(value => $"{value.UnitSequence}:{value.OriginalClientTick}:{value.AssignedServerTick}:{value.Kind}"));

        private static string Hash(string value)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(value)).Select(item => item.ToString("x2")));
        }
    }
}
#endif
