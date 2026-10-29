using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeCoherentSampleAssemblyResult : byte { Staged, Complete, Duplicate, Expired, StaleStream, RetiredSample, Conflict, BudgetExceeded, LeaseLimitExceeded, Retired }
    public enum RuntimeCoherentSampleAssemblerState : byte { Active, Retired, Disposed }
    public enum RuntimeCoherentSampleAssemblyEntryState : byte { Pending, Complete, Expired, Conflict }

    public readonly struct RuntimeCoherentSampleAssemblyLimits
    {
        public readonly int MaxTrackedSamples;
        public readonly int MaxPendingSamples;
        public readonly int MaxSampleBytes;
        public readonly int MaxFragments;
        public readonly double TimeoutSeconds;

        public RuntimeCoherentSampleAssemblyLimits(int maxTrackedSamples, int maxPendingSamples, int maxSampleBytes, int maxFragments, double timeoutSeconds)
        {
            if (maxTrackedSamples <= 0 || maxPendingSamples <= 0 || maxPendingSamples > maxTrackedSamples || maxSampleBytes <= 0 || maxSampleBytes > RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES || maxFragments <= 0 || maxFragments > RuntimeCoherentSampleFragment.MAX_FRAGMENTS || double.IsNaN(timeoutSeconds) || double.IsInfinity(timeoutSeconds) || timeoutSeconds <= 0)
                throw new ArgumentException("Assembly limits must bound tracked certificates, pending buffers, sample bytes, fragments and lifetime.");
            MaxTrackedSamples = maxTrackedSamples;
            MaxPendingSamples = maxPendingSamples;
            MaxSampleBytes = maxSampleBytes;
            MaxFragments = maxFragments;
            TimeoutSeconds = timeoutSeconds;
        }

        public bool IsValid => MaxTrackedSamples > 0 && MaxPendingSamples > 0 && MaxPendingSamples <= MaxTrackedSamples && MaxSampleBytes > 0 && MaxSampleBytes <= RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES && MaxFragments > 0 && MaxFragments <= RuntimeCoherentSampleFragment.MAX_FRAGMENTS && !double.IsNaN(TimeoutSeconds) && !double.IsInfinity(TimeoutSeconds) && TimeoutSeconds > 0;
    }

    /// <summary>Complete encoded transport bytes, not a decoded baseline or an applied-state proof. The owner-thread pin survives assembler retirement.</summary>
    public class RuntimeCoherentSampleAssemblyLease : IDisposable
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly long _bufferCharge;
        private byte[] _encoded;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly string EncodedHash;
        public readonly double FirstSeen;
        public bool IsReleased => _encoded == null;
        public int EncodedBytes => RequireEncoded().Length;

        private RuntimeCoherentSampleAssemblyLease(RuntimeTemporalHistoryBudget budget, RuntimeCoherentSampleAssemblyEntry entry)
        {
            _budget = budget;
            _bufferCharge = entry.BufferCharge;
            Sample = entry.Sample;
            ManifestHash = entry.ManifestHash;
            EncodedHash = entry.EncodedHash;
            FirstSeen = entry.FirstSeen;
            _encoded = entry.Buffer;
        }

        /// <summary>SDK transfer primitive: only an exact prepared entry privately retained by this assembler can issue a pin.</summary>
        public static RuntimeCoherentSampleAssemblyResult TryAcquirePrepared(RuntimeCoherentSampleAssembler owner, RuntimeTemporalHistoryBudget budget, RuntimeCoherentSampleAssemblyEntry entry, out RuntimeCoherentSampleAssemblyLease lease)
        {
            lease = null;
            if (owner == null || !owner.OwnsPreparedEntry(entry, budget))
                throw new ArgumentException("An assembly pin requires its owner's complete integrity-checked entry.");
            var pin = budget.TryAcquireLease();
            if (pin != RuntimeTemporalHistoryResult.Success)
                return pin == RuntimeTemporalHistoryResult.LeaseLimitExceeded ? RuntimeCoherentSampleAssemblyResult.LeaseLimitExceeded : RuntimeCoherentSampleAssemblyResult.BudgetExceeded;
            try
            {
                lease = new RuntimeCoherentSampleAssemblyLease(budget, entry);
                return RuntimeCoherentSampleAssemblyResult.Complete;
            }
            catch
            {
                budget.ReleaseLease();
                throw;
            }
        }

        /// <summary>The caller owns this transient copy; retaining it separately requires its own accounting.</summary>
        public byte[] CopyPayload() => (byte[])RequireEncoded().Clone();

        public void Dispose()
        {
            if (_encoded == null)
                return;
            _encoded = null;
            _budget.Release(_bufferCharge);
            _budget.ReleaseLease();
        }

        private byte[] RequireEncoded() => _encoded ?? throw new ObjectDisposedException(nameof(RuntimeCoherentSampleAssemblyLease));
    }

    /// <summary>Bounded immutable-identity certificate. Completed/expired entries retain fragment hashes until the owner advances its explicit retirement floor.</summary>
    public class RuntimeCoherentSampleAssemblyEntry
    {
        public const long ENTRY_BYTES = 512;
        public const long ARRAY_BYTES = 64;
        public const long ENVELOPE_BYTES = 512;
        public const long FRAGMENT_FINGERPRINT_BYTES = 200;

        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly string EncodedHash;
        public readonly int TotalBytes;
        public readonly int FragmentBytes;
        public readonly double FirstSeen;
        public readonly string[] FragmentHashes;
        public readonly long CertificateCharge;
        public readonly long BufferCharge;
        public byte[] Buffer;
        public int ReceivedCount;
        public bool IntegrityChecked;
        public RuntimeCoherentSampleAssemblyEntryState State;

        public RuntimeCoherentSampleAssemblyEntry(RuntimeCoherentSampleFragment fragment, double firstSeen)
        {
            Sample = fragment.Sample;
            ManifestHash = fragment.ManifestHash;
            EncodedHash = fragment.EncodedHash;
            TotalBytes = fragment.TotalBytes;
            FragmentBytes = fragment.FragmentBytes;
            FirstSeen = firstSeen;
            CertificateCharge = MeasureCertificate(fragment.Count);
            BufferCharge = MeasureBuffer(fragment.TotalBytes);
            FragmentHashes = new string[fragment.Count];
            Buffer = new byte[fragment.TotalBytes];
        }

        public bool Matches(RuntimeCoherentSampleFragment fragment) => Sample.Equals(fragment.Sample) && string.Equals(ManifestHash, fragment.ManifestHash, StringComparison.Ordinal) && string.Equals(EncodedHash, fragment.EncodedHash, StringComparison.Ordinal) && TotalBytes == fragment.TotalBytes && FragmentBytes == fragment.FragmentBytes;
        public static long MeasureCertificate(int fragmentCount) => checked(ENTRY_BYTES + ARRAY_BYTES + (long)FRAGMENT_FINGERPRINT_BYTES * fragmentCount);
        // The complete lease retains identity/hash metadata after its assembly certificate has been released.
        public static long MeasureBuffer(int sampleBytes) => checked(ENVELOPE_BYTES + ARRAY_BYTES + sampleBytes);
    }

    /// <summary>One explicit stream owner. Receive has no callbacks and emits no ACK/publication; the consumer must validate the complete manifest and decode separately.</summary>
    public class RuntimeCoherentSampleAssembler : IDisposable
    {
        public const long OWNER_BYTES = 512;

        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly RuntimeCoherentSampleAssemblyLimits _limits;
        private readonly Dictionary<ulong, RuntimeCoherentSampleAssemblyEntry> _entries = new();
        private double _lastTime;
        private bool _ownerReserved;
        public readonly RuntimeCoherentStreamIdentity Stream;
        public RuntimeCoherentSampleAssemblerState State { get; private set; }
        public ulong RetiredThrough { get; private set; }
        public int TrackedCount => _entries.Count;
        public int PendingCount { get; private set; }

        public RuntimeCoherentSampleAssembler(RuntimeCoherentStreamIdentity stream, RuntimeTemporalHistoryBudget budget, RuntimeCoherentSampleAssemblyLimits limits)
        {
            if (!stream.IsValid || !limits.IsValid)
                throw new ArgumentException("An assembler requires one exact stream lifetime and bounded retention policy.");
            Stream = stream;
            _budget = budget ?? throw new ArgumentNullException(nameof(budget));
            _limits = limits;
            if (!_budget.TryReserve(OWNER_BYTES))
                throw new InvalidOperationException("The shared temporal budget cannot retain an assembler owner.");
            _ownerReserved = true;
        }

        public RuntimeCoherentSampleAssemblyResult Receive(RuntimeCoherentSampleFragment fragment, double now, out RuntimeCoherentSampleAssemblyLease completed)
        {
            completed = null;
            if (State != RuntimeCoherentSampleAssemblerState.Active)
                return RuntimeCoherentSampleAssemblyResult.Retired;
            if (fragment == null)
                throw new ArgumentNullException(nameof(fragment));
            ObserveTime(now);
            ExpireCore(now);
            if (!fragment.Sample.Stream.Equals(Stream))
                return RuntimeCoherentSampleAssemblyResult.StaleStream;
            if (fragment.Sample.Sequence <= RetiredThrough)
                return RuntimeCoherentSampleAssemblyResult.RetiredSample;
            if (!_entries.TryGetValue(fragment.Sample.Sequence, out var entry))
            {
                if (fragment.TotalBytes > _limits.MaxSampleBytes || fragment.Count > _limits.MaxFragments || _entries.Count >= _limits.MaxTrackedSamples || PendingCount >= _limits.MaxPendingSamples)
                    return RuntimeCoherentSampleAssemblyResult.BudgetExceeded;
                var charge = checked(RuntimeCoherentSampleAssemblyEntry.MeasureCertificate(fragment.Count) + RuntimeCoherentSampleAssemblyEntry.MeasureBuffer(fragment.TotalBytes));
                if (!_budget.TryReserve(charge))
                    return RuntimeCoherentSampleAssemblyResult.BudgetExceeded;
                try
                {
                    entry = new RuntimeCoherentSampleAssemblyEntry(fragment, now);
                    _entries.Add(fragment.Sample.Sequence, entry);
                    PendingCount++;
                }
                catch
                {
                    _budget.Release(charge);
                    throw;
                }
            }
            if (!entry.Matches(fragment))
                return Conflict(entry);
            if (entry.State == RuntimeCoherentSampleAssemblyEntryState.Conflict)
                return RuntimeCoherentSampleAssemblyResult.Conflict;
            var previousHash = entry.FragmentHashes[fragment.Index];
            if (previousHash != null && !string.Equals(previousHash, fragment.PayloadHash, StringComparison.Ordinal))
                return Conflict(entry);
            if (entry.State == RuntimeCoherentSampleAssemblyEntryState.Expired)
                return RuntimeCoherentSampleAssemblyResult.Expired;
            if (entry.State == RuntimeCoherentSampleAssemblyEntryState.Complete)
                return RuntimeCoherentSampleAssemblyResult.Duplicate;
            if (previousHash == null)
            {
                fragment.CopyPayloadTo(entry.Buffer, fragment.Offset);
                entry.FragmentHashes[fragment.Index] = fragment.PayloadHash;
                entry.ReceivedCount++;
            }
            if (entry.ReceivedCount != entry.FragmentHashes.Length)
                return previousHash == null ? RuntimeCoherentSampleAssemblyResult.Staged : RuntimeCoherentSampleAssemblyResult.Duplicate;
            if (!entry.IntegrityChecked)
            {
                var actual = RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(entry.Buffer));
                if (!string.Equals(actual, entry.EncodedHash, StringComparison.Ordinal))
                    return Conflict(entry);
                entry.IntegrityChecked = true;
            }
            var acquired = RuntimeCoherentSampleAssemblyLease.TryAcquirePrepared(this, _budget, entry, out completed);
            if (acquired != RuntimeCoherentSampleAssemblyResult.Complete)
                return acquired;
            entry.Buffer = null;
            entry.State = RuntimeCoherentSampleAssemblyEntryState.Complete;
            PendingCount--;
            return RuntimeCoherentSampleAssemblyResult.Complete;
        }

        public bool OwnsPreparedEntry(RuntimeCoherentSampleAssemblyEntry entry, RuntimeTemporalHistoryBudget budget) => State == RuntimeCoherentSampleAssemblerState.Active && ReferenceEquals(_budget, budget) && entry != null && entry.State == RuntimeCoherentSampleAssemblyEntryState.Pending && entry.Buffer != null && entry.IntegrityChecked && entry.ReceivedCount == entry.FragmentHashes.Length && _entries.TryGetValue(entry.Sample.Sequence, out var registered) && ReferenceEquals(entry, registered);

        public int Expire(double now)
        {
            if (State != RuntimeCoherentSampleAssemblerState.Active)
                return 0;
            ObserveTime(now);
            return ExpireCore(now);
        }

        public int RetireThrough(ulong sequence)
        {
            if (State != RuntimeCoherentSampleAssemblerState.Active || sequence <= RetiredThrough)
                return 0;
            RetiredThrough = sequence;
            var retired = new List<ulong>();
            foreach (var pair in _entries)
            {
                if (pair.Key <= sequence)
                    retired.Add(pair.Key);
            }
            foreach (var key in retired)
            {
                ReleaseEntry(_entries[key]);
                _entries.Remove(key);
            }
            return retired.Count;
        }

        public void Retire()
        {
            if (State != RuntimeCoherentSampleAssemblerState.Active)
                return;
            State = RuntimeCoherentSampleAssemblerState.Retired;
            Clear();
        }

        public void Dispose()
        {
            if (State == RuntimeCoherentSampleAssemblerState.Disposed)
                return;
            State = RuntimeCoherentSampleAssemblerState.Disposed;
            Clear();
        }

        private RuntimeCoherentSampleAssemblyResult Conflict(RuntimeCoherentSampleAssemblyEntry entry)
        {
            DropBuffer(entry);
            entry.State = RuntimeCoherentSampleAssemblyEntryState.Conflict;
            return RuntimeCoherentSampleAssemblyResult.Conflict;
        }

        private int ExpireCore(double now)
        {
            var expired = 0;
            foreach (var entry in _entries.Values)
            {
                if (entry.State != RuntimeCoherentSampleAssemblyEntryState.Pending || now - entry.FirstSeen < _limits.TimeoutSeconds)
                    continue;
                DropBuffer(entry);
                entry.State = RuntimeCoherentSampleAssemblyEntryState.Expired;
                expired++;
            }
            return expired;
        }

        private void ObserveTime(double now)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || now < _lastTime)
                throw new ArgumentOutOfRangeException(nameof(now), "Assembly maintenance requires a finite monotonic owner clock.");
            _lastTime = now;
        }

        private void DropBuffer(RuntimeCoherentSampleAssemblyEntry entry)
        {
            if (entry.Buffer == null)
                return;
            entry.Buffer = null;
            _budget.Release(entry.BufferCharge);
            PendingCount--;
        }

        private void ReleaseEntry(RuntimeCoherentSampleAssemblyEntry entry)
        {
            DropBuffer(entry);
            _budget.Release(entry.CertificateCharge);
        }

        private void Clear()
        {
            foreach (var entry in _entries.Values)
            {
                ReleaseEntry(entry);
            }
            _entries.Clear();
            if (_ownerReserved)
            {
                _ownerReserved = false;
                _budget.Release(OWNER_BYTES);
            }
        }
    }
}
