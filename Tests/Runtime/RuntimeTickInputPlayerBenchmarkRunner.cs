#if MIRROR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Runtime
{
    /// <summary>Explicit technical-scene entry point. Ordinary Players without benchmark arguments do no work.</summary>
    [DisallowMultipleComponent]
    public class RuntimeTickInputPlayerBenchmarkRunner : MonoBehaviour
    {
        public const string MANIFEST_ARGUMENT = "--dingocms-benchmark-manifest";
        public const string OUTPUT_ARGUMENT = "--dingocms-benchmark-output";
        public const string MANIFEST_HASH_ARGUMENT = "--dingocms-benchmark-manifest-sha256";

        private IEnumerator Start()
        {
            var arguments = Environment.GetCommandLineArgs();
            if (Array.IndexOf(arguments, MANIFEST_ARGUMENT) < 0 && Array.IndexOf(arguments, OUTPUT_ARGUMENT) < 0)
                yield break;
            yield return null;
            Application.Quit(Execute(arguments));
        }

        public static int Execute(string[] arguments)
        {
            string output = null;
            var ownsOutput = false;
            try
            {
                output = ReadAbsoluteArgument(arguments, OUTPUT_ARGUMENT);
                if (File.Exists(output) || File.Exists(output + ".status.json") || File.Exists(output + ".failure.json"))
                    throw new InvalidOperationException("Benchmark output already exists; select a fresh path: " + output);
                ownsOutput = true;
                var manifestPath = ReadAbsoluteArgument(arguments, MANIFEST_ARGUMENT);
                var expectedHash = ReadArgument(arguments, MANIFEST_HASH_ARGUMENT);
                var actualHash = RuntimeTickInputPlayerEvidence.HashFile(manifestPath);
                if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Benchmark build manifest checksum does not match its launch argument.");
                var manifest = JsonConvert.DeserializeObject<RuntimeTickInputPlayerBuildManifest>(File.ReadAllText(manifestPath));
                if (manifest == null || manifest.SchemaVersion != 1 || manifest.Environment == null || manifest.Environment.FixtureSourceFiles == null || manifest.Environment.FixtureSourceFiles.Length == 0)
                    throw new InvalidOperationException("Benchmark build manifest is missing its source identity or has an unsupported schema.");
                if (Application.isEditor || Application.platform != RuntimePlatform.WindowsPlayer)
                    throw new InvalidOperationException("This entry point requires the explicitly built Windows technical Player.");
                if (!string.Equals(manifest.BuildGuid?.Replace("-", ""), Application.buildGUID?.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Benchmark manifest belongs to a different Player build.");
                if (manifest.Development != Debug.isDebugBuild)
                    throw new InvalidOperationException("Benchmark manifest development mode differs from the running Player.");
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                var environment = manifest.Environment;
                environment.BuildMetadata ??= new Dictionary<string, object>();
                environment.BuildMetadata["ManifestPath"] = manifestPath;
                environment.BuildMetadata["ManifestSha256"] = actualHash;
                environment.BuildMetadata["PlayerBuildGuid"] = Application.buildGUID;
                environment.BuildMetadata["PlayerDevelopment"] = Debug.isDebugBuild;
                environment.BuildMetadata["PlayerBatchMode"] = Application.isBatchMode;
                environment.BuildMetadata["PlayerCommandLine"] = arguments;
                environment.Progress = stage => WriteStatus(output, "Running", stage);
                WriteStatus(output, "Running", "Calibration and warmup");
                var report = RuntimeTickInputPerformanceWorkload.Run(environment);
                RuntimeTickInputPlayerEvidence.WriteJson(output, report);
                WriteStatus(output, "Succeeded", "All workload, wire, outcome and cleanup checks completed");
                return 0;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                if (ownsOutput)
                {
                    try
                    {
                        RuntimeTickInputPlayerEvidence.WriteJson(output + ".failure.json", new { Status = "Failed", RecordedUtc = DateTime.UtcNow.ToString("O"), Error = exception.ToString(), PlayerBuildGuid = Application.buildGUID });
                        WriteStatus(output, "Failed", exception.Message);
                    }
                    catch (Exception writeException)
                    {
                        Debug.LogException(writeException);
                    }
                }
                return 1;
            }
        }

        public static string ReadArgument(string[] arguments, string key)
        {
            var index = Array.IndexOf(arguments, key);
            if (index < 0 || index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index + 1]) || Array.LastIndexOf(arguments, key) != index)
                throw new ArgumentException("Exactly one argument and value are required: " + key);
            return arguments[index + 1];
        }

        public static string ReadAbsoluteArgument(string[] arguments, string key)
        {
            var value = ReadArgument(arguments, key);
            if (!Path.IsPathFullyQualified(value))
                throw new ArgumentException("Benchmark paths must be absolute: " + key);
            return Path.GetFullPath(value);
        }

        private static void WriteStatus(string output, string status, string stage) => RuntimeTickInputPlayerEvidence.WriteJson(output + ".status.json", new { Status = status, Stage = stage, RecordedUtc = DateTime.UtcNow.ToString("O"), OutputPath = output });
    }

    [Serializable, Preserve]
    public class RuntimeTickInputPlayerBuildManifest
    {
        public int SchemaVersion = 1;
        public string BuildGuid;
        public string BuildId;
        public string ExecutablePath;
        public string ExecutableSha256;
        public string Backend;
        public bool Development;
        public RuntimeTickInputPerformanceEnvironment Environment;
        public RuntimeTickInputPlayerFileRecord[] HookInputsBefore;
        public RuntimeTickInputPlayerFileRecord[] HookOutputsAfter;
        public RuntimeTickInputPlayerFileChange[] HookChanges;
        public RuntimeTickInputPlayerFileRecord[] ProductionSources;
    }

    [Serializable, Preserve]
    public class RuntimeTickInputPlayerFileRecord
    {
        public string File;
        public string Sha256;
        public long Length;
        public string Text;
    }

    [Serializable, Preserve]
    public class RuntimeTickInputPlayerFileChange
    {
        public string File;
        public RuntimeTickInputPlayerFileRecord Before;
        public RuntimeTickInputPlayerFileRecord After;
    }

    public static class RuntimeTickInputPlayerEvidence
    {
        public static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            using var algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        public static string HashText(string text)
        {
            using var algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }

        public static void WriteJson(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + ".writing";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, Formatting.Indented));
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
    }
}
#endif
