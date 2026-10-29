#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.Tests.Runtime;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Opt-in Editor adapter for the exact shared runtime workload used by the standalone technical Player.</summary>
    public class RuntimeTickInputPerformanceTests
    {
        public const string RESULT_DIRECTORY = "Temp/K2Performance257Phase4";
        public const string REPORT_PATH = RESULT_DIRECTORY + "/input-replay.json";
        public const int WARMUP_ITERATIONS = RuntimeTickInputPerformanceWorkload.WARMUP_ITERATIONS;
        public const int MEASURED_ITERATIONS = RuntimeTickInputPerformanceWorkload.MEASURED_ITERATIONS;

        [Test, Timeout(1800000), Explicit("Deterministic shared runtime input/replay benchmark. Use the exact method or DingoCMS technical menu; no timing gate.")]
        public void MeasureInputWindowsAndPreparedReplayDepths()
        {
            Directory.CreateDirectory(RESULT_DIRECTORY);
            if (File.Exists(REPORT_PATH))
                File.Delete(REPORT_PATH);
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var files = RuntimeTickInputPlayerBenchmarkMenu.CaptureFixtureSources(projectRoot);
            var sourceHash = SourceHash(files);
            var environment = new RuntimeTickInputPerformanceEnvironment
            {
                FixtureSourceSha256 = sourceHash,
                FixtureSourceFiles = files,
                RuntimeDescription = "Unity Editor EditMode, shared runtime workload",
                BuildMetadata = new Dictionary<string, object> { ["IsEditor"] = true, ["Backend"] = "Editor Mono", ["CodeOptimization"] = CompilationPipeline.codeOptimization.ToString(), ["IsDevelopmentBuild"] = Debug.isDebugBuild, ["IsBatchMode"] = Application.isBatchMode, ["GraphicsDevice"] = SystemInfo.graphicsDeviceName },
                Progress = TestContext.WriteLine
            };
            var report = RuntimeTickInputPerformanceWorkload.Run(environment);
            if (!string.Equals(sourceHash, SourceHash(RuntimeTickInputPlayerBenchmarkMenu.CaptureFixtureSources(projectRoot)), StringComparison.Ordinal))
                throw new InvalidOperationException("Benchmark fixture sources changed during the measurement run.");
            File.WriteAllText(REPORT_PATH, JsonConvert.SerializeObject(report, Formatting.Indented));
            TestContext.WriteLine($"Shared input/replay benchmark: 16 configurations; {REPORT_PATH}");
        }

        private static string SourceHash(RuntimeTickInputPerformanceSourceFile[] files) => RuntimeTickInputPlayerEvidence.HashText(string.Join("\n", files.Select(value => value.File + "\0" + value.Sha256)));
    }
}
#endif
