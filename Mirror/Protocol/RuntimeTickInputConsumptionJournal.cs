using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using UnityEngine;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public class RuntimeTickInputConsumptionJournalLimits
    {
        public readonly int MaxBindings;
        public readonly int MaxFacts;
        public readonly int MaxCapturedSamples;

        public RuntimeTickInputConsumptionJournalLimits(int maxBindings, int maxFacts, int maxCapturedSamples)
        {
            if (maxBindings <= 0 || maxBindings > RuntimeCoherentSampleInputProofCodec.MAX_BINDINGS || maxFacts <= 0 || maxFacts > RuntimeCoherentSampleInputProofCodec.MAX_STATUSES || maxCapturedSamples <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBindings), "Input proof journal bindings, facts and sample mapping history must be explicitly bounded.");
            MaxBindings = maxBindings;
            MaxFacts = maxFacts;
            MaxCapturedSamples = maxCapturedSamples;
        }
    }

    public class RuntimeTickInputConsumptionJournalFact
    {
        public readonly RuntimeTickInputUnitConsumption Consumption;
        public RuntimeCoherentSampleIdentity FirstIncludedSample;
        public RuntimeTickInputConsumptionJournalFact(RuntimeTickInputUnitConsumption consumption) => Consumption = consumption;
    }

    public class RuntimeTickInputConsumptionJournalBinding
    {
        public readonly RuntimeTickInputServerRegistration Registration;
        public readonly SortedDictionary<ulong, RuntimeTickInputConsumptionJournalFact> Facts = new();
        public ulong CoveredThrough;
        public RuntimeTickInputConsumptionJournalBinding(RuntimeTickInputServerRegistration registration) => Registration = registration;
    }

    /// <summary>Frozen proof selection. A failed/cancelled sample capture never advances the journal or first-included mapping.</summary>
    public class RuntimeTickInputProofCapture : IDisposable
    {
        private RuntimeTickInputConsumptionJournal _owner;
        public readonly RuntimeCoherentSampleInputProofSet Proofs;
        public readonly ulong Revision;
        public readonly long ReservedBytes;
        public bool IsCurrent => _owner != null && _owner.IsCurrent(this);

        public RuntimeTickInputProofCapture(RuntimeTickInputConsumptionJournal owner, RuntimeCoherentSampleInputProofSet proofs, ulong revision, long reservedBytes)
        {
            _owner = owner;
            Proofs = proofs;
            Revision = revision;
            ReservedBytes = reservedBytes;
        }

        public RuntimeTemporalHistoryResult MarkCaptured(RuntimeCoherentSampleLease sample) => _owner == null ? RuntimeTemporalHistoryResult.StaleOwner : _owner.MarkCaptured(this, sample);

        public void Dispose()
        {
            var owner = _owner;
            if (owner == null)
                return;
            _owner = null;
            owner.ReleaseCapture(this);
        }
    }

    /// <summary>Maps trusted terminal unit facts to completed sample boundaries. Transport custody and receipt prefixes are never coverage.</summary>
    public class RuntimeTickInputConsumptionJournal : IDisposable
    {
        public const long OWNER_BYTES = 512;
        public const long BINDING_BYTES = 512;
        public const long FACT_BYTES = 384;
        public const long CAPTURE_BYTES = 512;
        private readonly RuntimeTickInputServerCoordinator _inputs;
        private readonly RuntimeTickInputConsumptionJournalLimits _limits;
        private readonly Dictionary<RuntimeTickInputBindingIdentity, RuntimeTickInputConsumptionJournalBinding> _bindings = new();
        private readonly Queue<RuntimeCoherentSampleIdentity> _captured = new();
        private RuntimeTickInputProofCapture _capture;
        private RuntimeCoherentSampleBoundary _lastBoundary;
        private ulong _lastSample;
        private ulong _revision;
        private int _facts;
        private bool _disposed;
        private bool _checkingOwners;
        private long _ownerBytes = OWNER_BYTES;
        public readonly RuntimeCoherentStreamIdentity Stream;
        public readonly RuntimeTemporalHistoryBudget Budget;
        public RuntimeTemporalHistoryResult Failure { get; private set; } = RuntimeTemporalHistoryResult.Success;
        public bool IsSealed { get; private set; }
        public int FactCount => _facts;
        public int BindingCount => _bindings.Count;
        /// <summary>First irreversible loss of this cohort's proof history. Its domain owner must close the linked stream and bindings.</summary>
        public event Action<RuntimeTemporalHistoryResult> Failed;

        public RuntimeTickInputConsumptionJournal(RuntimeTickInputServerCoordinator inputs, RuntimeCoherentStreamIdentity stream, RuntimeTemporalHistoryBudget budget, RuntimeTickInputConsumptionJournalLimits limits)
        {
            _inputs = inputs ?? throw new ArgumentNullException(nameof(inputs));
            Budget = budget ?? throw new ArgumentNullException(nameof(budget));
            _limits = limits ?? throw new ArgumentNullException(nameof(limits));
            if (!stream.IsValid)
                throw new ArgumentException("An input proof journal requires its exact cohort stream.", nameof(stream));
            _ownerBytes = checked(OWNER_BYTES + limits.MaxCapturedSamples * 64L);
            if (!budget.TryReserve(_ownerBytes))
                throw new InvalidOperationException("The temporal budget cannot retain an input proof journal.");
            Stream = stream;
            inputs.UnitFinalized += OnFinalized;
            inputs.BindingRetired += OnRetired;
        }

        /// <summary>Register before the producer can admit input; prunable terminal transport caches cannot reconstruct missed facts.</summary>
        public RuntimeTemporalHistoryResult Register(RuntimeTickInputServerRegistration registration)
        {
            if (_disposed || registration == null)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (Failure != RuntimeTemporalHistoryResult.Success)
                return Failure;
            if (_checkingOwners)
                return RuntimeTemporalHistoryResult.Busy;
            if (_bindings.TryGetValue(registration.Binding, out var enrolled))
                return ReferenceEquals(enrolled.Registration, registration) ? RuntimeTemporalHistoryResult.AlreadyEnrolled : RuntimeTemporalHistoryResult.StaleBinding;
            if (registration.Binding.SessionId != Stream.SessionId)
                return RuntimeTemporalHistoryResult.StaleBinding;
            var revision = _revision;
            _checkingOwners = true;
            bool current;
            try { current = _inputs.CanAttachConsumptionJournal(registration); }
            finally { _checkingOwners = false; }
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (Failure != RuntimeTemporalHistoryResult.Success)
                return Failure;
            if (revision != _revision)
                return RuntimeTemporalHistoryResult.StaleOperation;
            if (!current)
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (IsSealed)
            {
                Fail(RuntimeTemporalHistoryResult.StaleBinding);
                return RuntimeTemporalHistoryResult.StaleBinding;
            }
            if (_bindings.Count >= _limits.MaxBindings || !Budget.TryReserve(BINDING_BYTES))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            _bindings.Add(registration.Binding, new RuntimeTickInputConsumptionJournalBinding(registration));
            _ownerBytes += BINDING_BYTES;
            _revision++;
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalHistoryResult PrepareCapture(RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, out RuntimeTickInputProofCapture capture)
        {
            capture = null;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (Failure != RuntimeTemporalHistoryResult.Success)
                return Failure;
            if (_capture != null || _checkingOwners)
                return RuntimeTemporalHistoryResult.Busy;
            if (!sample.Stream.Equals(Stream) || !boundary.IsValid || _lastSample != 0 && (sample.Sequence <= _lastSample || !SameClock(boundary, _lastBoundary) || boundary.CompletedTick < _lastBoundary.CompletedTick))
                return RuntimeTemporalHistoryResult.StaleOperation;
            if (!RegistrationsCurrent(_revision))
                return _disposed || Failure == RuntimeTemporalHistoryResult.Success ? RuntimeTemporalHistoryResult.StaleOwner : Failure;
            var bytes = checked(CAPTURE_BYTES + _bindings.Count * BINDING_BYTES + _facts * FACT_BYTES);
            if (!Budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            var pin = Budget.TryAcquireLease();
            if (pin != RuntimeTemporalHistoryResult.Success)
            {
                Budget.Release(bytes);
                return pin;
            }
            try
            {
                var proofs = new List<RuntimeTickInputConsumptionProof>(_bindings.Count);
                foreach (var binding in _bindings.Values)
                {
                    var through = binding.CoveredThrough;
                    List<RuntimeTickInputUnitConsumption> sparse = null;
                    // Facts are ordered: after an absent or ineligible successor, later facts remain sparse.
                    foreach (var pair in binding.Facts)
                    {
                        if (pair.Key <= through || !Eligible(pair.Value.Consumption, boundary))
                            continue;
                        if (through != ulong.MaxValue && pair.Key == through + 1)
                            through++;
                        else
                        {
                            sparse ??= new List<RuntimeTickInputUnitConsumption>();
                            sparse.Add(pair.Value.Consumption);
                        }
                    }
                    proofs.Add(new RuntimeTickInputConsumptionProof(binding.Registration.Binding, sample, boundary, through, sparse));
                }
                _capture = new RuntimeTickInputProofCapture(this, new RuntimeCoherentSampleInputProofSet(sample, boundary, proofs), _revision, bytes);
                capture = _capture;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Budget.ReleaseLease();
                Budget.Release(bytes);
                throw;
            }
        }

        public bool IsCurrent(RuntimeTickInputProofCapture capture)
        {
            if (_disposed || _checkingOwners || capture == null || Failure != RuntimeTemporalHistoryResult.Success || !ReferenceEquals(_capture, capture) || capture.Revision != _revision || !RegistrationsCurrent(capture.Revision))
                return false;
            return !_disposed && ReferenceEquals(_capture, capture) && capture.Revision == _revision;
        }

        public RuntimeTemporalHistoryResult MarkCaptured(RuntimeTickInputProofCapture capture, RuntimeCoherentSampleLease sample)
        {
            if (!IsCurrent(capture))
                return RuntimeTemporalHistoryResult.StaleOperation;
            if (sample == null || sample.IsReleased || !capture.Proofs.Matches(sample.Frame.Manifest))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            foreach (var proof in capture.Proofs.Proofs)
            {
                var binding = _bindings[proof.Binding];
                binding.CoveredThrough = proof.CoveredThrough;
                foreach (var fact in binding.Facts.Values)
                {
                    if (!fact.FirstIncludedSample.IsValid && proof.Covers(fact.Consumption.Unit))
                        fact.FirstIncludedSample = proof.Sample;
                }
            }
            _lastSample = capture.Proofs.Sample.Sequence;
            _lastBoundary = capture.Proofs.Boundary;
            IsSealed = true;
            _captured.Enqueue(capture.Proofs.Sample);
            if (_captured.Count > _limits.MaxCapturedSamples)
            {
                var expired = _captured.Dequeue();
                foreach (var binding in _bindings.Values)
                {
                    foreach (var key in binding.Facts.Where(pair => pair.Key <= binding.CoveredThrough && pair.Value.FirstIncludedSample.IsValid && pair.Value.FirstIncludedSample.Sequence <= expired.Sequence).Select(pair => pair.Key).ToArray())
                    {
                        binding.Facts.Remove(key);
                        _facts--;
                        Budget.Release(FACT_BYTES);
                        _ownerBytes -= FACT_BYTES;
                    }
                }
            }
            capture.Dispose();
            return RuntimeTemporalHistoryResult.Success;
        }

        public bool TryGetFirstIncluded(RuntimeTickInputUnitIdentity unit, out RuntimeCoherentSampleIdentity sample)
        {
            sample = default;
            if (_disposed || !_bindings.TryGetValue(unit.Binding, out var binding) || !binding.Facts.TryGetValue(unit.Sequence, out var fact) || !fact.FirstIncludedSample.IsValid)
                return false;
            sample = fact.FirstIncludedSample;
            return true;
        }

        public void ReleaseCapture(RuntimeTickInputProofCapture capture)
        {
            if (!ReferenceEquals(_capture, capture))
                return;
            _capture = null;
            Budget.ReleaseLease();
            Budget.Release(capture.ReservedBytes);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _inputs.UnitFinalized -= OnFinalized;
            _inputs.BindingRetired -= OnRetired;
            _capture?.Dispose();
            _bindings.Clear();
            _captured.Clear();
            _facts = 0;
            Budget.Release(_ownerBytes);
            _ownerBytes = 0;
            Failed = null;
        }

        private void OnFinalized(RuntimeTickInputServerRegistration registration, RuntimeTickInputUnitConsumption consumption)
        {
            if (_disposed || Failure != RuntimeTemporalHistoryResult.Success || !_bindings.TryGetValue(registration.Binding, out var binding) || !ReferenceEquals(binding.Registration, registration))
                return;
            if (binding.Facts.TryGetValue(consumption.Unit.Sequence, out var existing))
            {
                if (!SameFact(existing.Consumption, consumption))
                    Fail(RuntimeTemporalHistoryResult.BaselineMismatch);
                return;
            }
            if (consumption.Unit.Sequence <= binding.CoveredThrough)
                return;
            if (_facts >= _limits.MaxFacts || !Budget.TryReserve(FACT_BYTES))
            {
                Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                return;
            }
            binding.Facts.Add(consumption.Unit.Sequence, new RuntimeTickInputConsumptionJournalFact(consumption));
            _facts++;
            _ownerBytes += FACT_BYTES;
            _revision++;
        }

        private void OnRetired(RuntimeTickInputServerRegistration registration, RuntimeTickInputBindingRetirementReason reason)
        {
            if (_disposed || !_bindings.TryGetValue(registration.Binding, out var binding) || !ReferenceEquals(binding.Registration, registration))
                return;
            _bindings.Remove(registration.Binding);
            var bytes = BINDING_BYTES + FACT_BYTES * binding.Facts.Count;
            _facts -= binding.Facts.Count;
            _ownerBytes -= bytes;
            Budget.Release(bytes);
            _revision++;
            Fail(RuntimeTemporalHistoryResult.StaleBinding);
        }

        private void Fail(RuntimeTemporalHistoryResult result)
        {
            if (_disposed || Failure != RuntimeTemporalHistoryResult.Success)
                return;
            Failure = result;
            _revision++;
            if (Failed == null)
                return;
            foreach (Action<RuntimeTemporalHistoryResult> callback in Failed.GetInvocationList())
            {
                if (_disposed)
                    break;
                try { callback(result); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        private static bool Eligible(RuntimeTickInputUnitConsumption value, RuntimeCoherentSampleBoundary boundary) => value.Disposition == RuntimeTickInputUnitDisposition.Rejected || value.Assignment.IsCoveredBy(boundary);

        private bool RegistrationsCurrent(ulong revision)
        {
            if (_disposed || _checkingOwners || revision != _revision)
                return false;
            _checkingOwners = true;
            try
            {
                foreach (var binding in _bindings.Values)
                {
                    if (!RegistrationCurrent(binding.Registration) || revision != _revision)
                        return false;
                }
                return !_disposed && revision == _revision;
            }
            finally { _checkingOwners = false; }
        }

        private bool RegistrationCurrent(RuntimeTickInputServerRegistration registration)
        {
            if (_disposed || !registration.IsActive)
                return false;
            try
            {
                var current = registration.Current?.Invoke() ?? true;
                return current && !_disposed && registration.IsActive;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return false;
            }
        }

        private static bool SameClock(RuntimeCoherentSampleBoundary first, RuntimeCoherentSampleBoundary second) => first.ClockId == second.ClockId && first.ClockIncarnation == second.ClockIncarnation && first.ConfigurationVersion == second.ConfigurationVersion;
        private static bool SameFact(RuntimeTickInputUnitConsumption first, RuntimeTickInputUnitConsumption second) => first.Disposition == second.Disposition && first.RejectCode == second.RejectCode && first.Assignment.Equals(second.Assignment);
    }
}
