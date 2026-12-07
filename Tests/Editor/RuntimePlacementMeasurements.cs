using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimePlacementMeasurements
    {
        private readonly string _series;
        private readonly List<PlacementMeasurementRow> _rows = new();
        private readonly string _byteSource;
        private readonly string _gcCalibration;

        private static ProfilerRecorder AllocationRecorder() => new(ProfilerCategory.Memory, "GC.Alloc", 1,
            ProfilerRecorderOptions.WrapAroundWhenCapacityReached | ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.CollectOnlyOnCurrentThread);

        public RuntimePlacementMeasurements(string seriesName)
        {
            if (string.IsNullOrWhiteSpace(seriesName) || Path.GetFileName(seriesName) != seriesName)
                throw new ArgumentException("Use a single file name for the measurement series.", nameof(seriesName));
            _series = seriesName;
            var empty = Calibrate(0);
            var small = Calibrate(4096);
            var large = Calibrate(65536);
            if (empty.Count != 0 || small.Count < 1 || large.Count < 1)
                throw new InvalidOperationException($"GC.Alloc calibration differs from the controlled empty/allocated windows ({empty.Count}/{small.Count}/{large.Count}).");
            bool Matches(long first, long second) => first >= 4096 && first <= 5120 && second >= 65536 && second <= 66560;
            _byteSource = Matches(small.ThreadBytes, large.ThreadBytes) ? "GC.GetAllocatedBytesForCurrentThread" :
                Matches(small.FrameBytes, large.FrameBytes) ? "GC Allocated In Frame (all threads, synchronous window)" : "unavailable";
            _gcCalibration = $"payloads:none/4096/65536;events:{empty.Count}/{small.Count}/{large.Count};threadBytes:{empty.ThreadBytes}/{small.ThreadBytes}/{large.ThreadBytes};frameBytes:{empty.FrameBytes}/{small.FrameBytes}/{large.FrameBytes}";
        }

        private static (long Count, long ThreadBytes, long FrameBytes) Calibrate(int payloadSize)
        {
            using var recorder = AllocationRecorder();
            using var frame = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            if (!recorder.Valid)
                throw new InvalidOperationException("Unity GC.Alloc recorder unavailable.");
            var frameBefore = frame.Valid ? frame.CurrentValue : 0;
            var threadBefore = GC.GetAllocatedBytesForCurrentThread();
            recorder.Start();
            if (payloadSize > 0)
            {
                var payload = new byte[payloadSize];
                GC.KeepAlive(payload);
            }
            recorder.Stop();
            var threadBytes = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
            var frameBytes = frame.Valid ? frame.CurrentValue - frameBefore : 0;
            return (recorder.Count == 0 ? 0 : recorder.GetSample(0).Count, threadBytes, frameBytes);
        }

        // Negative repetition numbers identify warm-up runs. Preserve these in raw data only.
        public void Measure(string domain, string operation, int count, int repetition, Action action, Func<string> counters = null)
        {
            using var recorder = AllocationRecorder();
            using var frame = _byteSource.StartsWith("GC Allocated In Frame", StringComparison.Ordinal) ? ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame") : default;
            var bytes = frame.Valid ? frame.CurrentValue : GC.GetAllocatedBytesForCurrentThread();
            recorder.Start();
            var started = Stopwatch.GetTimestamp();
            action();
            var ticks = Stopwatch.GetTimestamp() - started;
            recorder.Stop();
            long? allocated = _byteSource == "unavailable" ? null : (frame.Valid ? frame.CurrentValue : GC.GetAllocatedBytesForCurrentThread()) - bytes;
            var gcCount = recorder.Count == 0 ? 0 : recorder.GetSample(0).Count;
            _rows.Add(new PlacementMeasurementRow(domain, operation, count, repetition, ticks, gcCount, allocated, counters?.Invoke()));
        }

        public string Save()
        {
            var configured = Environment.GetEnvironmentVariable("DINGOCMS_STAGE4_MEASUREMENTS");
            var directory = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine("Temp", "DingoCMS", "Stage4", "Measurements") : configured);
            Directory.CreateDirectory(directory);
            var raw = new StringBuilder("series,domain,operation,placements,repetition,elapsed_ticks,elapsed_ms,gc_allocations,allocated_bytes,counters\n");
            foreach (var row in _rows)
            {
                Append(raw, _series, row.Domain, row.Operation, row.Placements, row.Repetition, row.Ticks, row.Milliseconds, row.Allocations, row.Bytes, row.Counters);
            }
            var summary = new StringBuilder("series,domain,operation,placements,samples,elapsed_ms_median,elapsed_ms_p95,elapsed_ms_min,elapsed_ms_max,gc_allocations_median,gc_allocations_p95,gc_allocations_min,gc_allocations_max,allocated_bytes_median,allocated_bytes_p95,allocated_bytes_min,allocated_bytes_max\n");
            foreach (var group in _rows.Where(row => row.Repetition >= 0).GroupBy(row => (row.Domain, row.Operation, row.Placements)))
            {
                var time = group.Select(row => row.Milliseconds).OrderBy(value => value).ToArray();
                var allocations = group.Select(row => (double)row.Allocations).OrderBy(value => value).ToArray();
                var bytes = group.Where(row => row.Bytes.HasValue).Select(row => (double)row.Bytes.Value).OrderBy(value => value).ToArray();
                var p95 = (int)Math.Ceiling(time.Length * 0.95) - 1;
                Append(summary, _series, group.Key.Domain, group.Key.Operation, group.Key.Placements, time.Length, Median(time), time[p95], time[0], time[time.Length - 1],
                    Median(allocations), allocations[p95], allocations[0], allocations[allocations.Length - 1],
                    bytes.Length == 0 ? null : (double?)Median(bytes), bytes.Length == 0 ? null : (double?)bytes[p95],
                    bytes.Length == 0 ? null : (double?)bytes[0], bytes.Length == 0 ? null : (double?)bytes[bytes.Length - 1]);
            }
            File.WriteAllText(Path.Combine(directory, _series + "-raw.csv"), raw.ToString());
            File.WriteAllText(Path.Combine(directory, _series + "-summary.csv"), summary.ToString());
            var environment = new List<string>
            {
                "utc=" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                "unity=" + Application.unityVersion,
                "platform=" + Application.platform,
                "target=" + EditorUserBuildSettings.activeBuildTarget,
                "processor=" + SystemInfo.processorType,
                "processorCount=" + SystemInfo.processorCount,
                "systemMemoryMb=" + SystemInfo.systemMemorySize,
                "operatingSystem=" + SystemInfo.operatingSystem,
                "stopwatchFrequency=" + Stopwatch.Frequency,
                "gcWindow=Unity ProfilerRecorder GC.Alloc on the current thread across the timed synchronous action",
                "gcByteSource=" + _byteSource,
                "gcCalibration=" + _gcCalibration,
                "label=" + Environment.GetEnvironmentVariable("DINGOCMS_STAGE4_MEASUREMENT_LABEL")
            };
            var folder = Path.Combine(Application.dataPath, "AppSDK", "DingoGameObjectsCMS", "Tests", "Editor");
            var fixtureFiles = new[] { "RuntimePlacementMeasurements.cs", "RuntimePlacementBaselineMeasurementTests.cs", "RuntimePlacementMeasurementTests.cs", "RuntimePlacementRegistryTests.cs", "RuntimeStoreObserverTests.cs" };
            using var algorithm = SHA256.Create();
            foreach (var name in fixtureFiles)
            {
                var path = Path.Combine(folder, name);
                if (!File.Exists(path))
                    continue;
                using var file = File.OpenRead(path);
                environment.Add("sha256:" + name + "=" + BitConverter.ToString(algorithm.ComputeHash(file)).Replace("-", "").ToLowerInvariant());
            }
            File.WriteAllLines(Path.Combine(directory, _series + "-environment.txt"), environment);
            return directory;
        }

        private static double Median(double[] sorted) => (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;

        private static void Append(StringBuilder text, params object[] cells)
        {
            for (var i = 0; i < cells.Length; i++)
            {
                if (i != 0)
                    text.Append(',');
                var value = Convert.ToString(cells[i], CultureInfo.InvariantCulture) ?? string.Empty;
                text.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
            }
            text.Append('\n');
        }
    }

    readonly struct PlacementMeasurementRow
    {
        public readonly string Domain;
        public readonly string Operation;
        public readonly int Placements;
        public readonly int Repetition;
        public readonly long Ticks;
        public readonly long Allocations;
        public readonly long? Bytes;
        public readonly string Counters;
        public double Milliseconds => (double)Ticks * 1000 / Stopwatch.Frequency;

        public PlacementMeasurementRow(string domain, string operation, int placements, int repetition, long ticks, long allocations, long? bytes, string counters)
        {
            Domain = domain;
            Operation = operation;
            Placements = placements;
            Repetition = repetition;
            Ticks = ticks;
            Allocations = allocations;
            Bytes = bytes;
            Counters = counters;
        }
    }
}
