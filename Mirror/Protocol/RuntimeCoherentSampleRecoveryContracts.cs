using System;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Explicit owner policy. A retry never extends the original recovery deadline.</summary>
    public readonly struct RuntimeCoherentSampleRecoveryLimits
    {
        public readonly int MaxRequests;
        public readonly int MaxRetriesPerMaintenance;
        public readonly double RetryIntervalSeconds;
        public readonly double TimeoutSeconds;
        public bool IsValid => MaxRequests > 0 && MaxRetriesPerMaintenance > 0 && RetryIntervalSeconds > 0 && !double.IsNaN(RetryIntervalSeconds) && !double.IsInfinity(RetryIntervalSeconds) && TimeoutSeconds >= RetryIntervalSeconds && !double.IsNaN(TimeoutSeconds) && !double.IsInfinity(TimeoutSeconds);

        public RuntimeCoherentSampleRecoveryLimits(int maxRequests, int maxRetriesPerMaintenance, double retryIntervalSeconds, double timeoutSeconds)
        {
            MaxRequests = maxRequests;
            MaxRetriesPerMaintenance = maxRetriesPerMaintenance;
            RetryIntervalSeconds = retryIntervalSeconds;
            TimeoutSeconds = timeoutSeconds;
            if (!IsValid)
                throw new ArgumentException("Coherent recovery requires finite positive retry/age bounds and bounded attempts.");
        }
    }

    public enum RuntimeCoherentSampleRecoveryReason : byte { MissingBase = 1, AssemblyExpired = 2, DependenciesExpired = 3, WindowExceeded = 4, NoProgress = 5 }
    public enum RuntimeCoherentSampleRecoveryResult : byte { Accepted, Duplicate, Stale, Invalid, RateLimited, Retired }

    /// <summary>An authenticated peer's bounded advisory request. It is neither a decoded proof nor an applied proof.</summary>
    public readonly struct RuntimeCoherentSampleRecoveryRequest
    {
        public readonly RuntimeCoherentStreamIdentity Stream;
        public readonly ulong RequestId;
        public readonly RuntimeCoherentSampleRecoveryReason Reason;
        public bool IsValid => Stream.IsValid && RequestId != 0 && (Reason is RuntimeCoherentSampleRecoveryReason.MissingBase
            or RuntimeCoherentSampleRecoveryReason.AssemblyExpired
            or RuntimeCoherentSampleRecoveryReason.DependenciesExpired
            or RuntimeCoherentSampleRecoveryReason.WindowExceeded
            or RuntimeCoherentSampleRecoveryReason.NoProgress);

        public RuntimeCoherentSampleRecoveryRequest(RuntimeCoherentStreamIdentity stream, ulong requestId, RuntimeCoherentSampleRecoveryReason reason)
        {
            Stream = stream;
            RequestId = requestId;
            Reason = reason;
            if (!IsValid)
                throw new ArgumentException("A coherent recovery request requires an exact stream, positive request identity and known reason.");
        }
    }

    /// <summary>All identities at or below the floor are permanently abandoned. No allowed successor may depend on one of them.</summary>
    public readonly struct RuntimeCoherentSampleRetirement
    {
        public readonly RuntimeCoherentStreamIdentity Stream;
        public readonly ulong RetiredThrough;
        public readonly ulong RequestId;
        public bool IsValid => Stream.IsValid && (RetiredThrough != 0 || RequestId != 0);

        public RuntimeCoherentSampleRetirement(RuntimeCoherentStreamIdentity stream, ulong retiredThrough, ulong requestId = 0)
        {
            Stream = stream;
            RetiredThrough = retiredThrough;
            RequestId = requestId;
            if (!IsValid)
                throw new ArgumentException("A retirement requires an exact stream and a positive floor or explicit initial recovery request.");
        }
    }
}
