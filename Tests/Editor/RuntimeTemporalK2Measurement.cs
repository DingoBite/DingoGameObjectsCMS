using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Editor-only phase measurements. Stopwatch is elapsed time, not consumed thread CPU time.</summary>
    public class RuntimeTemporalK2PhaseMeasurements
    {
        public readonly RuntimeTemporalK2AllocationCalibration AllocationCalibration;
        public readonly List<RuntimeTemporalK2PhaseSample> Samples = new();
        public int Iteration;
        public bool AllocationBytesSupported => AllocationCalibration.Supported;

        public RuntimeTemporalK2PhaseMeasurements(RuntimeTemporalK2AllocationCalibration calibration)
        {
            AllocationCalibration = calibration ?? throw new ArgumentNullException(nameof(calibration));
        }

        public RuntimeTemporalK2PhaseStamp Begin() => RuntimeTemporalK2PhaseStamp.Begin(AllocationBytesSupported);

        public void Record(string phase, RuntimeTemporalK2PhaseStamp stamp) => Samples.Add(stamp.Complete(phase, Iteration));

        public T Measure<T>(string phase, Func<T> operation)
        {
            var stamp = Begin();
            try
            {
                return operation();
            }
            finally
            {
                Record(phase, stamp);
            }
        }

        public void Measure(string phase, Action operation)
        {
            var stamp = Begin();
            try
            {
                operation();
            }
            finally
            {
                Record(phase, stamp);
            }
        }
    }

    public readonly struct RuntimeTemporalK2PhaseStamp
    {
        private readonly long _started;
        private readonly long _allocated;
        private readonly int _thread;
        private readonly bool _allocationSupported;

        private RuntimeTemporalK2PhaseStamp(long started, long allocated, int thread, bool allocationSupported)
        {
            _started = started;
            _allocated = allocated;
            _thread = thread;
            _allocationSupported = allocationSupported;
        }

        public static RuntimeTemporalK2PhaseStamp Begin(bool allocationSupported)
        {
            var thread = Thread.CurrentThread.ManagedThreadId;
            var allocated = allocationSupported ? GC.GetAllocatedBytesForCurrentThread() : 0;
            return new RuntimeTemporalK2PhaseStamp(Stopwatch.GetTimestamp(), allocated, thread, allocationSupported);
        }

        public RuntimeTemporalK2PhaseSample Complete(string phase, int iteration)
        {
            var elapsed = Stopwatch.GetTimestamp() - _started;
            var sameThread = _thread == Thread.CurrentThread.ManagedThreadId;
            long? allocated = _allocationSupported && sameThread ? GC.GetAllocatedBytesForCurrentThread() - _allocated : null;
            return new RuntimeTemporalK2PhaseSample(phase, iteration, Math.Max(0, elapsed), allocated, _thread, sameThread);
        }
    }

    public class RuntimeTemporalK2AllocationCalibration
    {
        public const int PROBE_BYTES = 1024 * 1024;
        public readonly string Counter = "GC.GetAllocatedBytesForCurrentThread";
        public readonly int ProbePayloadBytes = PROBE_BYTES;
        public readonly long ObservedBytes;
        public readonly bool Supported;
        public readonly string UnsupportedReason;
        public readonly string Meaning = "Current-thread managed allocations, not live/retained memory or native allocations; null means unsupported or a changed thread.";

        public RuntimeTemporalK2AllocationCalibration()
        {
            try
            {
                _ = GC.GetAllocatedBytesForCurrentThread();
                var before = GC.GetAllocatedBytesForCurrentThread();
                var probe = new byte[PROBE_BYTES];
                ObservedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                GC.KeepAlive(probe);
                Supported = ObservedBytes >= PROBE_BYTES;
                UnsupportedReason = Supported ? null : "The known 1 MiB managed allocation was not observed by this runtime counter.";
            }
            catch (Exception error)
            {
                Supported = false;
                UnsupportedReason = $"Optional allocation counter is unavailable: {error.GetType().Name}: {error.Message}";
            }
        }
    }

    public readonly struct RuntimeTemporalK2PhaseSample
    {
        public readonly string Phase;
        public readonly int Iteration;
        public readonly long ElapsedStopwatchTicks;
        public readonly double ElapsedMilliseconds;
        public readonly long? AllocatedBytes;
        public readonly int ManagedThreadId;
        public readonly bool SameThread;

        public RuntimeTemporalK2PhaseSample(string phase, int iteration, long elapsedTicks, long? allocatedBytes, int threadId, bool sameThread)
        {
            Phase = phase;
            Iteration = iteration;
            ElapsedStopwatchTicks = elapsedTicks;
            ElapsedMilliseconds = elapsedTicks * 1000d / Stopwatch.Frequency;
            AllocatedBytes = allocatedBytes;
            ManagedThreadId = threadId;
            SameThread = sameThread;
        }
    }

    public class RuntimeTemporalK2PhaseSummary
    {
        public readonly string Phase;
        public readonly int Count;
        public readonly double MinimumMilliseconds;
        public readonly double P50Milliseconds;
        public readonly double P95Milliseconds;
        public readonly double MaximumMilliseconds;
        public readonly int AllocationSamples;
        public readonly long? P50AllocatedBytes;
        public readonly long? P95AllocatedBytes;
        public readonly long? MaximumAllocatedBytes;

        public RuntimeTemporalK2PhaseSummary(string phase, IReadOnlyList<RuntimeTemporalK2PhaseSample> samples)
        {
            Phase = phase;
            var elapsed = samples.Where(value => value.Phase == phase).Select(value => value.ElapsedMilliseconds).OrderBy(value => value).ToArray();
            Count = elapsed.Length;
            if (Count == 0)
                throw new ArgumentException("A phase summary requires measured samples.", nameof(samples));
            MinimumMilliseconds = elapsed[0];
            P50Milliseconds = elapsed[NearestRank(Count, 0.5)];
            P95Milliseconds = elapsed[NearestRank(Count, 0.95)];
            MaximumMilliseconds = elapsed[^1];
            var allocations = samples.Where(value => value.Phase == phase && value.AllocatedBytes.HasValue).Select(value => value.AllocatedBytes.Value).OrderBy(value => value).ToArray();
            AllocationSamples = allocations.Length;
            if (AllocationSamples != 0)
            {
                P50AllocatedBytes = allocations[NearestRank(AllocationSamples, 0.5)];
                P95AllocatedBytes = allocations[NearestRank(AllocationSamples, 0.95)];
                MaximumAllocatedBytes = allocations[^1];
            }
        }

        private static int NearestRank(int count, double percentile) => (int)Math.Ceiling(count * percentile) - 1;
    }

    public class RuntimeTemporalK2MeasurementEnvironment
    {
        public readonly string RecordedUtc = DateTime.UtcNow.ToString("O");
        public readonly string UnityVersion = Application.unityVersion;
        public readonly string Platform = Application.platform.ToString();
        public readonly string OperatingSystem = SystemInfo.operatingSystem;
        public readonly string Processor = SystemInfo.processorType;
        public readonly int ProcessorCount = SystemInfo.processorCount;
        public readonly string ManagedRuntime = RuntimeInformation.FrameworkDescription;
        public readonly string ClrVersion = System.Environment.Version.ToString();
        public readonly int PointerBytes = IntPtr.Size;
        public readonly int ManagedThreadId = Thread.CurrentThread.ManagedThreadId;
        public readonly long StopwatchFrequency = Stopwatch.Frequency;
        public readonly bool StopwatchIsHighResolution = Stopwatch.IsHighResolution;
        public readonly string Execution = "Unity Editor, managed technical fixtures, single process; connection 0 and 1 are separately recorded protocol routes.";
        public readonly string Contention = "Editor UI/import/compiler/other process contention is not isolated. Review the recorded environment; these results are not a target Player performance qualification.";
    }

    /// <summary>Versioned checked-in report schema; raw phases and per-run transport records are retained alongside summaries.</summary>
    public class RuntimeTemporalK2MeasurementReport
    {
        public const int SCHEMA_VERSION = 1;
        public const int WARMUP_ITERATIONS = 3;
        public const int MEASURED_ITERATIONS = 15;
        public readonly int SchemaVersion = SCHEMA_VERSION;
        public readonly RuntimeTemporalK2MeasurementEnvironment Environment = new();
        public readonly int WarmupIterations = WARMUP_ITERATIONS;
        public readonly int MeasuredIterations = MEASURED_ITERATIONS;
        public readonly string Percentiles = "Nearest rank, independently per measured phase; raw samples included. With 15 samples p95 is the maximum.";
        public readonly string Timing = "Stopwatch elapsed managed phase time is a CPU-cost proxy, not consumed CPU time. Nested phases are inclusive and must not be added. Setup, warmup, assertions and JSON output are excluded from explicit phase stamps.";
        public readonly string Memory = "Declared charged bytes and read leases are the conservative CMS accounting model, distinct from managed allocation. Lifetime budget highwaters include transient reservations. Diagnostic trace storage, Mirror pools and arbitrary custom/native allocations are outside that model; fault transport recording and queues have separate bounds.";
        public readonly string Wire = "Actual woven message lengths and actual Mirror Batcher single-message frames are measured. One message per datagram is the fixture batching policy. No socket, UDP/IP, encryption or transport-specific header bytes are claimed.";
        public readonly string Recovery = "Deterministic scheduler steps and configured simulated seconds are separate from Stopwatch elapsed recovery time. The endpoint is client applied-proof emission after the common head commit; sender delivery occurs later and is recorded separately in traffic. Receiving or decoding an absolute sample is not completion.";
        public readonly string FixedFixturePolicy = "k2/joined-synthetic/1: two Stores with one Atom component each; scheduler step0.001s, no sleeps or production tick/send-rate claim; 1200-byte unreliable packet budget; each budget64MiB/512pins; history32captures/8bindings; server cache16indexed/64retained, client cache4indexed/64retained; sender64emissions; assembly64tracked/16pending/4MiB/1024fragments/10s TTL; recovery8requests/8retries-per-maintenance/0.25s interval/10s timeout; Input512units/512origins/4MiB/1024sequence-ahead/10s age, outbox64units-per-packet; journal4bindings/512facts/32captures. Queue/evidence limits are recorded per run. Fixtures validate bounds, not calibrated production defaults.";
        public readonly string Acceptance = "Technical correctness and cleanup gates only. No statistical performance threshold or K3 native/physics capability is claimed.";
        public readonly string StopwatchSource = "https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.stopwatch";
        public readonly string AllocationSource = "https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread";
        public readonly string EditorMeasurementSource = "https://docs.unity.com/en-us/engine/6000.6/manual/analysis/profiler/profiling-applications/profiling-collect-data-introduction";
        public readonly RuntimeTemporalK2AllocationCalibration AllocationCalibration;
        public readonly List<RuntimeTemporalK2MeasurementRun> Runs;
        public readonly List<RuntimeTemporalK2PhaseSummary> Phases;
        public readonly List<RuntimeTemporalK2ScenarioSummary> Scenarios;
        public int ProtocolVersion => Runs.Count == 0 ? 0 : Runs[0].ProtocolVersion;

        public RuntimeTemporalK2MeasurementReport(RuntimeTemporalK2AllocationCalibration calibration, List<RuntimeTemporalK2MeasurementRun> runs)
        {
            AllocationCalibration = calibration;
            Runs = runs;
            var samples = runs.SelectMany(value => value.Phases).ToArray();
            Phases = samples.Select(value => value.Phase).Distinct().OrderBy(value => value, StringComparer.Ordinal).Select(value => new RuntimeTemporalK2PhaseSummary(value, samples)).ToList();
            Scenarios = runs.GroupBy(value => (value.ConnectionId, value.Encoding, value.FaultSchedule)).Select(group => new RuntimeTemporalK2ScenarioSummary(group.Key.ConnectionId, group.Key.Encoding, group.Key.FaultSchedule, group.ToArray())).ToList();
        }
    }

    public class RuntimeTemporalK2ScenarioSummary
    {
        public readonly int ConnectionId;
        public readonly string Encoding;
        public readonly string FaultSchedule;
        public readonly int Runs;
        public readonly List<RuntimeTemporalK2PhaseSummary> Phases;

        public RuntimeTemporalK2ScenarioSummary(int connectionId, string encoding, string faultSchedule, IReadOnlyList<RuntimeTemporalK2MeasurementRun> runs)
        {
            ConnectionId = connectionId; Encoding = encoding; FaultSchedule = faultSchedule; Runs = runs.Count;
            var samples = runs.SelectMany(value => value.Phases).ToArray();
            Phases = samples.Select(value => value.Phase).Distinct().OrderBy(value => value, StringComparer.Ordinal).Select(value => new RuntimeTemporalK2PhaseSummary(value, samples)).ToList();
        }
    }

    public class RuntimeTemporalK2MeasurementRun
    {
        public int Iteration;
        public int ProtocolVersion;
        public int ConnectionId;
        public string Encoding;
        public string FaultSchedule;
        public readonly int Seed = 0;
        public readonly string SeedMeaning = "No pseudorandom faults; the complete deterministic schedule is versioned and recorded.";
        public readonly string TraceVersion = "k2-measurement-trace/1; four typed continuous + required Press/Release/Cancel/Press origins at client ticks 100..103, then continuous-only client tick200 replayed at prediction boundary5 and authoritatively completed at boundary5; two-Store immutable samples";
        public readonly string RetentionMeaning = "Client cache index eviction does not discard receiver-owned decoded pins. Outbox retained counts can include applied metadata until receipts; replay availability is checked through TryReadReplay by the consumer.";
        public readonly int MaximumQueuedPackets = 4096;
        public readonly long MaximumQueuedBytes = 16 * 1024 * 1024;
        public readonly int MaximumRecordedPackets = 65536;
        public readonly long MaximumRecordedBytes = 64 * 1024 * 1024;
        public string LogicalTraceHash;
        public string SourceTraceHash;
        public string CommandCatalogHash;
        public string ConsumptionCatalogHash;
        public string ComponentSchemaHash;
        public string CoherentProfileHash;
        public readonly List<RuntimeTemporalK2PhaseSample> Phases = new();
        public readonly List<RuntimeTemporalK2TrafficSample> Traffic = new();
        public readonly List<RuntimeTemporalK2BudgetSample> Budgets = new();
        public readonly List<RuntimeTemporalK2AssignmentSample> Assignments = new();
        public readonly List<RuntimeTemporalK2RecoverySample> Recoveries = new();
        public readonly List<RuntimeTemporalK2CaptureSample> Captures = new();
        public int PacketBudgetBytes;
        public long PeakQueuedPackets;
        public long PeakQueuedBytes;
        public long FinalQueuedPackets;
        public long FinalQueuedBytes;
        public int ExecutedRequiredUnits;
        public int AppliedProofs;
        public int ReplayedUnits;
        public bool CleanupComplete;
        public long OfferedPackets;
        public long OfferedWovenBytes;
        public long OfferedBatchedBytes;
        public long DeliveredPackets;
        public long DeliveredWovenBytes;
        public long DeliveredBatchedBytes;
        public long DroppedPackets;
        public long DuplicatedPackets;
        public long RetainedRecordBytes;
        public long ClearedPackets;
        public long ClearedWovenBytes;
        public long FragmentWovenBytes => Traffic.Where(value => value.CopyIndex == 0 && value.MessageType == "RtCoherentSampleFragment").Sum(value => (long)value.WovenBytes);
        public long ControlWovenBytes => Traffic.Where(value => value.CopyIndex == 0 && value.MessageType != "RtCoherentSampleFragment" && value.MessageType != "RtTickInputPacket").Sum(value => (long)value.WovenBytes);
    }

    public readonly struct RuntimeTemporalK2CaptureSample
    {
        public readonly ulong SampleSequence;
        public readonly ulong CompletedServerTick;
        public readonly string Encoding;
        public readonly ulong ExactBaseSequence;
        public readonly string CanonicalStateHash;
        public readonly string LogicalState;

        public RuntimeTemporalK2CaptureSample(ulong sampleSequence, ulong completedServerTick, string encoding, ulong exactBaseSequence, string canonicalStateHash, string logicalState)
        {
            SampleSequence = sampleSequence; CompletedServerTick = completedServerTick; Encoding = encoding; ExactBaseSequence = exactBaseSequence; CanonicalStateHash = canonicalStateHash; LogicalState = logicalState;
        }
    }

    public readonly struct RuntimeTemporalK2TrafficSample
    {
        public readonly string Direction;
        public readonly string MessageType;
        public readonly int Channel;
        public readonly long OfferedStep;
        public readonly long DueStep;
        public readonly int CopyIndex;
        public readonly int WovenBytes;
        public readonly int BatchedBytes;
        public readonly bool Dropped;
        public readonly bool Corrupted;
        public readonly bool Adversarial;
        public readonly long? DeliveredStep;

        public RuntimeTemporalK2TrafficSample(string direction, string messageType, int channel, long offeredStep, long dueStep, int copyIndex, int wovenBytes, int batchedBytes, bool dropped, bool corrupted, bool adversarial, long? deliveredStep = null)
        {
            Direction = direction; MessageType = messageType; Channel = channel; OfferedStep = offeredStep; DueStep = dueStep; CopyIndex = copyIndex; WovenBytes = wovenBytes; BatchedBytes = batchedBytes; Dropped = dropped; Corrupted = corrupted; Adversarial = adversarial; DeliveredStep = deliveredStep;
        }
    }

    public readonly struct RuntimeTemporalK2BudgetSample
    {
        public readonly string Owner;
        public readonly long MaximumBytes;
        public readonly int MaximumReadLeases;
        public readonly long HighWaterBytes;
        public readonly int HighWaterReadLeases;
        public readonly long FinalBytes;
        public readonly int FinalReadLeases;

        public RuntimeTemporalK2BudgetSample(string owner, long maximumBytes, int maximumReadLeases, long highWaterBytes, int highWaterReadLeases, long finalBytes, int finalReadLeases)
        {
            Owner = owner; MaximumBytes = maximumBytes; MaximumReadLeases = maximumReadLeases; HighWaterBytes = highWaterBytes; HighWaterReadLeases = highWaterReadLeases; FinalBytes = finalBytes; FinalReadLeases = finalReadLeases;
        }
    }

    public readonly struct RuntimeTemporalK2AssignmentSample
    {
        public readonly ulong UnitSequence;
        public readonly ulong OriginalClientTick;
        public readonly ulong AssignedServerTick;
        public readonly string Kind;

        public RuntimeTemporalK2AssignmentSample(ulong unitSequence, ulong originalClientTick, ulong assignedServerTick, string kind)
        {
            UnitSequence = unitSequence; OriginalClientTick = originalClientTick; AssignedServerTick = assignedServerTick; Kind = kind;
        }
    }

    public readonly struct RuntimeTemporalK2RecoverySample
    {
        public readonly string Reason;
        public readonly long RequestedStep;
        public readonly long AppliedStep;
        public readonly double StepSeconds;
        public readonly long ElapsedStopwatchTicks;
        public readonly double ElapsedMilliseconds;
        public readonly long SchedulerSteps;
        public readonly double SimulatedSeconds;

        public RuntimeTemporalK2RecoverySample(string reason, long requestedStep, long appliedStep, double stepSeconds, long elapsedTicks)
        {
            Reason = reason; RequestedStep = requestedStep; AppliedStep = appliedStep; StepSeconds = stepSeconds; ElapsedStopwatchTicks = elapsedTicks; ElapsedMilliseconds = elapsedTicks * 1000d / Stopwatch.Frequency; SchedulerSteps = appliedStep - requestedStep; SimulatedSeconds = SchedulerSteps * stepSeconds;
        }
    }
}
