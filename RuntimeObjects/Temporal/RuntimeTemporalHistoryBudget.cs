using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>Shared owner-thread accounting for retained history, staging, metadata and outstanding leases.</summary>
    public class RuntimeTemporalHistoryBudget
    {
        public const long LEASE_BYTES = 256;
        public readonly long MaxRetainedBytes;
        public readonly int MaxReadLeases;

        public long RetainedBytes { get; private set; }
        public int ActiveReadLeases { get; private set; }
        public long HighWaterRetainedBytes { get; private set; }
        public int HighWaterReadLeases { get; private set; }

        public RuntimeTemporalHistoryBudget(long maxRetainedBytes, int maxReadLeases)
        {
            if (maxRetainedBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxRetainedBytes));
            if (maxReadLeases <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReadLeases));
            MaxRetainedBytes = maxRetainedBytes;
            MaxReadLeases = maxReadLeases;
        }

        public bool TryReserve(long bytes)
        {
            if (bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            if (bytes > MaxRetainedBytes - RetainedBytes)
                return false;
            RetainedBytes += bytes;
            HighWaterRetainedBytes = Math.Max(HighWaterRetainedBytes, RetainedBytes);
            return true;
        }

        public void Release(long bytes)
        {
            if (bytes < 0 || bytes > RetainedBytes)
                throw new InvalidOperationException("Temporal accounting release exceeds its reservation.");
            RetainedBytes -= bytes;
        }

        public RuntimeTemporalHistoryResult TryAcquireLease()
        {
            if (ActiveReadLeases >= MaxReadLeases)
                return RuntimeTemporalHistoryResult.LeaseLimitExceeded;
            if (!TryReserve(LEASE_BYTES))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            ActiveReadLeases++;
            HighWaterReadLeases = Math.Max(HighWaterReadLeases, ActiveReadLeases);
            return RuntimeTemporalHistoryResult.Success;
        }

        public void ReleaseLease()
        {
            if (ActiveReadLeases <= 0)
                throw new InvalidOperationException("No temporal read lease is reserved.");
            ActiveReadLeases--;
            Release(LEASE_BYTES);
        }
    }
}
