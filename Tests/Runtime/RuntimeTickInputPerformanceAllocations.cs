#if MIRROR
using System;
using System.Threading;
using Unity.Profiling;

namespace DingoGameObjectsCMS.Tests.Runtime
{
    /// <summary>A bounded current-thread aggregate recorder. Marker values remain raw unless their unit and known-allocation controls establish bytes.</summary>
    public class RuntimeTickInputPerformanceAllocations : IDisposable
    {
        private const int SMALL_BYTES = 1024;
        private const int LARGE_BYTES = 1024 * 1024;
        private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
        private readonly RuntimeTickInputPerformanceManagedAllocationCalibration _managedBytes = new();
        private ProfilerRecorder _recorder;
        private bool _eventsSupported;
        private bool _bytesSupported;
        public readonly object Calibration;

        public RuntimeTickInputPerformanceAllocations()
        {
            string unit = null;
            string error = null;
            var empty = default(RuntimeTickInputPerformanceAllocationSample);
            var small = default(RuntimeTickInputPerformanceAllocationSample);
            var large = default(RuntimeTickInputPerformanceAllocationSample);
            var twice = default(RuntimeTickInputPerformanceAllocationSample);
            try
            {
                _recorder = new ProfilerRecorder(ProfilerCategory.Internal, "GC.Alloc", 1, ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
                if (_recorder.Valid)
                {
                    unit = _recorder.UnitType.ToString();
                    for (var i = 0; i < RuntimeTickInputPerformanceWorkload.WARMUP_ITERATIONS; i++)
                    {
                        Capture(Empty);
                        Capture(AllocateSmall);
                        Capture(AllocateLarge);
                        Capture(AllocateTwice);
                    }
                    empty = Capture(Empty);
                    small = Capture(AllocateSmall);
                    large = Capture(AllocateLarge);
                    twice = Capture(AllocateTwice);
                    _eventsSupported = empty.Valid && small.Valid && large.Valid && twice.Valid && empty.Events == 0 && small.Events == 1 && large.Events == 1 && twice.Events == 2;
                    _bytesSupported = _eventsSupported && unit == "Bytes" && empty.RawValue == 0 && small.RawValue >= SMALL_BYTES && large.RawValue >= LARGE_BYTES && large.RawValue - small.RawValue == LARGE_BYTES - SMALL_BYTES && twice.RawValue == large.RawValue * 2;
                }
            }
            catch (Exception exception)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
                if (_recorder.Valid)
                    _recorder.Stop();
            }
            Calibration = new
            {
                Counter = "ProfilerRecorder/Internal/GC.Alloc",
                Options = "SumAllSamplesInFrame|CollectOnlyOnCurrentThread,capacity1,no wrapping; Stop then GetSample(0).Count",
                Capacity = 1,
                RecorderValid = _recorder.Valid,
                MarkerUnit = unit,
                EventCounterSupported = _eventsSupported,
                ByteCounterSupported = _bytesSupported,
                SmallPayloadBytes = SMALL_BYTES,
                LargePayloadBytes = LARGE_BYTES,
                Empty = empty,
                Small = small,
                Large = large,
                TwiceLarge = twice,
                CurrentThreadByteCounter = _managedBytes,
                UnsupportedReason = error ?? (!_eventsSupported ? "Empty and known1/2 allocation controls did not establish a valid unsaturated current-thread event counter." : !_bytesSupported ? "Marker Value is not proven byte data: Bytes unit and exact known-size control deltas are required. Event counts remain independently usable." : null),
                Meaning = "ProfilerRecorder.Count is aggregate frame-sample storage count, never allocation-event count here. Events use ProfilerRecorderSample.Count. Value is raw marker-unit data unless Bytes and size controls pass; no conversion from TimeNanoseconds to bytes. Zero events requires a supported valid recorder. Null means unavailable. Native recorder storage and diagnostic records are outside CMS accounting. No unsafe/Emit, profiler enable switch or full-frame capture is used."
            };
        }

        public RuntimeTickInputPerformanceAllocationSample Measure(Action operation)
        {
            var managedBefore = _managedBytes.Supported ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var raw = Capture(operation);
            long? managed = _managedBytes.Supported && raw.SameThread ? GC.GetAllocatedBytesForCurrentThread() - managedBefore : null;
            return new RuntimeTickInputPerformanceAllocationSample(_eventsSupported && raw.Valid ? raw.Events : null, _bytesSupported && raw.Valid ? raw.RawValue : null, raw.RawValue, raw.AggregateSamples, raw.Valid && _eventsSupported, raw.SameThread, managed);
        }

        private RuntimeTickInputPerformanceAllocationSample Capture(Action operation)
        {
            var thread = Thread.CurrentThread.ManagedThreadId;
            if (!_recorder.Valid || thread != _thread)
            {
                operation();
                return new RuntimeTickInputPerformanceAllocationSample(null, null, null, 0, false, thread == _thread, null);
            }
            _recorder.Reset();
            _recorder.Start();
            try { operation(); }
            finally { _recorder.Stop(); }
            var sameThread = Thread.CurrentThread.ManagedThreadId == _thread;
            var samples = _recorder.Count;
            var valid = sameThread && !_recorder.WrappedAround && samples <= 1;
            if (!valid)
                return new RuntimeTickInputPerformanceAllocationSample(null, null, null, samples, false, sameThread, null);
            if (samples == 0)
                return new RuntimeTickInputPerformanceAllocationSample(0, null, 0, 0, true, sameThread, null);
            var sample = _recorder.GetSample(0);
            return new RuntimeTickInputPerformanceAllocationSample(sample.Count, null, sample.Value, samples, sample.Count >= 0, sameThread, null);
        }

        public void Dispose()
        {
            if (_recorder.Valid)
                _recorder.Dispose();
        }

        private static void Empty() { }
        private static void AllocateSmall() { var probe = new byte[SMALL_BYTES]; GC.KeepAlive(probe); }
        private static void AllocateLarge() { var probe = new byte[LARGE_BYTES]; GC.KeepAlive(probe); }
        private static void AllocateTwice() { var first = new byte[LARGE_BYTES]; var second = new byte[LARGE_BYTES]; GC.KeepAlive(first); GC.KeepAlive(second); }
    }

    public readonly struct RuntimeTickInputPerformanceAllocationSample
    {
        public readonly long? Events;
        public readonly long? Bytes;
        public readonly long? RawValue;
        public readonly int AggregateSamples;
        public readonly bool Valid;
        public readonly bool SameThread;
        public readonly long? ManagedCounterBytes;
        public RuntimeTickInputPerformanceAllocationSample(long? events, long? bytes, long? rawValue, int samples, bool valid, bool sameThread, long? managedBytes) { Events = events; Bytes = bytes; RawValue = rawValue; AggregateSamples = samples; Valid = valid; SameThread = sameThread; ManagedCounterBytes = managedBytes; }
    }

    public class RuntimeTickInputPerformanceManagedAllocationCalibration
    {
        public const int PROBE_BYTES = 1024 * 1024;
        public readonly string Counter = "GC.GetAllocatedBytesForCurrentThread";
        public readonly int ProbePayloadBytes = PROBE_BYTES;
        public readonly long ObservedBytes;
        public readonly bool Supported;
        public readonly string UnsupportedReason;
        public readonly string Meaning = "Current-thread managed allocations, not live/retained memory or native allocations; null means unsupported or a changed thread.";

        public RuntimeTickInputPerformanceManagedAllocationCalibration()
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
}
#endif
