using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using Newtonsoft.Json;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Opt-in technical measurements. No production rate, budget or storage policy is selected by these results.</summary>
    public class RuntimeTemporalPerformanceTests
    {
        public const int WARMUP_ITERATIONS = 3;
        public const int MEASURED_ITERATIONS = 15;
        public const int REPLAY_STEPS = 8;
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private RuntimePatchCodecRegistry _registry;
        private GameObject _coroutineParent;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _registry = _generated.GetGeneratedRegistry();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeTemporalPerformanceTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test, Explicit("Technical temporal benchmark: writes Temp/K1Temporal254/phase6/performance.json; run this test explicitly in EditMode."), Category("TemporalPerformance")]
        public void MeasureTypedHistoryAndClosedWorkspaceCosts()
        {
            var allocationBytesCalibration = new RuntimeTemporalPerformanceByteCalibration();
            var configurations = new[]
            {
                new RuntimeTemporalPerformanceConfiguration(1, 0, 8, 1),
                new RuntimeTemporalPerformanceConfiguration(1, 0, 8, 1, "all"),
                new RuntimeTemporalPerformanceConfiguration(16, 0, 8, 1),
                new RuntimeTemporalPerformanceConfiguration(16, 0, 8, 16, "all"),
                new RuntimeTemporalPerformanceConfiguration(64, 0, 8, 1),
                new RuntimeTemporalPerformanceConfiguration(64, 0, 8, 64, "all"),
                new RuntimeTemporalPerformanceConfiguration(256, 0, 8, 1),
                new RuntimeTemporalPerformanceConfiguration(256, 0, 8, 256, "all"),
                new RuntimeTemporalPerformanceConfiguration(64, 0, 32, 1),
                new RuntimeTemporalPerformanceConfiguration(64, 0, 32, 64, "all"),
                new RuntimeTemporalPerformanceConfiguration(16, 256, 8, 1),
                new RuntimeTemporalPerformanceConfiguration(64, 256, 8, 64, "all"),
            };
            var scenarios = new List<RuntimeTemporalPerformanceScenarioResult>();
            foreach (var configuration in configurations)
            {
                using var scenario = new RuntimeTemporalPerformanceScenario(_registry, configuration, allocationBytesCalibration);
                var result = scenario.Run();
                Assert.That(result.RingEntries, Is.EqualTo(configuration.RingCapacity));
                scenarios.Add(result);
            }
            var report = new RuntimeTemporalPerformanceReport(_registry.SchemaHash, allocationBytesCalibration, scenarios);
            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            var output = Path.Combine(projectRoot, "Temp", "K1Temporal254", "phase6", "performance.json");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            File.WriteAllText(output, JsonConvert.SerializeObject(report, Formatting.Indented));
            TestContext.WriteLine($"Temporal benchmark: {scenarios.Count} scenarios, {MEASURED_ITERATIONS} measured iterations per phase; {output}");
        }
    }

    public readonly struct RuntimeTemporalPerformanceConfiguration
    {
        public readonly int Components;
        public readonly int PayloadIntegers;
        public readonly int RingCapacity;
        public readonly int ChangedComponents;
        public readonly string ChangeMode;
        public string Name => $"n{Components}-payload{PayloadIntegers}-ring{RingCapacity}-{ChangeMode}";

        public RuntimeTemporalPerformanceConfiguration(int components, int payloadIntegers, int ringCapacity, int changedComponents, string changeMode = "sparse")
        {
            Components = components;
            PayloadIntegers = payloadIntegers;
            RingCapacity = ringCapacity;
            ChangedComponents = changedComponents;
            ChangeMode = changeMode;
        }
    }

    public class RuntimeTemporalPerformanceByteCalibration
    {
        public const int PROBE_BYTES = 1024 * 1024;
        public readonly string Counter = "GC.GetAllocatedBytesForCurrentThread";
        public readonly int ProbePayloadBytes = PROBE_BYTES;
        public readonly long ObservedBytes;
        public readonly bool CounterSupported;
        public readonly string UnsupportedMeaning = "Null allocation bytes means this counter failed its known-allocation control; it does not mean zero allocations.";

        public RuntimeTemporalPerformanceByteCalibration()
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var probe = new byte[PROBE_BYTES];
            ObservedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(probe);
            CounterSupported = ObservedBytes >= PROBE_BYTES;
        }
    }

    public class RuntimeTemporalPerformanceEventCalibration
    {
        public const int RECORDER_CAPACITY = 65536;
        public readonly string Counter = "ProfilerRecorder/Internal/GC.Alloc";
        public readonly string Options = "CollectOnlyOnCurrentThread; no SumAllSamplesInFrame; no wrapping";
        public readonly int Capacity = RECORDER_CAPACITY;
        public readonly bool RecorderValid;
        public readonly bool CounterSupported;
        public readonly string MarkerUnit;
        public readonly int? EmptyActionEvents;
        public readonly int? ProbeActionEvents;
        public readonly int ProbePayloadBytes = RuntimeTemporalPerformanceByteCalibration.PROBE_BYTES;
        public readonly string UnsupportedReason;

        public RuntimeTemporalPerformanceEventCalibration(bool valid, bool supported, string unit, int? emptyEvents, int? probeEvents, string reason)
        {
            RecorderValid = valid;
            CounterSupported = supported;
            MarkerUnit = unit;
            EmptyActionEvents = emptyEvents;
            ProbeActionEvents = probeEvents;
            UnsupportedReason = reason;
        }

        public static RuntimeTemporalPerformanceEventCalibration Create(ref ProfilerRecorder recorder, bool allocationBytesSupported)
        {
            try
            {
                recorder = new ProfilerRecorder(ProfilerCategory.Internal, "GC.Alloc", RECORDER_CAPACITY, ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
                if (!recorder.Valid)
                    return new RuntimeTemporalPerformanceEventCalibration(false, false, null, null, null, "GC.Alloc recorder is unavailable.");
                var unit = recorder.UnitType.ToString();
                for (var i = 0; i < RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS; i++)
                {
                    recorder.Reset();
                    recorder.Start();
                    var warmup = RuntimeTemporalPerformanceStamp.Begin(allocationBytesSupported);
                    warmup.End(0, 0);
                    recorder.Stop();
                }
                recorder.Reset();
                recorder.Start();
                var empty = RuntimeTemporalPerformanceStamp.Begin(allocationBytesSupported);
                empty.End(0, 0);
                recorder.Stop();
                var emptyCount = recorder.Count;
                var emptySaturated = recorder.WrappedAround || emptyCount >= recorder.Capacity;
                recorder.Reset();
                recorder.Start();
                var probeStamp = RuntimeTemporalPerformanceStamp.Begin(allocationBytesSupported);
                var probe = new byte[RuntimeTemporalPerformanceByteCalibration.PROBE_BYTES];
                GC.KeepAlive(probe);
                probeStamp.End(0, 0);
                recorder.Stop();
                var probeCount = recorder.Count;
                var probeSaturated = recorder.WrappedAround || probeCount >= recorder.Capacity;
                var supported = emptyCount == 0 && probeCount >= 1 && !emptySaturated && !probeSaturated;
                return new RuntimeTemporalPerformanceEventCalibration(true, supported, unit, emptyCount, probeCount, supported ? null : "Empty action must record zero GC.Alloc events and a known 1 MiB allocation must record at least one unsaturated event.");
            }
            catch (Exception exception)
            {
                if (recorder.Valid)
                    recorder.Stop();
                return new RuntimeTemporalPerformanceEventCalibration(recorder.Valid, false, null, null, null, $"{exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    public class RuntimeTemporalPerformanceScenario : IDisposable
    {
        public const long MAX_RETAINED_BYTES = 256 * 1024 * 1024;
        public const int MAX_READ_LEASES = 512;
        private readonly RuntimeTemporalPerformanceConfiguration _configuration;
        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly RuntimeTemporalHistory _history;
        private readonly RuntimeTemporalState _state;
        private readonly RuntimeTemporalReadLease _baseline;
        private readonly RuntimeStore _store;
        private readonly RuntimePatchCodecContext _context;
        private readonly RuntimeSessionTestScope _session;
        private readonly GameRuntimeObject[] _objects;
        private readonly RuntimeTemporalComponentHandle[] _components;
        private readonly Action<RuntimeSnapshotFixture_GRC> _mutate;
        private readonly Dictionary<string, RuntimeTemporalPerformanceSeries> _series = new();
        private readonly Func<RuntimeTemporalHistoryResult> _restoreAction;
        private readonly Func<RuntimeTemporalHistoryResult> _replayAction;
        private readonly Func<RuntimeTemporalHistoryResult> _sealAction;
        private readonly Func<RuntimeTemporalHistoryResult> _prepareAction;
        private readonly Func<RuntimeTemporalHistoryResult> _commitAction;
        private readonly Func<RuntimeTemporalHistoryResult> _captureAction;
        private readonly Func<RuntimeTemporalHistoryResult> _readAction;
        private readonly Func<RuntimeTemporalHistoryResult> _noopAction;
        private RuntimeTemporalWorkspace _workspace;
        private RuntimeTemporalCandidate _candidate;
        private RuntimeTemporalPublication _plan;
        private RuntimeTemporalCaptureHandle _capture;
        private ulong _boundary = 100;
        private int _iteration;
        private int _nextCount;
        private long _checksum;
        private long _peakDeclaredBytes;
        private int _peakReadPins;
        private readonly long _initialDeclaredBytes;
        private readonly RuntimeTemporalPerformanceByteCalibration _allocationBytesCalibration;
        private readonly RuntimeTemporalPerformanceEventCalibration _allocationEventCalibration;
        private ProfilerRecorder _allocationRecorder;
        private bool _disposed;

        public RuntimeTemporalPerformanceScenario(RuntimePatchCodecRegistry registry, RuntimeTemporalPerformanceConfiguration configuration, RuntimeTemporalPerformanceByteCalibration allocationBytesCalibration)
        {
            _configuration = configuration;
            _allocationBytesCalibration = allocationBytesCalibration;
            _session = new RuntimeSessionTestScope(label: configuration.Name, preserveInstalledRuntimeTypes: true);
            try
            {
                _store = _session.Session.Stores.GetOrAddRuntimeStore("temporal-performance");
                _objects = new GameRuntimeObject[configuration.Components];
                _components = new RuntimeTemporalComponentHandle[configuration.Components];
                var typeId = registry.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
                for (var i = 0; i < _objects.Length; i++)
                {
                    _objects[i] = _store.Create();
                    _objects[i].AddOrReplaceById(typeId, CreateValue(100 + i, configuration.PayloadIntegers));
                }
                _store.FlushToQuiescence();
                _budget = new RuntimeTemporalHistoryBudget(MAX_RETAINED_BYTES, MAX_READ_LEASES);
                _history = new RuntimeTemporalHistory(registry, _budget, configuration.RingCapacity, configuration.Components, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC)));
                for (var i = 0; i < _components.Length; i++)
                {
                    Require(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, _objects[i].InstanceId, out _components[i]));
                }
                Require(_history.CaptureCompleted(++_boundary, out _capture));
                Require(_history.TryCreateState(_capture, out _state));
                Require(_state.TryReadHead(_state.Head, out var initial));
                using (initial)
                {
                    Require(_state.BeginConfirmed(default, ++_boundary, new[] { new RuntimeTemporalStoreRevision(_store, _store.StoreRevision) }, out var seed));
                    using (seed)
                    {
                        Require(seed.RestoreStructure(initial));
                        Require(seed.CommitConfirmed(out _));
                    }
                }
                Require(_state.TryReadConfirmed(_state.Confirmed, out _baseline));
                for (var i = 1; i < configuration.RingCapacity; i++)
                {
                    Require(_history.CaptureCompleted(++_boundary, out _capture));
                }
                _context = RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm);
                _mutate = value => value.Count = _nextCount;
                _restoreAction = RestoreClosedWorkspace;
                _replayAction = ReplayCowWorkspace;
                _sealAction = SealFrame;
                _prepareAction = Prepare;
                _commitAction = Commit;
                _captureAction = Capture;
                _readAction = ReadAllIndexed;
                _noopAction = NoopRoundtrip;
                AddSeries("restore_closed_workspace");
                AddSeries("replay_cow_8_steps");
                AddSeries("seal_sparse_frame");
                AddSeries("prepare_publication");
                AddSeries("commit_publication");
                AddSeries("capture_full_typed_graph");
                AddSeries("read_pin_and_copy_all_indexed");
                AddSeries("noop_workspace_seal_prepare_commit");
                _initialDeclaredBytes = _budget.RetainedBytes;
                _allocationEventCalibration = RuntimeTemporalPerformanceEventCalibration.Create(ref _allocationRecorder, allocationBytesCalibration.CounterSupported);
                ObserveBudget();
            }
            catch
            {
                ReleaseResources();
                throw;
            }
        }

        public RuntimeTemporalPerformanceScenarioResult Run()
        {
            for (var iteration = 0; iteration < RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS + RuntimeTemporalPerformanceTests.MEASURED_ITERATIONS; iteration++)
            {
                var measured = iteration >= RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS;
                Measure("noop_workspace_seal_prepare_commit", _noopAction, measured);
                VerifyValues(false);
            }
            for (_iteration = 0; _iteration < RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS + RuntimeTemporalPerformanceTests.MEASURED_ITERATIONS; _iteration++)
            {
                var measured = _iteration >= RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS;
                Measure("restore_closed_workspace", _restoreAction, measured);
                Measure("replay_cow_8_steps", _replayAction, measured);
                Measure("seal_sparse_frame", _sealAction, measured);
                _workspace.Dispose();
                _workspace = null;
                Measure("prepare_publication", _prepareAction, measured);
                Measure("commit_publication", _commitAction, measured);
                _plan.Dispose();
                _plan = null;
                _candidate.Dispose();
                _candidate = null;
                var expectedChecksum = VerifyValues(true);
                Measure("capture_full_typed_graph", _captureAction, measured);
                Measure("read_pin_and_copy_all_indexed", _readAction, measured);
                Assert.That(_checksum, Is.EqualTo(expectedChecksum));
                Assert.That(_budget.ActiveReadLeases, Is.EqualTo(1));
                Assert.That(_history.Count, Is.EqualTo(_configuration.RingCapacity));
            }
            var series = new List<RuntimeTemporalPerformanceSeriesResult>();
            foreach (var value in _series.Values)
            {
                series.Add(value.Summarize());
            }
            return new RuntimeTemporalPerformanceScenarioResult(_configuration, _allocationEventCalibration, _history.Count, _initialDeclaredBytes, _budget.RetainedBytes, _peakDeclaredBytes, _budget.ActiveReadLeases, _peakReadPins, series);
        }

        private void AddSeries(string name) => _series.Add(name, new RuntimeTemporalPerformanceSeries(name));

        private void Measure(string name, Func<RuntimeTemporalHistoryResult> action, bool measured)
        {
            var recordEvents = _allocationEventCalibration.CounterSupported;
            if (recordEvents)
            {
                _allocationRecorder.Reset();
                _allocationRecorder.Start();
            }
            var stamp = RuntimeTemporalPerformanceStamp.Begin(_allocationBytesCalibration.CounterSupported);
            RuntimeTemporalHistoryResult result;
            RuntimeTemporalPerformanceSample sample;
            try
            {
                result = action();
                sample = stamp.End(_budget.RetainedBytes, _budget.ActiveReadLeases);
            }
            finally
            {
                if (recordEvents)
                    _allocationRecorder.Stop();
            }
            if (recordEvents)
            {
                var saturated = _allocationRecorder.WrappedAround || _allocationRecorder.Count >= _allocationRecorder.Capacity;
                sample = sample.WithAllocationEvents(saturated ? null : _allocationRecorder.Count, saturated);
            }
            Require(result);
            ObserveBudget();
            if (measured)
                _series[name].Samples.Add(sample);
        }

        private RuntimeTemporalHistoryResult RestoreClosedWorkspace()
        {
            var result = _state.BeginPrediction(_state.Confirmed, ++_boundary, out var workspace);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (workspace)
            {
                result = workspace.RestoreStructure(_baseline);
                ObserveBudget();
                return result;
            }
        }

        private RuntimeTemporalHistoryResult ReplayCowWorkspace()
        {
            var result = _state.BeginPrediction(_state.Confirmed, ++_boundary, out _workspace);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            for (var step = 0; step < RuntimeTemporalPerformanceTests.REPLAY_STEPS; step++)
            {
                // One completed simulation step has no schema mutation. The other seven change Count only.
                if (step == 0)
                    continue;
                _nextCount = 10_000 + _iteration * 16 + step;
                for (var i = 0; i < _configuration.ChangedComponents; i++)
                {
                    result = _workspace.Mutate(_components[i], _mutate);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                }
            }
            ObserveBudget();
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeTemporalHistoryResult SealFrame()
        {
            var result = _workspace.Seal(out _candidate);
            ObserveBudget();
            return result;
        }

        private RuntimeTemporalHistoryResult Prepare()
        {
            var result = _state.PreparePublication(_candidate, _context, out _plan);
            ObserveBudget();
            return result;
        }

        private RuntimeTemporalHistoryResult Commit() => _plan.Commit();
        private RuntimeTemporalHistoryResult Capture() => _history.CaptureCompleted(++_boundary, out _capture);

        private RuntimeTemporalHistoryResult ReadAllIndexed()
        {
            var result = _history.TryRead(_capture, out var lease);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (lease)
            {
                _checksum = 0;
                for (var i = 0; i < lease.ComponentCount; i++)
                {
                    _checksum += ((RuntimeSnapshotFixture_GRC)lease.CopyComponent(i)).Count;
                }
                ObserveBudget();
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeTemporalHistoryResult NoopRoundtrip()
        {
            var result = _state.BeginPrediction(_state.Confirmed, ++_boundary, out var workspace);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (workspace)
            {
                result = workspace.Seal(out var candidate);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                using (candidate)
                {
                    result = _state.PreparePublication(candidate, _context, out var plan);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    using (plan)
                    {
                        ObserveBudget();
                        return plan.Commit();
                    }
                }
            }
        }

        private long VerifyValues(bool changed)
        {
            long checksum = 0;
            for (var i = 0; i < _objects.Length; i++)
            {
                var expected = changed && i < _configuration.ChangedComponents ? _nextCount : 100 + i;
                var value = _objects[i].TakeRO<RuntimeSnapshotFixture_GRC>();
                Assert.That(value.Count, Is.EqualTo(expected));
                Assert.That(value.Numbers?.Count ?? 0, Is.EqualTo(_configuration.PayloadIntegers));
                checksum += expected;
            }
            return checksum;
        }

        private void ObserveBudget()
        {
            _peakDeclaredBytes = Math.Max(_peakDeclaredBytes, _budget.RetainedBytes);
            _peakReadPins = Math.Max(_peakReadPins, _budget.ActiveReadLeases);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseResources();
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
        }

        private void ReleaseResources()
        {
            try
            {
                if (_allocationRecorder.Valid)
                    _allocationRecorder.Dispose();
                _plan?.Dispose();
                _candidate?.Dispose();
                _workspace?.Dispose();
                _baseline?.Dispose();
                _state?.Dispose();
                _history?.Dispose();
            }
            finally
            {
                _session.Dispose();
            }
        }

        private static RuntimeSnapshotFixture_GRC CreateValue(int count, int payloadIntegers)
        {
            var value = new RuntimeSnapshotFixture_GRC { Count = count };
            if (payloadIntegers == 0)
                return value;
            value.Numbers = new List<int>(payloadIntegers);
            for (var i = 0; i < payloadIntegers; i++)
            {
                value.Numbers.Add(i);
            }
            return value;
        }

        private static void Require(RuntimeTemporalHistoryResult result)
        {
            if (result != RuntimeTemporalHistoryResult.Success)
                throw new InvalidOperationException($"Temporal benchmark operation failed: {result}.");
        }
    }

    public readonly struct RuntimeTemporalPerformanceStamp
    {
        private readonly long _allocated;
        private readonly long _started;
        private readonly int _gen0;
        private readonly int _gen1;
        private readonly int _gen2;
        private readonly bool _allocationBytesSupported;

        private RuntimeTemporalPerformanceStamp(long allocated, int gen0, int gen1, int gen2, long started, bool allocationBytesSupported)
        {
            _allocated = allocated;
            _gen0 = gen0;
            _gen1 = gen1;
            _gen2 = gen2;
            _started = started;
            _allocationBytesSupported = allocationBytesSupported;
        }

        public static RuntimeTemporalPerformanceStamp Begin(bool allocationBytesSupported)
        {
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);
            var allocated = allocationBytesSupported ? GC.GetAllocatedBytesForCurrentThread() : 0;
            return new RuntimeTemporalPerformanceStamp(allocated, gen0, gen1, gen2, Stopwatch.GetTimestamp(), allocationBytesSupported);
        }

        public RuntimeTemporalPerformanceSample End(long declaredBytes, int readPins)
        {
            var elapsed = Stopwatch.GetTimestamp() - _started;
            long? allocated = _allocationBytesSupported ? GC.GetAllocatedBytesForCurrentThread() - _allocated : null;
            return new RuntimeTemporalPerformanceSample(elapsed * 1000.0 / Stopwatch.Frequency, allocated, GC.CollectionCount(0) - _gen0, GC.CollectionCount(1) - _gen1, GC.CollectionCount(2) - _gen2, declaredBytes, readPins);
        }
    }

    public readonly struct RuntimeTemporalPerformanceSample
    {
        public readonly double Milliseconds;
        public readonly long? AllocatedBytes;
        public readonly int? AllocationEvents;
        public readonly bool AllocationEventsSaturated;
        public readonly int Gen0Collections;
        public readonly int Gen1Collections;
        public readonly int Gen2Collections;
        public readonly long DeclaredRetainedBytesAfter;
        public readonly int ReadPinsAfter;

        public RuntimeTemporalPerformanceSample(double milliseconds, long? allocatedBytes, int gen0, int gen1, int gen2, long declaredBytes, int readPins, int? allocationEvents = null, bool allocationEventsSaturated = false)
        {
            Milliseconds = milliseconds;
            AllocatedBytes = allocatedBytes;
            Gen0Collections = gen0;
            Gen1Collections = gen1;
            Gen2Collections = gen2;
            DeclaredRetainedBytesAfter = declaredBytes;
            ReadPinsAfter = readPins;
            AllocationEvents = allocationEvents;
            AllocationEventsSaturated = allocationEventsSaturated;
        }

        public RuntimeTemporalPerformanceSample WithAllocationEvents(int? events, bool saturated) => new(Milliseconds, AllocatedBytes, Gen0Collections, Gen1Collections, Gen2Collections, DeclaredRetainedBytesAfter, ReadPinsAfter, events, saturated);
    }

    public class RuntimeTemporalPerformanceSeries
    {
        public readonly string Name;
        public readonly List<RuntimeTemporalPerformanceSample> Samples = new();
        public RuntimeTemporalPerformanceSeries(string name) => Name = name;
        public RuntimeTemporalPerformanceSeriesResult Summarize() => new(Name, Samples);
    }

    public class RuntimeTemporalPerformanceSeriesResult
    {
        public readonly string Name;
        public readonly int Count;
        public readonly double MinMilliseconds;
        public readonly double P50Milliseconds;
        public readonly double P95Milliseconds;
        public readonly double MaxMilliseconds;
        public readonly int AllocatedByteSamples;
        public readonly long? MinAllocatedBytes;
        public readonly long? P50AllocatedBytes;
        public readonly long? P95AllocatedBytes;
        public readonly long? MaxAllocatedBytes;
        public readonly int AllocationEventSamples;
        public readonly int SaturatedAllocationEventSamples;
        public readonly int? MinAllocationEvents;
        public readonly int? P50AllocationEvents;
        public readonly int? P95AllocationEvents;
        public readonly int? MaxAllocationEvents;
        public readonly int Gen0Collections;
        public readonly int Gen1Collections;
        public readonly int Gen2Collections;
        public readonly RuntimeTemporalPerformanceSample[] Samples;

        public RuntimeTemporalPerformanceSeriesResult(string name, List<RuntimeTemporalPerformanceSample> samples)
        {
            Name = name;
            Samples = samples.ToArray();
            Count = Samples.Length;
            var times = new double[Count];
            var allocations = new List<long>();
            var events = new List<int>();
            for (var i = 0; i < Count; i++)
            {
                times[i] = Samples[i].Milliseconds;
                if (Samples[i].AllocatedBytes.HasValue)
                    allocations.Add(Samples[i].AllocatedBytes.Value);
                if (Samples[i].AllocationEvents.HasValue)
                    events.Add(Samples[i].AllocationEvents.Value);
                if (Samples[i].AllocationEventsSaturated)
                    SaturatedAllocationEventSamples++;
                Gen0Collections += Samples[i].Gen0Collections;
                Gen1Collections += Samples[i].Gen1Collections;
                Gen2Collections += Samples[i].Gen2Collections;
            }
            Array.Sort(times);
            allocations.Sort();
            events.Sort();
            MinMilliseconds = times[0];
            P50Milliseconds = times[(int)Math.Ceiling(Count * 0.5) - 1];
            P95Milliseconds = times[(int)Math.Ceiling(Count * 0.95) - 1];
            MaxMilliseconds = times[^1];
            AllocatedByteSamples = allocations.Count;
            if (AllocatedByteSamples > 0)
            {
                MinAllocatedBytes = allocations[0];
                P50AllocatedBytes = allocations[(int)Math.Ceiling(AllocatedByteSamples * 0.5) - 1];
                P95AllocatedBytes = allocations[(int)Math.Ceiling(AllocatedByteSamples * 0.95) - 1];
                MaxAllocatedBytes = allocations[^1];
            }
            AllocationEventSamples = events.Count;
            if (AllocationEventSamples > 0)
            {
                MinAllocationEvents = events[0];
                P50AllocationEvents = events[(int)Math.Ceiling(AllocationEventSamples * 0.5) - 1];
                P95AllocationEvents = events[(int)Math.Ceiling(AllocationEventSamples * 0.95) - 1];
                MaxAllocationEvents = events[^1];
            }
        }
    }

    public class RuntimeTemporalPerformanceScenarioResult
    {
        public readonly string Name;
        public readonly RuntimeTemporalPerformanceConfiguration Configuration;
        public readonly RuntimeTemporalPerformanceEventCalibration AllocationEventCalibration;
        public readonly int RingEntries;
        public readonly int ReplaySteps = RuntimeTemporalPerformanceTests.REPLAY_STEPS;
        public readonly int NoopReplaySteps = 1;
        public readonly int SchemaMutationsPerIteration;
        public readonly string MutatedFields = "Count only; payload list remains unchanged";
        public readonly string Reader = "Pinned completed capture; CopyComponent(index) for every selected component";
        public readonly long InitialDeclaredRetainedBytes;
        public readonly long FinalDeclaredRetainedBytes;
        public readonly long PeakObservedDeclaredRetainedBytes;
        public readonly int FinalReadPins;
        public readonly int PeakObservedReadPins;
        public readonly List<RuntimeTemporalPerformanceSeriesResult> Phases;

        public RuntimeTemporalPerformanceScenarioResult(RuntimeTemporalPerformanceConfiguration configuration, RuntimeTemporalPerformanceEventCalibration allocationEventCalibration, int ringEntries, long initialBytes, long finalBytes, long peakBytes, int finalPins, int peakPins, List<RuntimeTemporalPerformanceSeriesResult> phases)
        {
            Name = configuration.Name;
            Configuration = configuration;
            AllocationEventCalibration = allocationEventCalibration;
            RingEntries = ringEntries;
            SchemaMutationsPerIteration = configuration.ChangedComponents * (RuntimeTemporalPerformanceTests.REPLAY_STEPS - 1);
            InitialDeclaredRetainedBytes = initialBytes;
            FinalDeclaredRetainedBytes = finalBytes;
            PeakObservedDeclaredRetainedBytes = peakBytes;
            FinalReadPins = finalPins;
            PeakObservedReadPins = peakPins;
            Phases = phases;
        }
    }

    public class RuntimeTemporalPerformanceReport
    {
        public readonly string RecordedUtc = DateTime.UtcNow.ToString("O");
        public readonly string UnityVersion = Application.unityVersion;
        public readonly string Platform = Application.platform.ToString();
        public readonly string OperatingSystem = SystemInfo.operatingSystem;
        public readonly string Processor = SystemInfo.processorType;
        public readonly int ProcessorCount = SystemInfo.processorCount;
        public readonly string ManagedRuntime = RuntimeInformation.FrameworkDescription;
        public readonly string ClrVersion = Environment.Version.ToString();
        public readonly int PointerBytes = IntPtr.Size;
        public readonly int ManagedThreadId = Thread.CurrentThread.ManagedThreadId;
        public readonly long StopwatchFrequency = Stopwatch.Frequency;
        public readonly int WarmupIterations = RuntimeTemporalPerformanceTests.WARMUP_ITERATIONS;
        public readonly int MeasuredIterations = RuntimeTemporalPerformanceTests.MEASURED_ITERATIONS;
        public readonly long MaxDeclaredRetainedBytes = RuntimeTemporalPerformanceScenario.MAX_RETAINED_BYTES;
        public readonly int MaxReadLeases = RuntimeTemporalPerformanceScenario.MAX_READ_LEASES;
        public readonly string PercentileMethod = "Nearest rank; with 15 samples p95 is the maximum; raw samples included";
        public readonly string Scope = "Unity Editor managed code; generated schema codecs; setup, schema compilation, warmup, verification and JSON writing excluded";
        public readonly string Exclusions = "No native physics, network, gameplay, structural lifecycle, performance pass/fail threshold, forced GC, production setting change or raw binary storage implementation";
        public readonly string AllocationMeasurement = "Managed bytes are nullable and reported only after a known 1 MiB control validates GC.GetAllocatedBytesForCurrentThread. Current-thread GC.Alloc events use ProfilerRecorder.Count, not marker sample Value (which can be TimeNanoseconds). Event counts are null when unsupported or saturated. Declared retained budget remains a separate conservative model.";
        public readonly string RecorderScope = "A reusable 65536-sample native recorder is reset/started before the timing stamp and stopped after the end stamp; recording overhead is present during elapsed time, while Reset/Start/Stop calls are outside it. Events include stamp/bookkeeping within this bracket; an empty bracket is calibrated to zero. No SumAllSamplesInFrame and no frame/global allocation metric are used. Native recorder storage is excluded from the CMS declared budget.";
        public readonly string ProfilerDocumentation = "https://docs.unity.com/en-us/engine/6000.5/script-reference/unity/profiling/profilerrecorderoptions/collectonlyoncurrentthread";
        public readonly RuntimeTemporalPerformanceByteCalibration AllocationByteCalibration;
        public bool AllocationCounterSupported => AllocationByteCalibration.CounterSupported;
        public readonly string SchemaHash;
        public readonly List<RuntimeTemporalPerformanceScenarioResult> Scenarios;

        public RuntimeTemporalPerformanceReport(string schemaHash, RuntimeTemporalPerformanceByteCalibration allocationByteCalibration, List<RuntimeTemporalPerformanceScenarioResult> scenarios)
        {
            SchemaHash = schemaHash;
            AllocationByteCalibration = allocationByteCalibration;
            Scenarios = scenarios;
        }
    }
}
