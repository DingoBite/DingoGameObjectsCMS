using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Serialization;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoUnityExtensions;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Runtime
{
    [Serializable, Preserve]
    public class RuntimeTickInputPerformanceSourceFile
    {
        public string File;
        public string Sha256;
    }

    [Serializable, Preserve]
    public class RuntimeTickInputPerformanceEnvironment
    {
        public string FixtureSourceSha256;
        public RuntimeTickInputPerformanceSourceFile[] FixtureSourceFiles;
        public string RuntimeDescription;
        [JsonProperty] public Dictionary<string, object> BuildMetadata { get; set; }
        [JsonIgnore] public Action<string> Progress;
    }

    /// <summary>The same synchronous technical workload is called by Editor and standalone Player adapters.</summary>
    public static class RuntimeTickInputPerformanceWorkload
    {
        public const string FIXTURE_VERSION = "tick-input-window-replay-257/3";
        public const int WARMUP_ITERATIONS = 3;
        public const int MEASURED_ITERATIONS = 15;

        public static object Run(RuntimeTickInputPerformanceEnvironment environment)
        {
            if (environment == null || string.IsNullOrEmpty(environment.FixtureSourceSha256) || environment.FixtureSourceFiles == null || environment.FixtureSourceFiles.Length == 0)
                throw new ArgumentException("The benchmark caller must supply its frozen fixture/source manifest.", nameof(environment));
            var startedUtc = DateTime.UtcNow.ToString("O");
            var runId = Guid.NewGuid().ToString("N");
            GameObject coroutineParent = null;
            if (CoroutineParent.GetNoCheck() == null)
            {
                coroutineParent = new GameObject(nameof(RuntimeTickInputPerformanceWorkload));
                coroutineParent.AddComponent<CoroutineParent>();
            }
            try
            {
                using var registryScope = InitializeRuntimeTypes();
                using var catalogScope = InitializeContentCatalog();
                using var content = CreateContent(out var assetDocument);
                var source = new RuntimeTickInputPerformanceSource();
                using var allocations = new RuntimeTickInputPerformanceAllocations();
                using var observations = new RuntimeTickInputPerformanceObservations();
                var results = new List<RuntimeTickInputPerformanceResult>();
                foreach (var size in new[] { 1, 32, 256, 1024 })
                {
                    foreach (var family in new[] { "window", "prepared-replay", "server-gap-drain" })
                    {
                        environment.Progress?.Invoke($"{DateTime.UtcNow:O} {runId} {family}/{size}");
                        results.Add(Run(source, content, allocations, observations, family, family == "prepared-replay" ? 1024 : size, size));
                    }
                }
                foreach (var size in new[] { 1, 32, 256, 1024 })
                {
                    environment.Progress?.Invoke($"{DateTime.UtcNow:O} {runId} server-steady-stream/{size}");
                    results.Add(Run(source, content, allocations, observations, "server-steady-stream", size, size));
                }
                var report = new
                {
                    SchemaVersion = 2,
                    FixtureVersion = FIXTURE_VERSION,
                    FixtureSourceSha256 = environment.FixtureSourceSha256,
                    FixtureSourceFiles = environment.FixtureSourceFiles,
                    RuntimeDescription = environment.RuntimeDescription,
                    BuildMetadata = environment.BuildMetadata,
                    StartedUtc = startedUtc,
                    RunId = runId,
                    RecordedUtc = DateTime.UtcNow.ToString("O"),
                    ProtocolVersion = RuntimeProtocol.VERSION,
                    UnityVersion = Application.unityVersion,
                    Platform = Application.platform.ToString(),
                    OperatingSystem = SystemInfo.operatingSystem,
                    Processor = SystemInfo.processorType,
                    ProcessorCount = SystemInfo.processorCount,
                    ManagedRuntime = RuntimeInformation.FrameworkDescription,
                    PointerBytes = IntPtr.Size,
                    StopwatchFrequency = Stopwatch.Frequency,
                    StopwatchIsHighResolution = Stopwatch.IsHighResolution,
                    WarmupIterations = WARMUP_ITERATIONS,
                    MeasuredIterations = MEASURED_ITERATIONS,
                    Configuration = "Sixteen deterministic configurations: the original twelve retain the same protocol workloads; four steady-stream configurations deliver one mixed origin per carrier and flush completions after each receive. Original configurations: window origins1/32/256/1024 with two units per mixed origin; prepared replay depths1/32/256/1024 against1024 retained origins; server mixed-origin required backlog1/32/256/1024 behind a missing first origin. Window retention64MiB,2048units,1024origins; packet64units/1200B. Window applies only the contiguous sent prefix from its two measured packets. Replay setup sends/ACKs each origin immediately so repairqueue<=2 while all1024 origins remain retained. Server preload carriers at most8origins/1200B, final gap carrier one origin; server limits4096units/2048origins/16MiB/4096sequence-ahead,100s repair, rate1000000. K1 one Atom/Store, history2captures/1binding,64MiB/32pins. Test configuration does not select production limits or cadence.",
                    Timing = "Stopwatch elapsed synchronous CPU-cost proxy in the explicitly recorded Editor or Player environment. Timing pass has the allocation recorder stopped. Separate equivalent allocation pass repeats all state setup and operations; allocation samples are not associated with individual timing samples. Source/prototype/proof/carrier construction, Store setup, verification, hashing and output are outside stamps. K1 mutation results are stored in a preallocated status array and verified after the mutate interval; Submit and BuildPacket statuses are also checked after their intervals. Submit includes the public typed overload. Prepared typed read scans all1024 origins and decodes only the surviving tail; K1 open, mutate and seal are separate stamps. Server gap receive includes production validation/admission/fingerprinting/dispatch and the fixture Executor closure, a preallocated ordered-context append/counter, preallocated decoded-component/context reference capture and Processed(). Full ordered and continuous command payload checks and their combined detailed payload digest are outside the intervals. Completion flush includes protocol finalization, real journal listeners and receipt counters, with no Store supplied to Processed(), so it does not measure Store quiescence. Steady receive and completion flush are summed separate elapsed brackets over the carrier sequence; each receive is followed by its completion flush. Proof capture is a separate stamp. Verification, packet serialization/hash evidence and outcome digest construction stay outside every elapsed bracket. Do not sum these as independent costs of the existing joined harness.",
                    RegistrySetup = "Before calibration and all measured intervals, the workload installs the one-Atom manifest and builds one explicit content environment. Editor scopes restore the previous type registry and any supplemental content catalog after the workload. The isolated technical Player installs the manifest and, when needed, the minimal content type catalog before any workspace session starts. Each K1 workspace opens and closes its own session and World outside the K1 stages.",
                    Memory = "Outbox bytes are its public declared retained model, observed at stage boundaries including prepared-release charges; no lifetime highwater API is implied. K1 and journal use lifetime charged-byte/read-lease highwaters. Neither measures GC heap, recorder native storage, fixture evidence or arbitrary custom/native allocations. Server transport private retained-byte counters are unavailable and are not invented. Final disposal checks outbox bytes/units/origins, coordinator bindings and all exposed budget bytes/pins at zero.",
                    Wire = "Canonical RuntimeTickInputPacketCodec encoded bytes, SHA256 and exact unit descriptors/required predecessors; no Mirror/UDP framing. All setup ACKs attest retention only, not physical consumption. Prepared prefix represents an already applied sample; replay counts are queried through TryReadReplay, not retained metadata counts.",
                    Percentiles = "Nearest rank over15 samples per configuration/stage; p95=max. Raw Stopwatch ticks and nullable independently calibrated allocation samples are included. No statistical or wall-time pass/fail gate.",
                    Observations = "Per operation, UTC and absolute Stopwatch timestamps bracket the elapsed interval. Process CPU and GC.CollectionCount are read before and after that interval, outside it. They are process-wide contextual observations; overlaps or changes do not attribute elapsed time or collections to this operation. Aggregate steady stamps sum disjoint operation brackets; enclosing start/end also includes between-bracket diagnostics. Allocation recorder remains stopped during every timing pass.",
                    SourceDigest = source.SourceDigest,
                    CommandCatalogHash = source.Schema.CatalogHash,
                    ConsumptionCatalogHash = source.Schema.ConsumptionCatalogHash,
                    ComponentSchemaHash = RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH,
                    AllocationCalibration = allocations.Calibration,
                    ObservationCalibration = observations.Calibration,
                    StopwatchSource = "https://learn.microsoft.com/dotnet/api/system.diagnostics.stopwatch",
                    ProfilerAggregateSource = "https://docs.unity3d.com/6000.5/Documentation/ScriptReference/Unity.Profiling.ProfilerRecorderOptions.SumAllSamplesInFrame.html",
                    ProfilerSampleCountSource = "https://docs.unity3d.com/6000.5/Documentation/ScriptReference/Unity.Profiling.ProfilerRecorderSample.Count.html",
                    Scenarios = results
                };
                // The public in-memory file API owns a managed storage lease with a finalizer.
                // Keep the source document alive until the timed work is over.
                GC.KeepAlive(assetDocument);
                return report;
            }
            finally
            {
                if (coroutineParent != null)
                {
                    if (Application.isPlaying)
                        Object.Destroy(coroutineParent);
                    else
                        Object.DestroyImmediate(coroutineParent);
                }
            }
        }

        private static IDisposable InitializeRuntimeTypes()
        {
            var manifest = new Manifest
            {
                Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
                Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputConsumptionAtomTestCommand)) },
                ReservedIds = new List<int>(),
            };
#if UNITY_EDITOR
            return RuntimeComponentTypeRegistry.InitializeScoped(manifest);
#else
            RuntimeComponentTypeRegistry.InitializeFromManifest(manifest);
            return null;
#endif
        }

        private static IDisposable InitializeContentCatalog()
        {
            if (ContentTypeCatalog.IsInstalled && ContentTypeCatalog.TryGetEntry(typeof(GameAsset), out _))
                return null;

            var root = new ContentTypeCatalogEntry("cms.game-asset", ContentTypeKind.Root, typeof(GameAsset), "GameAsset");
            var entries = ContentTypeCatalog.IsInstalled
                ? ContentTypeCatalog.Entries.Append(root).ToArray()
                : new[] { root };
#if UNITY_EDITOR
            return ContentTypeCatalog.PushForTests(entries);
#else
            ContentTypeCatalog.Install(entries, ContentTypeCatalog.CalculateHash(entries));
            return null;
#endif
        }

        private static GameAssetRuntimeEnvironment CreateContent(out GameAssetModuleContentFile document)
        {
            const string moduleId = "tick-input-performance-fixture";
            const string documentPath = "static/empty/empty@1.0.0.json";
            var key = new GameAssetKey(moduleId, "static", "empty", "1.0.0");
            var guid = UnityEngine.Hash128.Compute(moduleId);
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                asset.ResetToDefault(key, guid);
                document = new GameAssetModuleContentFile(documentPath, "json", Encoding.UTF8.GetBytes(asset.ToJson()));
            }
            finally
            {
                if (Application.isPlaying)
                    Object.Destroy(asset);
                else
                    Object.DestroyImmediate(asset);
            }

            var manifest = new ModManifest
            {
                Mod = moduleId,
                GeneratedUtc = "2000-01-01T00:00:00Z",
                Assets = new List<ModManifestEntry> { new() { Key = key, GUID = guid, RelativeJsonPath = documentPath } },
            };
            using var snapshot = new GameAssetModuleContentSnapshot(moduleId, moduleId, manifest, new[] { document });
            var package = new ModPackage(snapshot);
            try
            {
                var codecs = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
                codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
                return new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, new[] { package }, null);
            }
            finally
            {
                package.ReleaseRuntimeAssets();
            }
        }

        private static RuntimeTickInputPerformanceResult Run(RuntimeTickInputPerformanceSource source, GameAssetRuntimeEnvironment content, RuntimeTickInputPerformanceAllocations allocations, RuntimeTickInputPerformanceObservations observations, string family, int window, int depth)
        {
            var result = new RuntimeTickInputPerformanceResult(family, window, depth, source.SourceDigest);
            for (var pass = 0; pass < 2; pass++)
            {
                for (var iteration = -WARMUP_ITERATIONS; iteration < MEASURED_ITERATIONS; iteration++)
                {
                    var measure = new RuntimeTickInputPerformanceMeasurement(result, allocations, observations, pass == 1, iteration);
                    if (family == "window")
                        RunWindow(source, result, measure);
                    else if (family == "prepared-replay")
                        RunReplay(source, content, result, measure);
                    else
                        RunServer(source, result, measure, family == "server-steady-stream");
                }
            }
            result.BuildSummaries();
            return result;
        }

        private static void RunWindow(RuntimeTickInputPerformanceSource source, RuntimeTickInputPerformanceResult result, RuntimeTickInputPerformanceMeasurement measure)
        {
            using var box = source.Box(result.WindowOrigins);
            var submissions = new RuntimeTickInputSubmission[result.WindowOrigins];
            RuntimeTickInputPacket fresh = null, repair = null;
            RuntimeTickInputAppliedRelease release = null;
            var observed = 0L;
            try
            {
                measure.Run("submit-window", () => source.Submit(box, submissions));
                foreach (var submission in submissions)
                {
                    RuntimeTickInputPerformanceEvidence.Check(submission.Accepted, "Every timed Submit must be accepted");
                }
                RuntimeTickInputPerformanceEvidence.Equal(box.RetainedOriginCount, result.WindowOrigins, "box.RetainedOriginCount");
                RuntimeTickInputPerformanceEvidence.Equal(box.RetainedUnitCount, result.WindowOrigins * 2, "box.RetainedUnitCount");
                observed = box.RetainedBytes;
                var freshBuild = default(RuntimeTickInputPacketBuild);
                var repairBuild = default(RuntimeTickInputPacketBuild);
                measure.Run("build-fresh-packet", () => freshBuild = box.BuildPacket(0));
                measure.Run("build-repair-packet", () => repairBuild = box.BuildPacket(0));
                RuntimeTickInputPerformanceEvidence.Check(freshBuild.Ready && repairBuild.Ready, "Fresh and repair packet readiness");
                fresh = freshBuild.Packet;
                repair = repairBuild.Packet;
                var seen = new HashSet<ulong>();
                source.RecordAndOwn(box, fresh, "fresh", measure, seen);
                source.RecordAndOwn(box, repair, "repair", measure, seen);
                ulong through = 0;
                while (seen.Contains(through + 1))
                {
                    through++;
                }
                var proof = source.Proof(through);
                var prepareResult = default(RuntimeTemporalHistoryResult);
                measure.Run("prepare-applied-prefix", () => prepareResult = box.TryPrepareApplied(proof, out release));
                RuntimeTickInputPerformanceEvidence.Require(prepareResult);
                observed = Math.Max(observed, box.RetainedBytes);
                RuntimeTickInputPerformanceEvidence.Check(release.IsCurrent, "release.IsCurrent");
                measure.Run("commit-applied-prefix", release.Commit);
                release.Dispose();
                release = null;
                RuntimeTickInputPerformanceEvidence.Equal(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(submissions[0].Origin, source.Context, out _), through < 2, "box.TryReadReplay<RuntimeInputConsumptionTestCommand>(submissions[0].Origin, source.Context, out _)");
                RuntimeTickInputPerformanceEvidence.Equal(box.TryReadReplay<RuntimeInputConsumptionTestCommand>(submissions[submissions.Length - 1].Origin, source.Context, out _), through < box.ProducedThrough, "box.TryReadReplay<RuntimeInputConsumptionTestCommand>(submissions[submissions.Length - 1].Origin, source.Context, out _)");
                measure.Outcome("window", $"origins={result.WindowOrigins};units={box.ProducedThrough};owned={seen.Count};applied={through};replay={box.ProducedThrough - through}", result.WindowOrigins * 2, (int)(box.ProducedThrough - through), observed);
            }
            finally
            {
                release?.Dispose();
                box.Dispose();
                RuntimeTickInputPerformanceEvidence.Empty(box);
            }
        }

        private static void RunReplay(RuntimeTickInputPerformanceSource source, GameAssetRuntimeEnvironment content, RuntimeTickInputPerformanceResult result, RuntimeTickInputPerformanceMeasurement measure)
        {
            using var box = source.Box(result.WindowOrigins);
            var submissions = new RuntimeTickInputSubmission[result.WindowOrigins];
            source.SubmitAndOwnEach(box, submissions, measure);
            var proof = source.Proof((ulong)(result.WindowOrigins - result.ReplayDepth) * 2);
            RuntimeTickInputPerformanceEvidence.Require(box.TryPrepareApplied(proof, out var release));
            using var prepared = release;
            var observed = box.RetainedBytes;
            var replays = new RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand>[submissions.Length];
            measure.Run("prepared-typed-replay-read", () =>
            {
                for (var i = 0; i < submissions.Length; i++)
                {
                    box.TryReadReplay(submissions[i].Origin, source.Context, out replays[i], proof);
                }
            });
            var start = result.WindowOrigins - result.ReplayDepth;
            var actualDigest = source.ReplayDigest(replays);
            RuntimeTickInputPerformanceEvidence.Equal(actualDigest, source.ExpectedReplayDigest(start, result.ReplayDepth), "actualDigest");
            RuntimeTickInputPerformanceEvidence.Equal(replays.Count(value => value != null), result.ReplayDepth, "replays.Count(value => value != null)");
            using var k1 = new RuntimeTickInputPerformanceWorkspace(content);
            RuntimeTemporalWorkspace workspace = null;
            RuntimeTemporalCandidate candidate = null;
            try
            {
                var operationResult = default(RuntimeTemporalHistoryResult);
                measure.Run("k1-workspace-open", () => operationResult = k1.State.BeginPrediction(k1.State.Confirmed, 2000, out workspace));
                RuntimeTickInputPerformanceEvidence.Require(operationResult);
                var replayResults = new RuntimeTemporalHistoryResult[replays.Where(value => value != null).Sum(value => 1 + value.Component.Transitions.Count)];
                measure.Run("k1-replay-mutate", () => k1.Replay(workspace, replays, source.Continuous.UnitId, replayResults));
                foreach (var replayResult in replayResults)
                {
                    RuntimeTickInputPerformanceEvidence.Require(replayResult);
                }
                RuntimeTickInputPerformanceEvidence.Require(workspace.Copy(k1.Component, out RuntimeInputConsumptionAtomTestCommand actual));
                var expected = source.ExpectedState(start, result.ReplayDepth);
                RuntimeTickInputPerformanceEvidence.Equal(actual.Motion, expected.Motion, "actual.Motion");
                RuntimeTickInputPerformanceEvidence.Equal(actual.Grid, expected.Grid, "actual.Grid");
                measure.Run("k1-workspace-seal", () => operationResult = workspace.Seal(out candidate));
                RuntimeTickInputPerformanceEvidence.Require(operationResult);
                RuntimeTickInputPerformanceEvidence.Require(candidate.TryRead(out var lease));
                using (lease)
                {
                    var sealedValue = lease.Copy<RuntimeInputConsumptionAtomTestCommand>(k1.Component);
                    RuntimeTickInputPerformanceEvidence.Equal(sealedValue.Motion, expected.Motion, "sealedValue.Motion");
                    RuntimeTickInputPerformanceEvidence.Equal(sealedValue.Grid, expected.Grid, "sealedValue.Grid");
                }
                var last = replays[replays.Length - 1];
                last.Component.Transitions.Clear();
                RuntimeTickInputPerformanceEvidence.Check(box.TryReadReplay(last.Origin, source.Context, out RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand> independent, proof), "box.TryReadReplay(last.Origin, source.Context, out RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand> independent, proof)");
                RuntimeTickInputPerformanceEvidence.Equal(independent.Component.Transitions.Count, source.Commands[source.Commands.Length - 1].Transitions.Count, "independent.Component.Transitions.Count");
                measure.Outcome("replay", actualDigest, result.ReplayDepth * 2, result.ReplayDepth, observed);
            }
            finally
            {
                candidate?.Dispose();
                workspace?.Dispose();
                k1.Dispose();
                measure.Budget("k1", k1.Budget);
                prepared.Dispose();
                box.Dispose();
                RuntimeTickInputPerformanceEvidence.Empty(box);
            }
        }

        private static void RunServer(RuntimeTickInputPerformanceSource source, RuntimeTickInputPerformanceResult result, RuntimeTickInputPerformanceMeasurement measure, bool steady)
        {
            var carriers = steady ? source.SequentialServerCarriers(result.WindowOrigins) : source.ServerCarriers(result.WindowOrigins);
            using var server = new RuntimeTickInputServerCoordinator(source.Schema);
            var budget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 32);
            var ordered = new List<RuntimeTickInputExecutionContext>(result.WindowOrigins);
            var orderedComponents = new RuntimeInputConsumptionTestCommand[result.WindowOrigins];
            var continuousComponents = new RuntimeInputConsumptionTestCommand[result.WindowOrigins];
            var continuousContexts = new RuntimeTickInputExecutionContext[result.WindowOrigins];
            var continuous = 0;
            var receipts = 0;
            using var registration = server.Register<RuntimeInputConsumptionTestCommand>(source.Binding, 37, (component, context, completion) => component.Executor = () =>
            {
                if (context.Kind == RuntimeInputConsumptionKind.OrderedTransition)
                {
                    orderedComponents[ordered.Count] = component;
                    ordered.Add(context);
                }
                else
                {
                    continuousComponents[continuous] = component;
                    continuousContexts[continuous++] = context;
                }
                completion.Processed();
            }, Accept, unit => new RuntimeTickInputServerAssignment(unit.Unit, 7, 8, 9, 106), new RuntimeTickInputServerPolicy(4096, 2048, 16 * 1024 * 1024, 4096, 100), new RuntimeCommandRatePolicy(1000000, 1000000), () => true);
            using var journal = new RuntimeTickInputConsumptionJournal(server, source.Stream, budget, new RuntimeTickInputConsumptionJournalLimits(1, 4096, 2));
            RuntimeTickInputPerformanceEvidence.Require(journal.Register(registration));
            var authority = new RuntimeCommandAuthority(37, true, generation => generation == 1, 1, target => target.Equals(source.Binding.Actor));
            Action<RuntimeTickInputOwnershipAck> ack = _ => { };
            Action<RuntimeTickInputReceiptEnvelope> receipt = _ => receipts++;
            Func<bool> current = () => true;
            try
            {
                if (steady)
                {
                    var received = new RuntimeTickInputReceiveResult[carriers.Length];
                    measure.Interleaved("server-steady-receive-and-drain", i => received[i] = server.Receive(carriers[i], authority, 0, ack, receipt, current), "server-steady-completion-flush", server.FlushCompletions, carriers.Length);
                    for (var i = 0; i < carriers.Length; i++)
                    {
                        RuntimeTickInputPerformanceEvidence.Accepted(received[i]);
                        measure.Packet("server-steady", carriers[i]);
                    }
                    RuntimeTickInputPerformanceEvidence.Equal(continuous, result.WindowOrigins, "One continuous execution per sequential receive");
                }
                else
                {
                    for (var i = 0; i < carriers.Length - 1; i++)
                    {
                        RuntimeTickInputPerformanceEvidence.Accepted(server.Receive(carriers[i], authority, 0, ack, receipt, current));
                        measure.Packet("server-preload", carriers[i]);
                    }
                    server.FlushCompletions();
                    RuntimeTickInputPerformanceEvidence.Empty(ordered, "Required successors must remain behind the missing first predecessor.");
                    var gap = carriers[carriers.Length - 1];
                    var received = default(RuntimeTickInputReceiveResult);
                    measure.Run("server-gap-receive-and-drain", () => received = server.Receive(gap, authority, 0, ack, receipt, current));
                    RuntimeTickInputPerformanceEvidence.Accepted(received);
                    measure.Packet("server-gap", gap);
                    measure.Run("server-completion-flush", server.FlushCompletions);
                }
                RuntimeTickInputProofCapture capture = null;
                var sample = new RuntimeCoherentSampleIdentity(source.Stream, 1);
                var boundary = new RuntimeCoherentSampleBoundary(7, 8, 9, 106);
                var proofResult = default(RuntimeTemporalHistoryResult);
                measure.Run("journal-prepare-proof", () => proofResult = journal.PrepareCapture(sample, boundary, out capture));
                RuntimeTickInputPerformanceEvidence.Require(proofResult);
                using (capture)
                {
                    RuntimeTickInputPerformanceEvidence.Equal(capture.Proofs.Proofs.Single().CoveredThrough, (ulong)result.WindowOrigins * 2, "capture.Proofs.Proofs.Single().CoveredThrough");
                    RuntimeTickInputPerformanceEvidence.Empty(capture.Proofs.Proofs.Single().SparseStatuses, "capture.Proofs.Proofs.Single().SparseStatuses");
                }
                RuntimeTickInputPerformanceEvidence.Equal(ordered.Count, result.WindowOrigins, "ordered.Count");
                for (var i = 0; i < ordered.Count; i++)
                {
                    RuntimeTickInputPerformanceEvidence.Equal(ordered[i].Unit.Unit.Sequence, (ulong)(i + 1) * 2, "ordered[i].Unit.Unit.Sequence");
                    RuntimeTickInputPerformanceEvidence.Equal(ordered[i].Assignment.ServerTick, 106, "ordered[i].Assignment.ServerTick");
                    RuntimeTickInputPerformanceEvidence.Equal(ordered[i].Unit.Origin.Sequence, (ulong)i + 1, "Ordered execution origin sequence");
                    RuntimeTickInputPerformanceEvidence.Equal(ordered[i].Unit.ClientTick, (ulong)i + 100, "Ordered execution original client tick");
                    RuntimeTickInputPerformanceEvidence.Equal(ordered[i].Unit.GroupId, source.Groups[1].UnitId, "Ordered execution consumption group");
                    source.VerifyDecodedServerPayload(orderedComponents[i], source.Commands[i]);
                }
                var orderedPayloadDigest = source.ServerPayloadDigest(orderedComponents);
                RuntimeTickInputPerformanceEvidence.Equal(orderedPayloadDigest, source.ServerPayloadDigest(source.Commands.Take(result.WindowOrigins).ToArray()), "Decoded ordered server payload digest");
                RuntimeTickInputPerformanceEvidence.Equal(continuous, steady ? result.WindowOrigins : Math.Max(1, (result.WindowOrigins + 6) / 8), "Exact continuous execution count");
                var continuousOrigins = new ulong[continuous];
                var expectedContinuous = new RuntimeInputConsumptionTestCommand[continuous];
                for (var i = 0; i < continuous; i++)
                {
                    var origin = (ulong)(steady || result.WindowOrigins == 1 ? i + 1 : Math.Min(result.WindowOrigins, 9 + i * 8));
                    continuousOrigins[i] = origin;
                    expectedContinuous[i] = source.Commands[(int)origin - 1];
                    RuntimeTickInputPerformanceEvidence.Equal(continuousContexts[i].Unit.Origin.Sequence, origin, "Continuous execution exact selected origin");
                    RuntimeTickInputPerformanceEvidence.Equal(continuousContexts[i].Unit.Unit.Sequence, origin * 2 - 1, "Continuous execution unit sequence");
                    RuntimeTickInputPerformanceEvidence.Equal(continuousContexts[i].Unit.ClientTick, origin + 99, "Continuous execution original client tick");
                    RuntimeTickInputPerformanceEvidence.Equal(continuousContexts[i].Unit.GroupId, source.Continuous.UnitId, "Continuous execution consumption group");
                    RuntimeTickInputPerformanceEvidence.Equal(continuousContexts[i].Assignment.ServerTick, 106, "Continuous execution assignment tick");
                    source.VerifyDecodedServerPayload(continuousComponents[i], expectedContinuous[i]);
                }
                var continuousPayloadDigest = source.ServerPayloadDigest(continuousComponents.Take(continuous).ToArray(), continuousOrigins);
                RuntimeTickInputPerformanceEvidence.Equal(continuousPayloadDigest, source.ServerPayloadDigest(expectedContinuous, continuousOrigins), "Decoded continuous server payload digest");
                var payloadDigest = RuntimeTickInputPerformanceEvidence.Hash(Encoding.UTF8.GetBytes($"ordered:{orderedPayloadDigest}|continuous:{continuousPayloadDigest}"));
                RuntimeTickInputPerformanceEvidence.Equal(receipts, result.WindowOrigins * 2, "receipts");
                RuntimeTickInputPerformanceEvidence.Equal(journal.FactCount, result.WindowOrigins * 2, "journal.FactCount");
                RuntimeTickInputPerformanceEvidence.Check(registration.IsActive, "registration.IsActive");
                measure.Outcome(steady ? "steady-server" : "server", string.Join(",", ordered.Select(value => value.Unit.Unit.Sequence)), ordered.Count, continuous, 0, payloadDigest);
            }
            finally
            {
                journal.Dispose();
                registration.Dispose();
                server.Dispose();
                RuntimeTickInputPerformanceEvidence.Equal(server.BindingCount, 0, "server.BindingCount");
                measure.Budget("journal", budget);
            }
        }

        private static RuntimeCommandRejectCode Accept(in RuntimeInputConsumptionTestCommand component, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;
    }

    public class RuntimeTickInputPerformanceSource
    {
        public readonly RuntimeCommandSchemaRegistry Schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
        public readonly RuntimePatchCodecContext Context = new RuntimeCommandSchemaTestContext();
        public readonly RuntimeTickInputBindingIdentity Binding = new(1, 2, 3, 4, new NetObjectRef(new NetStoreRef("input-perf", 1), 7), 1);
        public readonly RuntimeCoherentStreamIdentity Stream = new(1, 2, 3, 4);
        public readonly RuntimeInputConsumptionTestCommand[] Commands = new RuntimeInputConsumptionTestCommand[1024];
        public readonly RuntimeInputUnitSchema[] Groups;
        public readonly RuntimeInputUnitSchema Continuous;
        public readonly string SourceDigest;

        public RuntimeTickInputPerformanceSource()
        {
            Groups = Schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.OrderBy(value => value.UnitId).ToArray();
            Continuous = Groups.Single(value => value.Kind == RuntimeInputConsumptionKind.Continuous);
            RuntimeTickInputPerformanceEvidence.Equal(Groups.Length, 2, "Groups.Length");
            RuntimeTickInputPerformanceEvidence.Equal(Groups[0].Kind, RuntimeInputConsumptionKind.Continuous, "Groups[0].Kind");
            using var bytes = new MemoryStream();
            for (var i = 0; i < Commands.Length; i++)
            {
                var transitions = new List<RuntimeInputConsumptionTestTransition>();
                for (var j = 0; j < 1 + i % 3; j++)
                {
                    transitions.Add(new RuntimeInputConsumptionTestTransition((RuntimeInputConsumptionTestTransitionKind)(j % 3), i * 4 + j + 1, (ulong)i + 100));
                }
                Commands[i] = new RuntimeInputConsumptionTestCommand { Actor = 7, Motion = new RuntimeInputConsumptionTestMotion { Axes = i + 1, Look = -(i + 1) }, Transitions = transitions };
                var command = new GameRuntimeCommand();
                command.AddOrReplace(Commands[i]);
                var payload = Schema.Encode(command, Context, out _);
                bytes.Write(payload, 0, payload.Length);
            }
            SourceDigest = RuntimeTickInputPerformanceEvidence.Hash(bytes.ToArray());
        }

        public RuntimeTickInputOutbox Box(int origins) => new(Schema, typeof(RuntimeInputConsumptionTestCommand), Context, Binding, new RuntimeTickInputOutboxLimits(2048, 1024, 64 * 1024 * 1024, 64, 1200, 100));

        public void Submit(RuntimeTickInputOutbox box, RuntimeTickInputSubmission[] submissions)
        {
            for (var i = 0; i < submissions.Length; i++)
            {
                submissions[i] = box.Submit(Commands[i], (ulong)i + 100, 0, Groups);
            }
        }

        public RuntimeTickInputPacket Build(RuntimeTickInputOutbox box)
        {
            var build = box.BuildPacket(0);
            if (!build.Ready)
                throw new InvalidOperationException($"Input benchmark packet failed: {build.Code}.");
            return build.Packet;
        }

        public void RecordAndOwn(RuntimeTickInputOutbox box, RuntimeTickInputPacket packet, string stage, RuntimeTickInputPerformanceMeasurement measure, HashSet<ulong> seen)
        {
            var units = packet.Origins.SelectMany(value => value.Units).Select(value => value.Descriptor.Unit.Sequence).ToArray();
            RuntimeTickInputPerformanceEvidence.Check(packet.EncodedBytes <= 1200, "packet.EncodedBytes");
            RuntimeTickInputPerformanceEvidence.Check(units.Length <= 64, "units.Length");
            foreach (var unit in units)
            {
                seen.Add(unit);
            }
            RuntimeTickInputPerformanceEvidence.Check(box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(Binding, 0, units)), "box.ReceiveOwnershipAck(new RuntimeTickInputOwnershipAck(Binding, 0, units))");
            measure.Packet(stage, packet);
        }

        public void SubmitAndOwnEach(RuntimeTickInputOutbox box, RuntimeTickInputSubmission[] submissions, RuntimeTickInputPerformanceMeasurement measure)
        {
            var seen = new HashSet<ulong>();
            for (var i = 0; i < submissions.Length; i++)
            {
                submissions[i] = box.Submit(Commands[i], (ulong)i + 100, 0, Groups);
                RuntimeTickInputPerformanceEvidence.Check(submissions[i].Accepted, "submissions[i].Accepted");
                RecordAndOwn(box, Build(box), "setup-owned", measure, seen);
            }
            RuntimeTickInputPerformanceEvidence.Equal(seen.Count, submissions.Length * 2, "seen.Count");
            RuntimeTickInputPerformanceEvidence.Equal(box.RetainedOriginCount, submissions.Length, "box.RetainedOriginCount");
            RuntimeTickInputPerformanceEvidence.Equal(box.RetainedUnitCount, submissions.Length * 2, "box.RetainedUnitCount");
            RuntimeTickInputPerformanceEvidence.Equal(box.BuildPacket(0).Code, RuntimeTickInputOutboxCode.NoPacket, "box.BuildPacket(0).Code");
        }

        public RuntimeTickInputConsumptionProof Proof(ulong through) => new(Binding, new RuntimeCoherentSampleIdentity(Stream, 1), new RuntimeCoherentSampleBoundary(7, 8, 9, 106), through);

        public RuntimeTickInputPacket[] ServerCarriers(int count)
        {
            var bundles = new RuntimeTickInputOriginBundle[count];
            for (var i = 0; i < count; i++)
            {
                var origin = new RuntimeTickInputOriginIdentity(Binding, (ulong)i + 1);
                var first = (ulong)i * 2 + 1;
                var units = new[] { new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, first), origin, Groups[0].UnitId, (ulong)i + 100), 0), new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, first + 1), origin, Groups[1].UnitId, (ulong)i + 100), first - 1) };
                var command = new GameRuntimeCommand();
                command.AddOrReplace(Commands[i]);
                bundles[i] = new RuntimeTickInputOriginBundle(origin, (ulong)i + 100, Schema.Encode(command, Context, out _), units);
            }
            var packets = new List<RuntimeTickInputPacket>();
            for (var offset = 1; offset < bundles.Length; offset += 8)
            {
                packets.Add(new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(Binding, (ulong)packets.Count + 1), Schema.GetTypeId(typeof(RuntimeInputConsumptionTestCommand)), (ulong)count * 2, (ulong)count * 2, bundles.Skip(offset).Take(8).ToArray()));
            }
            packets.Add(new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(Binding, (ulong)packets.Count + 1), Schema.GetTypeId(typeof(RuntimeInputConsumptionTestCommand)), (ulong)count * 2, (ulong)count * 2, new[] { bundles[0] }));
            RuntimeTickInputPerformanceEvidence.Check(packets.All(value => value.EncodedBytes <= 1200), "packets.All(value => value.EncodedBytes <= 1200)");
            return packets.ToArray();
        }

        public RuntimeTickInputPacket[] SequentialServerCarriers(int count)
        {
            var packets = new RuntimeTickInputPacket[count];
            for (var i = 0; i < count; i++)
            {
                var origin = new RuntimeTickInputOriginIdentity(Binding, (ulong)i + 1);
                var first = (ulong)i * 2 + 1;
                var units = new[] { new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, first), origin, Groups[0].UnitId, (ulong)i + 100), 0), new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, first + 1), origin, Groups[1].UnitId, (ulong)i + 100), first - 1) };
                var command = new GameRuntimeCommand();
                command.AddOrReplace(Commands[i]);
                var bundle = new RuntimeTickInputOriginBundle(origin, (ulong)i + 100, Schema.Encode(command, Context, out _), units);
                packets[i] = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(Binding, (ulong)i + 1), Schema.GetTypeId(typeof(RuntimeInputConsumptionTestCommand)), first + 1, first + 1, new[] { bundle });
                RuntimeTickInputPerformanceEvidence.Check(packets[i].EncodedBytes <= 1200, "Steady carrier packet byte bound");
            }
            return packets;
        }

        public void VerifyDecodedServerPayload(RuntimeInputConsumptionTestCommand actual, RuntimeInputConsumptionTestCommand expected)
        {
            RuntimeTickInputPerformanceEvidence.Check(actual != null && actual.Transitions != null, "Server decoded mixed command and transition list");
            RuntimeTickInputPerformanceEvidence.Equal(actual.Actor, expected.Actor, "Server decoded actor");
            RuntimeTickInputPerformanceEvidence.Equal(actual.Motion.Axes, expected.Motion.Axes, "Server decoded motion axes");
            RuntimeTickInputPerformanceEvidence.Equal(actual.Motion.Look, expected.Motion.Look, "Server decoded motion look");
            RuntimeTickInputPerformanceEvidence.Equal(actual.Transitions.Count, expected.Transitions.Count, "Server decoded transition count");
            for (var i = 0; i < expected.Transitions.Count; i++)
            {
                RuntimeTickInputPerformanceEvidence.Equal(actual.Transitions[i].Kind, expected.Transitions[i].Kind, "Server decoded transition kind");
                RuntimeTickInputPerformanceEvidence.Equal(actual.Transitions[i].Aim, expected.Transitions[i].Aim, "Server decoded transition aim");
                RuntimeTickInputPerformanceEvidence.Equal(actual.Transitions[i].OriginalTick, expected.Transitions[i].OriginalTick, "Server decoded transition original tick");
            }
        }

        public string ServerPayloadDigest(RuntimeInputConsumptionTestCommand[] values, ulong[] origins = null)
        {
            var rows = values.Select((value, index) => new { Origin = origins == null ? (ulong)index + 1 : origins[index], value.Actor, value.Motion.Axes, value.Motion.Look, Transitions = value.Transitions.Select(item => new { item.Kind, item.Aim, item.OriginalTick }) });
            return RuntimeTickInputPerformanceEvidence.Hash(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(rows)));
        }

        public string ReplayDigest(RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand>[] values)
        {
            var rows = values.Where(value => value != null).Select(value => new { Origin = value.Origin.Sequence, value.ClientTick, value.Component.Actor, value.Component.Motion.Axes, value.Component.Motion.Look, Transitions = value.Component.Transitions.Select(item => new { item.Kind, item.Aim, item.OriginalTick }), Units = value.Units.Select(item => new { item.Unit.Sequence, item.GroupId }) });
            return RuntimeTickInputPerformanceEvidence.Hash(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(rows)));
        }

        public string ExpectedReplayDigest(int start, int count)
        {
            var expected = new RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand>[Commands.Length];
            for (var i = start; i < start + count; i++)
            {
                var origin = new RuntimeTickInputOriginIdentity(Binding, (ulong)i + 1);
                expected[i] = new RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand>(origin, (ulong)i + 100, 0, Commands[i], new[] { new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, (ulong)i * 2 + 1), origin, Groups[0].UnitId, (ulong)i + 100), new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(Binding, (ulong)i * 2 + 2), origin, Groups[1].UnitId, (ulong)i + 100) });
            }
            return ReplayDigest(expected);
        }

        public RuntimeInputConsumptionAtomTestCommand ExpectedState(int start, int count)
        {
            var value = new RuntimeInputConsumptionAtomTestCommand();
            for (var i = start; i < start + count; i++)
            {
                value.Motion = new float2(Commands[i].Motion.Axes, Commands[i].Motion.Look);
                foreach (var transition in Commands[i].Transitions)
                {
                    value.Grid.x++;
                    value.Grid.y += transition.Aim;
                }
            }
            return value;
        }
    }

    public class RuntimeTickInputPerformanceWorkspace : IDisposable
    {
        private readonly World _world;
        private readonly RuntimeSessionContext _session;
        private readonly RuntimeTemporalHistory _history;
        private readonly Action<RuntimeInputConsumptionAtomTestCommand> _motion;
        private readonly Action<RuntimeInputConsumptionAtomTestCommand> _transition;
        private RuntimeInputConsumptionTestMotion _currentMotion;
        private int _currentAim;
        private bool _disposed;
        public readonly RuntimeTemporalHistoryBudget Budget;
        public readonly RuntimeTemporalState State;
        public readonly RuntimeTemporalComponentHandle Component;

        public RuntimeTickInputPerformanceWorkspace(GameAssetRuntimeEnvironment content)
        {
            _world = new World(nameof(RuntimeTickInputPerformanceWorkspace));
            try
            {
                _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
                _session = new RuntimeSessionContext(new RuntimeSessionOptions(RuntimeExecutionRole.OfflineAuthoritative, _world, content, deterministicIdentity: null));
                _session.BeginLife();
                var store = _session.Stores.GetOrAddRuntimeStore("input-perf-k1");
                var body = store.Create();
                body.AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand());
                store.FlushToQuiescence();
                Budget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 32);
                _history = new RuntimeTemporalHistory(content.PatchCodecs, Budget, 2, 1, new RuntimeTemporalStoreSelection(store, typeof(RuntimeInputConsumptionAtomTestCommand)));
                RuntimeTickInputPerformanceEvidence.Require(_history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(store, body.InstanceId, out Component));
                RuntimeTickInputPerformanceEvidence.Require(_history.CaptureCompleted(100, out var capture));
                RuntimeTickInputPerformanceEvidence.Require(_history.TryCreateState(capture, out State));
                RuntimeTickInputPerformanceEvidence.Require(State.TryReadHead(State.Head, out var initial));
                using (initial)
                {
                    RuntimeTickInputPerformanceEvidence.Require(State.BeginConfirmed(default, 101, new[] { new RuntimeTemporalStoreRevision(store, store.StoreRevision) }, out var seed));
                    using (seed)
                    {
                        RuntimeTickInputPerformanceEvidence.Require(seed.RestoreStructure(initial));
                        RuntimeTickInputPerformanceEvidence.Require(seed.CommitConfirmed(out _));
                    }
                }
                _motion = value => value.Motion = new float2(_currentMotion.Axes, _currentMotion.Look);
                _transition = value => { value.Grid.x++; value.Grid.y += _currentAim; };
            }
            catch
            {
                ReleaseResources();
                throw;
            }
        }

        public void Replay(RuntimeTemporalWorkspace workspace, RuntimeTickInputReplayOrigin<RuntimeInputConsumptionTestCommand>[] replays, uint continuousGroup, RuntimeTemporalHistoryResult[] results)
        {
            var index = 0;
            foreach (var replay in replays)
            {
                if (replay == null)
                    continue;
                foreach (var unit in replay.Units)
                {
                    if (unit.GroupId == continuousGroup)
                    {
                        _currentMotion = replay.Component.Motion;
                        results[index++] = workspace.Mutate(Component, _motion);
                    }
                    else
                    {
                        foreach (var transition in replay.Component.Transitions)
                        {
                            _currentAim = transition.Aim;
                            results[index++] = workspace.Mutate(Component, _transition);
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseResources();
            RuntimeTickInputPerformanceEvidence.Equal(Budget.RetainedBytes, 0, "Budget.RetainedBytes");
            RuntimeTickInputPerformanceEvidence.Equal(Budget.ActiveReadLeases, 0, "Budget.ActiveReadLeases");
        }

        private void ReleaseResources()
        {
            try
            {
                State?.Dispose();
                _history?.Dispose();
            }
            finally
            {
                try
                {
                    _session?.Dispose();
                }
                finally
                {
                    _world.Dispose();
                }
            }
        }
    }

    public class RuntimeTickInputPerformanceResult
    {
        public readonly string Family;
        public readonly int WindowOrigins;
        public readonly int WindowUnits;
        public readonly int ReplayDepth;
        public readonly string TraceDigest;
        public readonly List<RuntimeTickInputPerformanceTiming> Timing = new();
        public readonly List<object> Allocations = new();
        public readonly List<object> Packets = new();
        public readonly List<object> Outcomes = new();
        public readonly List<object> Budgets = new();
        public readonly List<object> Summaries = new();

        public RuntimeTickInputPerformanceResult(string family, int window, int depth, string source)
        {
            Family = family; WindowOrigins = window; WindowUnits = window * 2; ReplayDepth = depth;
            TraceDigest = RuntimeTickInputPerformanceEvidence.Hash(Encoding.UTF8.GetBytes($"{family}|{window}|{depth}|{source}"));
        }

        public void BuildSummaries()
        {
            foreach (var group in Timing.GroupBy(value => value.Phase))
            {
                var sorted = group.Select(value => value.ElapsedMilliseconds).OrderBy(value => value).ToArray();
                RuntimeTickInputPerformanceEvidence.Equal(sorted.Length, RuntimeTickInputPerformanceWorkload.MEASURED_ITERATIONS, "sorted.Length");
                Summaries.Add(new { Phase = group.Key, Count = sorted.Length, MinimumMilliseconds = sorted[0], P50Milliseconds = sorted[7], P95Milliseconds = sorted[14], MaximumMilliseconds = sorted[14] });
            }
        }
    }

    public readonly struct RuntimeTickInputPerformanceInterval
    {
        public readonly long StartedStopwatchTimestamp;
        public readonly long CompletedStopwatchTimestamp;
        public RuntimeTickInputPerformanceInterval(long started, long completed) { StartedStopwatchTimestamp = started; CompletedStopwatchTimestamp = completed; }
    }

    public readonly struct RuntimeTickInputPerformanceObservation
    {
        public readonly string Utc;
        public readonly long StopwatchTimestamp;
        public readonly long? ProcessCpuTimeSpanTicks;
        public readonly int[] GcCollectionCounts;
        public RuntimeTickInputPerformanceObservation(string utc, long timestamp, long? cpu, int[] collections) { Utc = utc; StopwatchTimestamp = timestamp; ProcessCpuTimeSpanTicks = cpu; GcCollectionCounts = collections; }
    }

    public class RuntimeTickInputPerformanceObservations : IDisposable
    {
        private readonly Process _process;
        private string _unsupportedReason;
        public object Calibration => new { Counter = "Process.TotalProcessorTime.Ticks", Unit = "100ns TimeSpan ticks, process-wide CPU time across threads", Supported = _process != null && _unsupportedReason == null, UnsupportedReason = _unsupportedReason, Gc = "GC.CollectionCount by generation, process-wide", Meaning = "Context sampled outside Stopwatch operation intervals; no causal attribution." };

        public RuntimeTickInputPerformanceObservations()
        {
            try { _process = Process.GetCurrentProcess(); _ = _process.TotalProcessorTime; }
            catch (Exception error) { _unsupportedReason = error.GetType().Name + ": " + error.Message; }
        }

        public RuntimeTickInputPerformanceObservation Capture()
        {
            long? cpu = null;
            if (_process != null && _unsupportedReason == null)
            {
                try { cpu = _process.TotalProcessorTime.Ticks; }
                catch (Exception error) { _unsupportedReason = error.GetType().Name + ": " + error.Message; }
            }
            var collections = new int[GC.MaxGeneration + 1];
            for (var i = 0; i < collections.Length; i++)
            {
                collections[i] = GC.CollectionCount(i);
            }
            return new RuntimeTickInputPerformanceObservation(DateTime.UtcNow.ToString("O"), Stopwatch.GetTimestamp(), cpu, collections);
        }

        public void Dispose() => _process?.Dispose();
    }

    public readonly struct RuntimeTickInputPerformanceTiming
    {
        public readonly string Phase;
        public readonly int Iteration;
        public readonly long ElapsedStopwatchTicks;
        public readonly double ElapsedMilliseconds;
        public readonly int ManagedThreadId;
        public readonly bool SameThread;
        public readonly string ObservationScope;
        public readonly RuntimeTickInputPerformanceObservation Before;
        public readonly RuntimeTickInputPerformanceObservation After;
        public readonly RuntimeTickInputPerformanceInterval[] Intervals;
        public RuntimeTickInputPerformanceTiming(string phase, int iteration, int thread, bool sameThread, string scope, RuntimeTickInputPerformanceObservation before, RuntimeTickInputPerformanceObservation after, RuntimeTickInputPerformanceInterval[] intervals)
        {
            Phase = phase; Iteration = iteration; ManagedThreadId = thread; SameThread = sameThread; ObservationScope = scope; Before = before; After = after; Intervals = intervals;
            ElapsedStopwatchTicks = 0;
            foreach (var interval in intervals)
            {
                ElapsedStopwatchTicks += interval.CompletedStopwatchTimestamp - interval.StartedStopwatchTimestamp;
            }
            ElapsedMilliseconds = ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;
        }
    }

    public class RuntimeTickInputPerformanceMeasurement
    {
        private readonly RuntimeTickInputPerformanceResult _result;
        private readonly RuntimeTickInputPerformanceAllocations _allocations;
        private readonly RuntimeTickInputPerformanceObservations _observations;
        private readonly bool _allocationPass;
        private readonly int _iteration;
        public RuntimeTickInputPerformanceMeasurement(RuntimeTickInputPerformanceResult result, RuntimeTickInputPerformanceAllocations allocations, RuntimeTickInputPerformanceObservations observations, bool allocationPass, int iteration) { _result = result; _allocations = allocations; _observations = observations; _allocationPass = allocationPass; _iteration = iteration; }

        public void Run(string phase, Action operation)
        {
            if (_allocationPass)
            {
                var sample = _allocations.Measure(operation);
                RecordAllocation(phase, sample, 1);
                return;
            }
            var thread = Thread.CurrentThread.ManagedThreadId;
            var before = _observations.Capture();
            var started = Stopwatch.GetTimestamp();
            operation();
            var completed = Stopwatch.GetTimestamp();
            var after = _observations.Capture();
            if (_iteration >= 0)
                _result.Timing.Add(new RuntimeTickInputPerformanceTiming(phase, _iteration, thread, thread == Thread.CurrentThread.ManagedThreadId, "single-operation", before, after, new[] { new RuntimeTickInputPerformanceInterval(started, completed) }));
        }

        public void Interleaved(string firstPhase, Action<int> first, string secondPhase, Action second, int count)
        {
            if (_allocationPass)
            {
                var firstSamples = new RuntimeTickInputPerformanceAllocationSample[count];
                var secondSamples = new RuntimeTickInputPerformanceAllocationSample[count];
                for (var i = 0; i < count; i++)
                {
                    var index = i;
                    firstSamples[i] = _allocations.Measure(() => first(index));
                    secondSamples[i] = _allocations.Measure(second);
                }
                RecordAllocation(firstPhase, Sum(firstSamples), count);
                RecordAllocation(secondPhase, Sum(secondSamples), count);
                return;
            }
            var firstIntervals = new RuntimeTickInputPerformanceInterval[count];
            var secondIntervals = new RuntimeTickInputPerformanceInterval[count];
            var thread = Thread.CurrentThread.ManagedThreadId;
            var before = _observations.Capture();
            for (var i = 0; i < count; i++)
            {
                var started = Stopwatch.GetTimestamp();
                first(i);
                var completed = Stopwatch.GetTimestamp();
                firstIntervals[i] = new RuntimeTickInputPerformanceInterval(started, completed);
                started = Stopwatch.GetTimestamp();
                second();
                completed = Stopwatch.GetTimestamp();
                secondIntervals[i] = new RuntimeTickInputPerformanceInterval(started, completed);
            }
            var after = _observations.Capture();
            if (_iteration >= 0)
            {
                var sameThread = thread == Thread.CurrentThread.ManagedThreadId;
                _result.Timing.Add(new RuntimeTickInputPerformanceTiming(firstPhase, _iteration, thread, sameThread, "enclosing-interleaved-receive-and-flush-loop", before, after, firstIntervals));
                _result.Timing.Add(new RuntimeTickInputPerformanceTiming(secondPhase, _iteration, thread, sameThread, "enclosing-interleaved-receive-and-flush-loop", before, after, secondIntervals));
            }
        }

        private void RecordAllocation(string phase, RuntimeTickInputPerformanceAllocationSample sample, int segments)
        {
            if (_iteration >= 0)
                _result.Allocations.Add(new { Phase = phase, Iteration = _iteration, Segments = segments, sample.Events, sample.Bytes, sample.RawValue, sample.AggregateSamples, sample.Valid, sample.SameThread, sample.ManagedCounterBytes });
        }

        private static RuntimeTickInputPerformanceAllocationSample Sum(RuntimeTickInputPerformanceAllocationSample[] values)
        {
            return new RuntimeTickInputPerformanceAllocationSample(values.All(value => value.Events.HasValue) ? values.Sum(value => value.Events.Value) : null, values.All(value => value.Bytes.HasValue) ? values.Sum(value => value.Bytes.Value) : null, values.All(value => value.RawValue.HasValue) ? values.Sum(value => value.RawValue.Value) : null, values.Sum(value => value.AggregateSamples), values.All(value => value.Valid), values.All(value => value.SameThread), values.All(value => value.ManagedCounterBytes.HasValue) ? values.Sum(value => value.ManagedCounterBytes.Value) : null);
        }

        public void Packet(string phase, RuntimeTickInputPacket packet)
        {
            var bytes = RuntimeTickInputPacketCodec.Encode(packet);
            RuntimeTickInputPerformanceEvidence.Equal(bytes.Length, packet.EncodedBytes, "bytes.Length");
            RuntimeTickInputPerformanceEvidence.Equal(RuntimeTickInputPacketCodec.Encode(RuntimeTickInputPacketCodec.Decode(bytes)), bytes, "RuntimeTickInputPacketCodec.Encode(RuntimeTickInputPacketCodec.Decode(bytes))");
            if (_iteration >= 0 && !_allocationPass)
                _result.Packets.Add(new { Phase = phase, Iteration = _iteration, PacketSequence = packet.Identity.Sequence, EncodedBytes = bytes.Length, EncodedSha256 = RuntimeTickInputPerformanceEvidence.Hash(bytes), packet.ProducedThrough, packet.RequiredFrontier, Units = packet.Origins.SelectMany(value => value.Units).Select(value => new { Origin = value.Descriptor.Origin.Sequence, Unit = value.Descriptor.Unit.Sequence, value.Descriptor.GroupId, value.Descriptor.ClientTick, value.PreviousRequiredUnitSequence }).ToArray() });
        }

        public void Outcome(string phase, string digest, int units, int originsOrContinuous, long observedBytes, string payloadDigest = null)
        {
            if (_iteration >= 0)
                _result.Outcomes.Add(new { Phase = phase, Iteration = _iteration, AllocationPass = _allocationPass, Digest = digest, PayloadDigest = payloadDigest, Units = units, OriginsOrContinuous = originsOrContinuous, OutboxMaximumObservedBytes = observedBytes, CleanupVerified = true });
        }

        public void Budget(string owner, RuntimeTemporalHistoryBudget budget)
        {
            RuntimeTickInputPerformanceEvidence.Equal(budget.RetainedBytes, 0, "budget.RetainedBytes");
            RuntimeTickInputPerformanceEvidence.Equal(budget.ActiveReadLeases, 0, "budget.ActiveReadLeases");
            RuntimeTickInputPerformanceEvidence.Check(budget.HighWaterRetainedBytes <= budget.MaxRetainedBytes, "budget.HighWaterRetainedBytes");
            RuntimeTickInputPerformanceEvidence.Check(budget.HighWaterReadLeases <= budget.MaxReadLeases, "budget.HighWaterReadLeases");
            if (_iteration >= 0)
                _result.Budgets.Add(new { Owner = owner, Iteration = _iteration, AllocationPass = _allocationPass, MaximumBytes = budget.MaxRetainedBytes, MaximumReadLeases = budget.MaxReadLeases, HighWaterBytes = budget.HighWaterRetainedBytes, HighWaterReadLeases = budget.HighWaterReadLeases, FinalBytes = budget.RetainedBytes, FinalReadLeases = budget.ActiveReadLeases });
        }
    }

    public static class RuntimeTickInputPerformanceEvidence
    {
        public static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2")));
        }

        public static void Check(bool condition, string context)
        {
            if (!condition)
                throw new InvalidOperationException($"Input/replay benchmark invariant failed: {context}.");
        }

        public static void Equal<TActual, TExpected>(TActual actual, TExpected expected, string context)
        {
            if (actual is byte[] first && expected is byte[] second)
                Check(first.SequenceEqual(second), context);
            else if (actual is IConvertible && expected is IConvertible && !(actual is string) && !(expected is string) && !typeof(TActual).IsEnum && !typeof(TExpected).IsEnum)
                Check(Convert.ToDecimal(actual) == Convert.ToDecimal(expected), context);
            else
                Check(Equals(actual, expected), context);
        }

        public static void Empty<T>(IEnumerable<T> values, string context) => Check(!values.Any(), context);

        public static void Require(RuntimeTemporalHistoryResult code)
        {
            if (code != RuntimeTemporalHistoryResult.Success)
                throw new InvalidOperationException($"Input/replay benchmark operation failed: {code}.");
        }

        public static void Accepted(RuntimeTickInputReceiveResult code)
        {
            if (code != RuntimeTickInputReceiveResult.Accepted)
                throw new InvalidOperationException($"Input/replay benchmark receive failed: {code}.");
        }

        public static void Empty(RuntimeTickInputOutbox box)
        {
            RuntimeTickInputPerformanceEvidence.Equal(box.RetainedBytes, 0, "box.RetainedBytes");
            RuntimeTickInputPerformanceEvidence.Equal(box.RetainedOriginCount, 0, "box.RetainedOriginCount");
            RuntimeTickInputPerformanceEvidence.Equal(box.RetainedUnitCount, 0, "box.RetainedUnitCount");
        }
    }
}
