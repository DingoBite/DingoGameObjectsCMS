#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.Editor.Authoring;
using DingoGameObjectsCMS.Tests.Runtime;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Explicit build queue for the same benchmark workload used by EditMode. Existing product build hooks run normally.</summary>
    [InitializeOnLoad]
    public static class RuntimeTickInputPlayerBenchmarkMenu
    {
        public const string RELEASE_MENU = "DingoCMS/Technical Tests/Build Tick Input Benchmark/Mono Release";
        public const string DEVELOPMENT_MENU = "DingoCMS/Technical Tests/Build Tick Input Benchmark/Mono Development";
        public const string RESULT_ROOT = "Temp/K2Performance257Phase4";
        public const string LATEST_STATUS = RESULT_ROOT + "/player-build-status.json";
        public const string SCENE_PATH = "Assets/AppSDK/DingoGameObjectsCMS/Tests/Runtime/Scenes/TickInputBenchmark.unity";
        public const string SDK_ROOT = "Assets/AppSDK/DingoGameObjectsCMS";
        private const string ACTIVE_KEY = "DingoCMS.TickInputPlayerBenchmark.ActiveRequest";
        private static RuntimeTickInputPlayerBuildRequest _pending;

        static RuntimeTickInputPlayerBenchmarkMenu()
        {
            var interrupted = SessionState.GetString(ACTIVE_KEY, "");
            if (string.IsNullOrEmpty(interrupted))
                return;
            SessionState.EraseString(ACTIVE_KEY);
            try
            {
                var request = JsonConvert.DeserializeObject<RuntimeTickInputPlayerBuildRequest>(interrupted);
                WriteStatus(request, "Failed", "Domain reload interrupted the queued build. Resolve compilation or stale generated files, then queue a fresh output directory.");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        [MenuItem(RELEASE_MENU, true)]
        [MenuItem(DEVELOPMENT_MENU, true)]
        public static bool CanQueue() => _pending == null && !BuildPipeline.isBuildingPlayer && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating;

        [MenuItem(RELEASE_MENU)]
        public static void QueueReleaseFromMenu() => QueueRelease(null);

        [MenuItem(DEVELOPMENT_MENU)]
        public static void QueueDevelopmentFromMenu() => QueueDevelopment(null);

        public static void QueueRelease(string outputRoot) => Queue(false, outputRoot);
        public static void QueueDevelopment(string outputRoot) => Queue(true, outputRoot);

        public static void Queue(bool development, string outputRoot)
        {
            if (!CanQueue())
                throw new InvalidOperationException("A technical build requires an idle Editor outside Play Mode and no existing build request.");
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64 || !BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
                throw new InvalidOperationException("The current target must already be supported StandaloneWindows64; this menu never switches targets.");
            if (PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone) != ScriptingImplementation.Mono2x)
                throw new InvalidOperationException("This menu measures the existing Mono backend and never changes PlayerSettings.");
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var allowedRoot = Path.GetFullPath(Path.Combine(projectRoot, RESULT_ROOT));
            var buildId = "mono-" + (development ? "development-" : "release-") + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var resolved = Path.GetFullPath(string.IsNullOrWhiteSpace(outputRoot) ? Path.Combine(allowedRoot, "player-builds", buildId) : Path.IsPathFullyQualified(outputRoot) ? outputRoot : Path.Combine(projectRoot, outputRoot));
            if (!resolved.StartsWith(allowedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Technical Player output must be a fresh child directory of " + allowedRoot, nameof(outputRoot));
            if (Directory.Exists(resolved) && Directory.EnumerateFileSystemEntries(resolved).Any())
                throw new InvalidOperationException("Build output is not empty; previous benchmark artifacts must remain intact: " + resolved);
            Directory.CreateDirectory(resolved);
            _pending = new RuntimeTickInputPlayerBuildRequest { BuildId = buildId, OutputRoot = resolved, ProjectRoot = projectRoot, Development = development, RequestedUtc = DateTime.UtcNow.ToString("O") };
            SessionState.SetString(ACTIVE_KEY, JsonConvert.SerializeObject(_pending));
            WriteStatus(_pending, "Queued", "Waiting for the next idle Editor update");
            EditorApplication.update += BuildOnIdle;
        }

        private static void BuildOnIdle()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;
            EditorApplication.update -= BuildOnIdle;
            var request = _pending;
            if (request == null)
                return;
            try
            {
                Build(request);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                WriteStatus(request, "Failed", exception.ToString());
            }
            finally
            {
                _pending = null;
                SessionState.EraseString(ACTIVE_KEY);
            }
        }

        private static void Build(RuntimeTickInputPlayerBuildRequest request)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
                throw new InvalidOperationException("The Editor entered Play Mode or another build before this queued request started.");
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64 || PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone) != ScriptingImplementation.Mono2x)
                throw new InvalidOperationException("The active target or backend changed after queuing; no settings were changed by this menu.");
            if (!RuntimeCommandSchemaGenerator.AreOutputsCurrent(RuntimeInputConsumptionFixtureGenerator.CreateProfile(), RuntimeInputConsumptionFixtureGenerator.CreateAtomProfile(), RuntimeInputConsumptionFixtureGenerator.CreateSignalProfile()))
                throw new InvalidOperationException("Input fixture codecs are stale. Run the existing fixture generator and wait for compilation before building; this menu never generates C# during a build.");
            WriteStatus(request, "Preparing", "Capturing source identity and authoring the isolated technical scene");
            var sourceFiles = CaptureFixtureSources(request.ProjectRoot);
            var sourceHash = RuntimeTickInputPlayerEvidence.HashText(string.Join("\n", sourceFiles.Select(file => file.File + "\0" + file.Sha256)));
            var productionSources = CaptureProductionSources(request.ProjectRoot);
            var settingsBefore = CaptureBuildSettings();
            EnsureTechnicalScene();
            var sceneHash = RuntimeTickInputPlayerEvidence.HashFile(Path.Combine(request.ProjectRoot, SCENE_PATH));
            var before = CaptureHookFiles(request.ProjectRoot);
            RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "hook-inputs-before.json"), before);
            var executable = Path.Combine(request.OutputRoot, "DingoCMSBenchmark.exe");
            var options = BuildOptions.DetailedBuildReport;
            if (request.Development)
                options |= BuildOptions.Development;
            var buildOptions = new BuildPlayerOptions { scenes = new[] { SCENE_PATH }, locationPathName = executable, target = BuildTarget.StandaloneWindows64, targetGroup = BuildTargetGroup.Standalone, subtarget = (int)StandaloneBuildSubtarget.Player, options = options, extraScriptingDefines = new[] { "UNITY_DISABLE_AUTOMATIC_SYSTEM_BOOTSTRAP_RUNTIME_WORLD" } };
            WriteStatus(request, "Building", "Normal build hooks run; no script debugging, profiler connection or deep profiling requested");
            BuildReport report = null;
            RuntimeTickInputPlayerFileRecord[] after = null;
            try
            {
                report = BuildPipeline.BuildPlayer(buildOptions);
            }
            finally
            {
                after = CaptureHookFiles(request.ProjectRoot);
                RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "hook-outputs-after.json"), after);
                RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "hook-changes.json"), CompareFiles(before, after));
                RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "settings-before-after.json"), new { Before = settingsBefore, After = CaptureBuildSettings() });
            }
            if (report == null)
                throw new InvalidOperationException("BuildPipeline returned no build report.");
            var summary = report.summary;
            RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "build-summary.json"), new { Result = summary.result.ToString(), OutputPath = summary.outputPath, BuildGuid = summary.guid.ToString(), summary.totalErrors, summary.totalWarnings, summary.totalSize, TotalSeconds = summary.totalTime.TotalSeconds, Options = summary.options.ToString(), Steps = report.steps.Select(step => new { step.name, Seconds = step.duration.TotalSeconds, Messages = step.messages.Select(message => new { Type = message.type.ToString(), message.content }).ToArray() }).ToArray() });
            if (summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException("Technical Player build did not succeed: " + summary.result);
            var afterSources = CaptureFixtureSources(request.ProjectRoot);
            if (!sourceFiles.Select(file => file.File + "\0" + file.Sha256).SequenceEqual(afterSources.Select(file => file.File + "\0" + file.Sha256), StringComparer.Ordinal))
                throw new InvalidOperationException("Benchmark fixture sources changed during the build; this Player cannot be accepted as the captured source version.");
            if (CompareFiles(productionSources, CaptureProductionSources(request.ProjectRoot)).Length != 0)
                throw new InvalidOperationException("CMS production sources changed during the build; this Player cannot be accepted as the captured source version.");
            if (sceneHash != RuntimeTickInputPlayerEvidence.HashFile(Path.Combine(request.ProjectRoot, SCENE_PATH)))
                throw new InvalidOperationException("The technical scene changed during the build.");
            var manifest = new RuntimeTickInputPlayerBuildManifest
            {
                BuildId = request.BuildId,
                BuildGuid = summary.guid.ToString(),
                ExecutablePath = executable,
                ExecutableSha256 = RuntimeTickInputPlayerEvidence.HashFile(executable),
                Backend = "Mono2x",
                Development = request.Development,
                HookInputsBefore = before,
                HookOutputsAfter = after,
                HookChanges = CompareFiles(before, after),
                ProductionSources = productionSources,
                Environment = new RuntimeTickInputPerformanceEnvironment
                {
                    FixtureSourceSha256 = sourceHash,
                    FixtureSourceFiles = sourceFiles,
                    RuntimeDescription = "StandaloneWindows64 Mono " + (request.Development ? "Development" : "Release") + "; isolated technical scene; same shared input workload; no gameplay, physics, socket or FPS measurement",
                    BuildMetadata = new Dictionary<string, object>
                    {
                        ["BuildId"] = request.BuildId,
                        ["BuildGuid"] = summary.guid.ToString(),
                        ["Backend"] = "Mono2x",
                        ["Development"] = request.Development,
                        ["Options"] = summary.options.ToString(),
                        ["RequestedOptionsValue"] = (long)buildOptions.options,
                        ["ReportedOptionsValue"] = (long)summary.options,
                        ["RequestedOptions"] = request.Development ? "DetailedBuildReport, Development" : "DetailedBuildReport",
                        ["ExtraScriptingDefines"] = buildOptions.extraScriptingDefines,
                        ["Scene"] = SCENE_PATH,
                        ["SceneSha256"] = sceneHash,
                        ["EditorSettingsBefore"] = settingsBefore,
                        ["EditorSettingsAfter"] = CaptureBuildSettings(),
                        ["BuildRecordedUtc"] = DateTime.UtcNow.ToString("O"),
                        ["OrdinaryBuildHooks"] = "Executed normally; changed generated files, Addressables and build-number assets recorded without restoring or bypassing them"
                    }
                }
            };
            var manifestPath = Path.Combine(request.OutputRoot, "build-manifest.json");
            RuntimeTickInputPlayerEvidence.WriteJson(manifestPath, manifest);
            WriteStatus(request, "Succeeded", "Build complete; launch this exact Player with its manifest and a fresh absolute report path", manifestPath, RuntimeTickInputPlayerEvidence.HashFile(manifestPath));
        }

        public static RuntimeTickInputPerformanceSourceFile[] CaptureFixtureSources(string projectRoot)
        {
            var relativeFiles = new[]
            {
                SDK_ROOT + "/Tests/Runtime/RuntimeTickInputPerformanceWorkload.cs",
                SDK_ROOT + "/Tests/Runtime/RuntimeTickInputPerformanceAllocations.cs",
                SDK_ROOT + "/Tests/Runtime/RuntimeTickInputPerformanceFixtureTypes.cs",
                SDK_ROOT + "/Tests/Runtime/Generated/RuntimeInputConsumptionFixtureGenerated.cs",
                SDK_ROOT + "/Tests/Runtime/Generated/RuntimeInputConsumptionAtomFixtureGenerated.cs",
                SDK_ROOT + "/Tests/Runtime/RuntimeTickInputPlayerBenchmarkRunner.cs",
                SDK_ROOT + "/Tests/Editor/RuntimeInputConsumptionFixtureGenerator.cs",
                SDK_ROOT + "/Tests/Editor/RuntimeTickInputPlayerBenchmarkMenu.cs",
                SDK_ROOT + "/Tests/Editor/RuntimeTickInputPerformanceTests.cs",
                SDK_ROOT + "/Tests/Editor/RuntimeTickInputPerformanceInstrumentation.cs"
            };
            return relativeFiles.OrderBy(file => file, StringComparer.Ordinal).Select(file => new RuntimeTickInputPerformanceSourceFile { File = file, Sha256 = RuntimeTickInputPlayerEvidence.HashFile(Path.Combine(projectRoot, file)) }).ToArray();
        }

        private static void EnsureTechnicalScene()
        {
            var active = SceneManager.GetActiveScene();
            var scene = SceneManager.GetSceneByPath(SCENE_PATH);
            var owned = !scene.IsValid() || !scene.isLoaded;
            try
            {
                if (owned)
                {
                    if (File.Exists(SCENE_PATH))
                        scene = EditorSceneManager.OpenScene(SCENE_PATH, OpenSceneMode.Additive);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(SCENE_PATH));
                        scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                        var root = new GameObject(nameof(RuntimeTickInputPlayerBenchmarkRunner));
                        SceneManager.MoveGameObjectToScene(root, scene);
                        root.AddComponent<RuntimeTickInputPlayerBenchmarkRunner>();
                        if (!EditorSceneManager.SaveScene(scene, SCENE_PATH))
                            throw new InvalidOperationException("Could not save the owned technical benchmark scene.");
                    }
                }
                var roots = scene.GetRootGameObjects();
                if (scene.isDirty || roots.Length != 1 || roots[0].GetComponent<RuntimeTickInputPlayerBenchmarkRunner>() == null || roots[0].GetComponents<Component>().Length != 2 || roots[0].transform.childCount != 0)
                    throw new InvalidOperationException("Technical scene must be saved and contain only its benchmark runner and Transform.");
            }
            finally
            {
                if (owned && scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, true);
                if (active.IsValid() && active.isLoaded)
                    SceneManager.SetActiveScene(active);
            }
        }

        private static object CaptureBuildSettings() => new { ActiveTarget = EditorUserBuildSettings.activeBuildTarget.ToString(), Backend = PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone).ToString(), Stripping = PlayerSettings.GetManagedStrippingLevel(NamedBuildTarget.Standalone).ToString(), EditorCodeOptimization = CompilationPipeline.codeOptimization.ToString(), EditorUserBuildSettings.development, EditorUserBuildSettings.allowDebugging, EditorUserBuildSettings.connectProfiler, EditorUserBuildSettings.buildWithDeepProfilingSupport, BuildScenes = EditorBuildSettings.scenes.Select(scene => new { scene.path, scene.enabled }).ToArray() };

        private static RuntimeTickInputPlayerFileRecord[] CaptureHookFiles(string projectRoot)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(projectRoot, "ProjectSettings"), "*", SearchOption.TopDirectoryOnly))
            {
                paths.Add(Path.GetRelativePath(projectRoot, file).Replace('\\', '/'));
            }
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (path.StartsWith("Assets/AddressableAssetsData/", StringComparison.Ordinal) || path.Contains("/Generated/") && path.EndsWith(".cs", StringComparison.Ordinal) || path.Contains("/Resources/") && path.EndsWith("BuildNumber.txt", StringComparison.Ordinal) || string.Equals(path, PrefabGameAssetIndexConfiguration.IndexAssetPath, StringComparison.Ordinal))
                {
                    if (File.Exists(Path.Combine(projectRoot, path)))
                        paths.Add(path);
                }
            }
            return paths.OrderBy(path => path, StringComparer.Ordinal).Select(path => CaptureFile(projectRoot, path)).ToArray();
        }

        private static RuntimeTickInputPlayerFileRecord[] CaptureProductionSources(string projectRoot) => Directory.EnumerateFiles(Path.Combine(projectRoot, SDK_ROOT), "*.cs", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(projectRoot, path).Replace('\\', '/')).Where(path => !path.Contains("/Tests/") && !path.Contains("/Editor/")).OrderBy(path => path, StringComparer.Ordinal).Select(path => CaptureFile(projectRoot, path)).ToArray();

        private static RuntimeTickInputPlayerFileRecord CaptureFile(string projectRoot, string relativePath)
        {
            var absolute = Path.Combine(projectRoot, relativePath);
            return new RuntimeTickInputPlayerFileRecord { File = relativePath, Sha256 = RuntimeTickInputPlayerEvidence.HashFile(absolute), Length = new FileInfo(absolute).Length, Text = relativePath.EndsWith("BuildNumber.txt", StringComparison.Ordinal) ? File.ReadAllText(absolute) : null };
        }

        private static RuntimeTickInputPlayerFileChange[] CompareFiles(RuntimeTickInputPlayerFileRecord[] before, RuntimeTickInputPlayerFileRecord[] after)
        {
            var oldFiles = before.ToDictionary(file => file.File, StringComparer.Ordinal);
            var newFiles = after.ToDictionary(file => file.File, StringComparer.Ordinal);
            return oldFiles.Keys.Union(newFiles.Keys, StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).Where(path => !oldFiles.TryGetValue(path, out var oldFile) || !newFiles.TryGetValue(path, out var newFile) || oldFile.Sha256 != newFile.Sha256).Select(path => new RuntimeTickInputPlayerFileChange { File = path, Before = oldFiles.TryGetValue(path, out var oldFile) ? oldFile : null, After = newFiles.TryGetValue(path, out var newFile) ? newFile : null }).ToArray();
        }

        private static void WriteStatus(RuntimeTickInputPlayerBuildRequest request, string status, string detail, string manifestPath = null, string manifestHash = null)
        {
            var value = new { Status = status, Detail = detail, request.BuildId, request.OutputRoot, request.Development, request.RequestedUtc, RecordedUtc = DateTime.UtcNow.ToString("O"), ExecutablePath = Path.Combine(request.OutputRoot, "DingoCMSBenchmark.exe"), ManifestPath = manifestPath, ManifestSha256 = manifestHash };
            RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.OutputRoot, "build-status.json"), value);
            RuntimeTickInputPlayerEvidence.WriteJson(Path.Combine(request.ProjectRoot, LATEST_STATUS), value);
        }
    }

    [Serializable, Preserve]
    public class RuntimeTickInputPlayerBuildRequest
    {
        public string BuildId;
        public string OutputRoot;
        public string ProjectRoot;
        public bool Development;
        public string RequestedUtc;
    }
}
#endif
