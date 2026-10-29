#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using Newtonsoft.Json;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSamplePerformanceTests
    {
        public const string RESULT_DIRECTORY = "Temp/K2Performance257";
        public const string REPORT_PATH = RESULT_DIRECTORY + "/scaled-codec.json";
        public const int WARMUP_ITERATIONS = 3;
        public const int MEASURED_ITERATIONS = 15;

        [Test, Explicit("Scaled Editor codec/cache measurements. Run the exact method or the DingoCMS technical menu; no wall-time threshold is asserted.")]
        public void MeasureScaledCanonicalCacheAndCodecCosts()
        {
            Directory.CreateDirectory(RESULT_DIRECTORY);
            if (File.Exists(REPORT_PATH))
                File.Delete(REPORT_PATH);
            var calibration = new RuntimeTemporalK2AllocationCalibration();
            var results = new List<RuntimeCoherentSamplePerformanceResult>();
            foreach (var mixed in new[] { false, true })
            {
                foreach (var count in new[] { 1, 32, 256, 1024 })
                {
                    foreach (var mode in new[] { "absolute", "sparse-delta", "unchanged-delta", "dense-delta" })
                    {
                        var scenario = new RuntimeCoherentSamplePerformanceScenario(mixed, count, mode, calibration);
                        results.Add(scenario.Run());
                    }
                }
            }
            var sourceBytes = File.ReadAllBytes(SourcePath());
            using var sha = SHA256.Create();
            var sourceHash = string.Concat(sha.ComputeHash(sourceBytes).Select(value => value.ToString("x2")));
            var report = new RuntimeCoherentSamplePerformanceReport(calibration, results, sourceHash);
            File.WriteAllText(REPORT_PATH, JsonConvert.SerializeObject(report, Formatting.Indented));
            TestContext.WriteLine($"Coherent sample performance: {results.Count} scenarios, {MEASURED_ITERATIONS} measured iterations/stage; fixture {sourceHash}; {REPORT_PATH}");
        }

        private static string SourcePath([CallerFilePath] string source = null) => source;
    }

    public class RuntimeCoherentSamplePerformanceScenario
    {
        public const long MAX_RETAINED_BYTES = 128 * 1024 * 1024;
        public const int MAX_READ_LEASES = 32;
        private readonly bool _mixed;
        private readonly int _count;
        private readonly string _mode;
        private readonly RuntimePatchCodecRegistry _registry;
        private readonly RuntimeCoherentSampleProfile _profile;
        private readonly RuntimeCoherentSampleProfileRegistry _profiles;
        private readonly RuntimeCoherentObjectPresence[] _objects;
        private readonly RuntimeCoherentComponentPresence[] _slots;
        private readonly GameRuntimeComponent[] _expected;
        private readonly RuntimeCoherentSampleValue[] _baseValues;
        private readonly RuntimeCoherentSampleValue[] _targetValues;
        private readonly RuntimeCoherentSampleReferenceMap _sourceReferences;
        private readonly RuntimeCoherentSampleReferenceMap _targetReferences;
        private readonly RuntimeTemporalK2PhaseMeasurements _measurements;
        private readonly NetStoreRef _store = new(new FixedString32Bytes("coherent-scaled-257"), 4);
        private readonly RuntimeCoherentStreamIdentity _stream = new(257, 1, 1, 1);
        private readonly string _baseHash;
        private readonly string _targetHash;

        public RuntimeCoherentSamplePerformanceScenario(bool mixed, int count, string mode, RuntimeTemporalK2AllocationCalibration calibration)
        {
            _mixed = mixed; _count = count; _mode = mode;
            _measurements = new RuntimeTemporalK2PhaseMeasurements(calibration);
            _registry = new RuntimePatchCodecRegistry(mixed ? RuntimeInputConsumptionFixtureGenerated.CATALOG_HASH : RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
            if (mixed)
                _registry.Register(new RuntimeInputConsumptionFixtureGenerated_CommandCodec_1());
            else
                _registry.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            _profile = new RuntimeCoherentSampleProfile(mixed ? "performance/mixed-257" : "performance/atom-257", 1, _registry.SchemaHash, "canonical", 1, new string('b', 64), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile);
            _profiles.Seal();
            _objects = new RuntimeCoherentObjectPresence[count];
            _slots = new RuntimeCoherentComponentPresence[count];
            _expected = new GameRuntimeComponent[count];
            _baseValues = new RuntimeCoherentSampleValue[count];
            _targetValues = new RuntimeCoherentSampleValue[count];
            for (var index = 0; index < count; index++)
            {
                var id = index + 1;
                _objects[index] = new RuntimeCoherentObjectPresence(_store, id, 1, RuntimeCoherentPresence.Present);
                _slots[index] = new RuntimeCoherentComponentPresence(_store, id, 1, 1, RuntimeCoherentPresence.Present);
                var changed = mode == "absolute" || mode == "dense-delta" || mode == "sparse-delta" && index == 0;
                var baseline = CreateValue(id, false);
                _expected[index] = CreateValue(id, changed);
                _baseValues[index] = new RuntimeCoherentSampleValue(_slots[index], new RuntimeComponentValueSnapshot(_registry, baseline));
                _targetValues[index] = new RuntimeCoherentSampleValue(_slots[index], new RuntimeComponentValueSnapshot(_registry, _expected[index]));
            }
            _sourceReferences = References(1);
            _targetReferences = References(9);
            _baseHash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, _sourceReferences.Context, _objects, _baseValues);
            _targetHash = RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, _sourceReferences.Context, _objects, _targetValues);
        }

        public RuntimeCoherentSamplePerformanceResult Run()
        {
            var result = new RuntimeCoherentSamplePerformanceResult(_mixed ? "generated-mixed-variable-list" : "generated-atom-reference", _count, _mode, _registry.SchemaHash, _profile.ProfileHash, _targetHash);
            var serverBudget = new RuntimeTemporalHistoryBudget(MAX_RETAINED_BYTES, MAX_READ_LEASES);
            var clientBudget = new RuntimeTemporalHistoryBudget(MAX_RETAINED_BYTES, MAX_READ_LEASES);
            var server = new RuntimeCoherentSampleCache(_registry, _profile, _stream, serverBudget, 2, 4);
            var client = new RuntimeCoherentSampleCache(_registry, _profile, _stream, clientBudget, 2, 4);
            var encoder = new RuntimeCoherentSampleCodec(_registry, _profiles, server);
            var decoder = new RuntimeCoherentSampleCodec(_registry, _profiles, client);
            RuntimeCoherentSampleLease baseline = null;
            RuntimeCoherentSampleLease decodedBase = null;
            try
            {
                if (_mode != "absolute")
                {
                    var baseManifest = Manifest(10, _baseHash, null);
                    Success(server.TryStoreDecoded(baseManifest, _sourceReferences, _baseValues, out baseline));
                    Success(decoder.Decode(encoder.Encode(baseline), References(7), null, out decodedBase));
                }
                for (var iteration = -RuntimeCoherentSamplePerformanceTests.WARMUP_ITERATIONS; iteration < RuntimeCoherentSamplePerformanceTests.MEASURED_ITERATIONS; iteration++)
                {
                    _measurements.Iteration = iteration;
                    var sequence = (ulong)(100 + iteration + RuntimeCoherentSamplePerformanceTests.WARMUP_ITERATIONS);
                    var manifest = Manifest(sequence, _targetHash, baseline);
                    var measuredHash = _measurements.Measure("canonical-hash", () => RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, _sourceReferences.Context, _objects, _targetValues));
                    Assert.That(measuredHash, Is.EqualTo(_targetHash));
                    RuntimeCoherentSampleLease sample = null;
                    RuntimeCoherentSampleLease decoded = null;
                    try
                    {
                        var admitted = _measurements.Measure("cache-admit", () => server.TryStoreDecoded(manifest, _sourceReferences, _targetValues, out sample));
                        Success(admitted);
                        var encoded = _measurements.Measure("encode", () => encoder.Encode(sample, baseline));
                        var decodedResult = _measurements.Measure("decode", () => decoder.Decode(encoded, _targetReferences, decodedBase, out decoded));
                        Success(decodedResult);
                        Assert.That(decoded.Frame.Manifest.ManifestHash, Is.EqualTo(manifest.ManifestHash));
                        Assert.That(decoded.Frame.Manifest.CanonicalStateHash, Is.EqualTo(_targetHash));
                        Assert.That(decoded.Frame.Count, Is.EqualTo(_count));
                        var header = decoder.ReadHeader(encoded);
                        Assert.That(header.SampleBase.Encoding, Is.EqualTo(baseline == null ? RuntimeCoherentSampleEncoding.Absolute : RuntimeCoherentSampleEncoding.Delta));
                        if (baseline != null)
                            Assert.That(header.SampleBase.Sample, Is.EqualTo(baseline.Frame.Manifest.Sample));
                        VerifyValues(decoded, decodedBase);
                        if (iteration == 0)
                            Assert.That(decoder.Encode(decoded, decodedBase), Is.EqualTo(encoded), "Canonical wire bytes must survive exact-base decode and local epoch remapping.");
                        if (iteration >= 0)
                            result.Wire.Add(new RuntimeCoherentSamplePerformanceWire(iteration, encoded, manifest.ManifestHash, header.SampleBase.Sample.Sequence));
                    }
                    finally
                    {
                        decoded?.Dispose();
                        sample?.Dispose();
                    }
                }
                result.Raw.AddRange(_measurements.Samples.Where(value => value.Iteration >= 0));
                result.Phases.AddRange(result.Raw.Select(value => value.Phase).Distinct().Select(phase => new RuntimeTemporalK2PhaseSummary(phase, result.Raw)));
            }
            finally
            {
                decodedBase?.Dispose();
                baseline?.Dispose();
                client.Dispose();
                server.Dispose();
            }
            result.ServerBudget = Budget("server", serverBudget);
            result.ClientBudget = Budget("client", clientBudget);
            Assert.That(serverBudget.RetainedBytes, Is.Zero);
            Assert.That(clientBudget.RetainedBytes, Is.Zero);
            Assert.That(serverBudget.ActiveReadLeases, Is.Zero);
            Assert.That(clientBudget.ActiveReadLeases, Is.Zero);
            Assert.That(result.Raw.Count, Is.EqualTo(4 * RuntimeCoherentSamplePerformanceTests.MEASURED_ITERATIONS));
            return result;
        }

        private GameRuntimeComponent CreateValue(int id, bool changed)
        {
            if (!_mixed)
                return new RuntimeInputConsumptionAtomTestCommand { Cell = new Vector2Int(id, 2), Grid = new int2(3, 4), Hash = new Hash128(5, 6, 7, 8), Motion = new float2(id + (changed ? 10000 : 0), id + 1), Target = new RuntimeInstance { StoreId = _store.StoreId, Id = id % _count + 1, Epoch = 1 } };
            var transitions = new List<RuntimeInputConsumptionTestTransition>();
            for (var index = 0; index < 1 + id % 5 + (changed ? 1 : 0); index++)
            {
                transitions.Add(new RuntimeInputConsumptionTestTransition((RuntimeInputConsumptionTestTransitionKind)(index % 3), id * 10 + index + (changed ? 900 : 0), (ulong)(100 + index)));
            }
            return new RuntimeInputConsumptionTestCommand { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = id + (changed ? 10000 : 0), Look = -id }, Transitions = transitions };
        }

        private RuntimeCoherentSampleManifest Manifest(ulong sequence, string stateHash, RuntimeCoherentSampleLease baseline)
        {
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            return new RuntimeCoherentSampleManifest(new RuntimeCoherentSampleIdentity(_stream, sequence), new RuntimeCoherentSampleBoundary(7, 8, 9, sequence), sampleBase, _profile, stateHash, new string('c', 64), new[] { new RuntimeCoherentStoreDependency(_store, sequence) }, _objects, _slots, Array.Empty<RuntimeCoherentDependency>());
        }

        private RuntimeCoherentSampleReferenceMap References(uint epoch) => new(new[] { new RuntimeCoherentStoreEpoch(_store, epoch) }, _objects, Array.Empty<RuntimeCoherentDependency>());

        private void VerifyValues(RuntimeCoherentSampleLease decoded, RuntimeCoherentSampleLease decodedBase)
        {
            for (var index = 0; index < _count; index++)
            {
                var id = index + 1;
                if (_mixed)
                {
                    var expected = (RuntimeInputConsumptionTestCommand)_expected[index];
                    var copy = decoded.Frame.Copy<RuntimeInputConsumptionTestCommand>(_store, id);
                    if (copy.Actor != expected.Actor || copy.Motion.Axes != expected.Motion.Axes || copy.Motion.Look != expected.Motion.Look || copy.Transitions.Count != expected.Transitions.Count)
                        Assert.Fail($"Mixed scalar/count mismatch at object {id}.");
                    for (var transition = 0; transition < copy.Transitions.Count; transition++)
                    {
                        var actual = copy.Transitions[transition];
                        var wanted = expected.Transitions[transition];
                        if (actual.Kind != wanted.Kind || actual.Aim != wanted.Aim || actual.OriginalTick != wanted.OriginalTick)
                            Assert.Fail($"Mixed ordered collection mismatch at object {id}, transition {transition}.");
                    }
                    copy.Transitions.Clear();
                    Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionTestCommand>(_store, id).Transitions.Count, Is.EqualTo(expected.Transitions.Count));
                }
                else
                {
                    var expected = (RuntimeInputConsumptionAtomTestCommand)_expected[index];
                    var copy = decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, id);
                    if (copy.Cell != expected.Cell || !copy.Grid.Equals(expected.Grid) || !copy.Hash.Equals(expected.Hash) || !copy.Motion.Equals(expected.Motion) || copy.Target.Id != expected.Target.Id || !copy.Target.StoreId.Equals(_store.StoreId) || copy.Target.Epoch != 9)
                        Assert.Fail($"Atom scalar/reference mismatch at object {id}.");
                    copy.Motion = new float2(-1, -2);
                    Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, id).Motion, Is.EqualTo(expected.Motion));
                    if (decodedBase != null)
                        Assert.That(decodedBase.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(_store, id).Target.Epoch, Is.EqualTo(7));
                }
            }
            if (_mixed)
                Assert.That(_targetValues[0].Values.Copy<RuntimeInputConsumptionTestCommand>().Transitions.Count, Is.EqualTo(((RuntimeInputConsumptionTestCommand)_expected[0]).Transitions.Count));
            else
                Assert.That(_targetValues[0].Values.Copy<RuntimeInputConsumptionAtomTestCommand>().Target.Epoch, Is.EqualTo(1));
        }

        private static RuntimeTemporalK2BudgetSample Budget(string owner, RuntimeTemporalHistoryBudget budget) => new(owner, budget.MaxRetainedBytes, budget.MaxReadLeases, budget.HighWaterRetainedBytes, budget.HighWaterReadLeases, budget.RetainedBytes, budget.ActiveReadLeases);
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }

    public readonly struct RuntimeCoherentSamplePerformanceWire
    {
        public readonly int Iteration;
        public readonly int EncodedBytes;
        public readonly string EncodedSha256;
        public readonly string ManifestHash;
        public readonly ulong ExactBaseSequence;
        public RuntimeCoherentSamplePerformanceWire(int iteration, byte[] encoded, string manifestHash, ulong exactBaseSequence)
        {
            Iteration = iteration; EncodedBytes = encoded.Length; ManifestHash = manifestHash; ExactBaseSequence = exactBaseSequence;
            using var sha = SHA256.Create();
            EncodedSha256 = string.Concat(sha.ComputeHash(encoded).Select(value => value.ToString("x2")));
        }
    }

    public class RuntimeCoherentSamplePerformanceResult
    {
        public readonly string Fixture;
        public readonly int Components;
        public readonly string Mode;
        public readonly string SchemaHash;
        public readonly string ProfileHash;
        public readonly string CanonicalStateHash;
        public readonly List<RuntimeTemporalK2PhaseSample> Raw = new();
        public readonly List<RuntimeTemporalK2PhaseSummary> Phases = new();
        public readonly List<RuntimeCoherentSamplePerformanceWire> Wire = new();
        public RuntimeTemporalK2BudgetSample ServerBudget;
        public RuntimeTemporalK2BudgetSample ClientBudget;
        public RuntimeCoherentSamplePerformanceResult(string fixture, int components, string mode, string schemaHash, string profileHash, string stateHash) { Fixture = fixture; Components = components; Mode = mode; SchemaHash = schemaHash; ProfileHash = profileHash; CanonicalStateHash = stateHash; }
    }

    public class RuntimeCoherentSamplePerformanceReport
    {
        public readonly int SchemaVersion = 1;
        public readonly string FixtureVersion = "coherent-scaled-257/1";
        public readonly string FixtureSourceSha256;
        public readonly string RunId = Guid.NewGuid().ToString("N");
        public readonly string RecordedUtc = DateTime.UtcNow.ToString("O");
        public readonly int ProtocolVersion = RuntimeProtocol.VERSION;
        public readonly string UnityVersion = Application.unityVersion;
        public readonly string Platform = Application.platform.ToString();
        public readonly string OperatingSystem = SystemInfo.operatingSystem;
        public readonly string Processor = SystemInfo.processorType;
        public readonly int ProcessorCount = SystemInfo.processorCount;
        public readonly string ManagedRuntime = RuntimeInformation.FrameworkDescription;
        public readonly int PointerBytes = IntPtr.Size;
        public readonly long StopwatchFrequency = Stopwatch.Frequency;
        public readonly bool StopwatchIsHighResolution = Stopwatch.IsHighResolution;
        public readonly int WarmupIterations = RuntimeCoherentSamplePerformanceTests.WARMUP_ITERATIONS;
        public readonly int MeasuredIterations = RuntimeCoherentSamplePerformanceTests.MEASURED_ITERATIONS;
        public readonly string Timing = "Stopwatch elapsed Editor managed phase time, a CPU-cost proxy. Each operation is stamped independently. Cache admission and decode include their own canonical hash validation; do not add nested responsibilities as exclusive timings. Immutable source construction, baseline cache/codec setup, manifest construction, assertions, percentiles and output are outside phase stamps. Editor/compiler/import/UI/process contention remains present; no Player/native/network performance claim or wall-time gate.";
        public readonly string Configuration = "Deterministic, no RNG/clock/World/Store/socket/native physics. Generated Atom with references and mixed command with variable ordered transition lists. Counts1/32/256/1024, absolute dense target, one-component sparse delta, unchanged delta and all-component dense delta; source-local epoch1, client baseepoch7, targetepoch9. Sparse Atom changes Motion.x; mixed changes Motion.Axes and ordered list content/length. All deltas use exact sequence10 despite later cache indices. New target identity each iteration. Each cache indexed2/retained4; each budget128MiB/32pins. Held leases survive index eviction.";
        public readonly string Memory = "Current-thread managed allocation is nullable and enabled only after a successful known1MiB calibration. Declared charged memory/pins are a separate conservative model with lifetime highwaters and finalzero checks; fixture snapshots, diagnostic JSON/measurements and arbitrary GC/native memory are outside that model.";
        public readonly string Percentiles = "Nearest rank per fixture/count/mode/stage, raw samples included; 15 samples means p95=max.";
        public readonly string Wire = "Encoded canonical sample-envelope bytes only. No Mirror framing, transport headers or socket traffic. Canonical hashes and regenerated bytes are checked; decoded independent copies and base/target epoch isolation are verified outside timing.";
        public readonly string StopwatchSource = "https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.stopwatch";
        public readonly string AllocationSource = "https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread";
        public readonly string EditorSource = "https://docs.unity.com/en-us/engine/6000.6/manual/analysis/profiler/profiling-applications/profiling-collect-data-introduction";
        public readonly RuntimeTemporalK2AllocationCalibration AllocationCalibration;
        public readonly List<RuntimeCoherentSamplePerformanceResult> Scenarios;
        public RuntimeCoherentSamplePerformanceReport(RuntimeTemporalK2AllocationCalibration calibration, List<RuntimeCoherentSamplePerformanceResult> scenarios, string fixtureSourceHash) { AllocationCalibration = calibration; Scenarios = scenarios; FixtureSourceSha256 = fixtureSourceHash; }
    }

    [InitializeOnLoad]
    public static class RuntimeCoherentSamplePerformanceMenu
    {
        public const string MENU = "DingoCMS/Technical Tests/Measure Coherent Sample Performance";
        public const string ACTIVE_KEY = "DingoCMS.CoherentSamplePerformance257.Active";
        public const string XML_PATH = RuntimeCoherentSamplePerformanceTests.RESULT_DIRECTORY + "/scaled-codec.xml";
        public const string TEST_NAME = "DingoGameObjectsCMS.Tests.Editor.RuntimeCoherentSamplePerformanceTests.MeasureScaledCanonicalCacheAndCodecCosts";
        private static RuntimeCoherentSamplePerformanceCallbacks _callbacks;

        static RuntimeCoherentSamplePerformanceMenu()
        {
            if (SessionState.GetBool(ACTIVE_KEY, false))
            {
                _callbacks = new RuntimeCoherentSamplePerformanceCallbacks();
                TestRunnerApi.RegisterTestCallback(_callbacks);
            }
        }

        [MenuItem(MENU, true)]
        public static bool CanRun() => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating && !SessionState.GetBool(ACTIVE_KEY, false);

        [MenuItem(MENU)]
        public static void Run()
        {
            if (!CanRun())
                return;
            var callbacks = new RuntimeCoherentSamplePerformanceCallbacks();
            var runner = ScriptableObject.CreateInstance<TestRunnerApi>();
            try
            {
                Directory.CreateDirectory(RuntimeCoherentSamplePerformanceTests.RESULT_DIRECTORY);
                if (File.Exists(RuntimeCoherentSamplePerformanceTests.REPORT_PATH))
                    File.Delete(RuntimeCoherentSamplePerformanceTests.REPORT_PATH);
                if (File.Exists(XML_PATH))
                    File.Delete(XML_PATH);
                SessionState.SetBool(ACTIVE_KEY, true);
                _callbacks = callbacks;
                RuntimeCoherentSamplePerformanceOwner.instance.Attach(runner);
                TestRunnerApi.RegisterTestCallback(callbacks);
                runner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode, testNames = new[] { TEST_NAME } }));
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Release(callbacks);
            }
        }

        public static void Release(RuntimeCoherentSamplePerformanceCallbacks callbacks)
        {
            TestRunnerApi.UnregisterTestCallback(callbacks);
            if (!ReferenceEquals(_callbacks, callbacks))
                return;
            _callbacks = null;
            SessionState.SetBool(ACTIVE_KEY, false);
            RuntimeCoherentSamplePerformanceOwner.instance.Release();
        }
    }

    public class RuntimeCoherentSamplePerformanceOwner : ScriptableSingleton<RuntimeCoherentSamplePerformanceOwner>
    {
        [SerializeField] private TestRunnerApi _runner;
        public void Attach(TestRunnerApi runner) => _runner = runner;
        public void Release()
        {
            var runner = _runner;
            _runner = null;
            if (runner != null)
                Object.DestroyImmediate(runner);
        }
    }

    public class RuntimeCoherentSamplePerformanceCallbacks : IErrorCallbacks
    {
        public void RunStarted(ITestAdaptor testsToRun) { }
        public void TestStarted(ITestAdaptor test) { }
        public void TestFinished(ITestResultAdaptor result) { }
        public void OnError(string message) => RuntimeCoherentSamplePerformanceMenu.Release(this);
        public void RunFinished(ITestResultAdaptor result)
        {
            try
            {
                TestRunnerApi.SaveResultToFile(result, RuntimeCoherentSamplePerformanceMenu.XML_PATH);
                Debug.Log($"Coherent sample performance finished: {result.ResultState}; {RuntimeCoherentSamplePerformanceTests.REPORT_PATH}; XML {RuntimeCoherentSamplePerformanceMenu.XML_PATH}.");
            }
            finally
            {
                RuntimeCoherentSamplePerformanceMenu.Release(this);
            }
        }
    }
}
#endif
