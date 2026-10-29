using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using UnityEngine;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeCoherentSampleReceiveCode : byte { Staged, Decoded, Duplicate, MissingBase, MissingDependencies, BudgetExceeded, LeaseLimitExceeded, InvalidSample, StaleOwner, StaleStream, Conflict, Expired, Busy, RecoveryRequired }

    public readonly struct RuntimeCoherentSampleReceiveResult
    {
        public readonly RuntimeCoherentSampleReceiveCode Code;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string Detail;
        public RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode code, RuntimeCoherentSampleIdentity sample = default, string detail = "") { Code = code; Sample = sample; Detail = detail; }
    }

    /// <summary>One bounded transport/confirmed admission. Buffers and decoded pins have independent ownership.</summary>
    public class RuntimeCoherentSampleReceivedEntry : IDisposable
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private long _charge;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly double FirstSeen;
        public RuntimeCoherentSampleAssemblyLease Assembly;
        public RuntimeCoherentSampleLease Values;
        public RuntimeCoherentSampleInputProofSet Inputs;
        public bool Accepted;
        public double RetryAt;
        public RuntimeCoherentSampleReceiveCode LastFailure;

        public RuntimeCoherentSampleReceivedEntry(RuntimeTemporalHistoryBudget budget, RuntimeCoherentSampleAssemblyLease assembly, double firstSeen, long charge)
        {
            _budget = budget; _charge = charge; Assembly = assembly; FirstSeen = firstSeen; Sample = assembly.Sample; ManifestHash = assembly.ManifestHash; RetryAt = firstSeen;
        }

        public bool ReserveProofs(RuntimeCoherentSampleInputProofSet inputs)
        {
            if (!_budget.TryReserve(inputs.EstimatedBytes))
                return false;
            _charge += inputs.EstimatedBytes;
            Inputs = inputs;
            return true;
        }

        public void Dispose()
        {
            Assembly?.Dispose(); Assembly = null;
            Values?.Dispose(); Values = null;
            Inputs = null;
            _budget.Release(_charge); _charge = 0;
        }
    }

    /// <summary>One scene subscription. Decoding accepts a confirmed root; only a successful common K1 publication attests application.</summary>
    public class RuntimeCoherentSampleReceiver : IDisposable
    {
        public const long OWNER_BYTES = 768;
        public const long ENTRY_BYTES = 512;
        private readonly RuntimeCoherentSampleCache _cache;
        private readonly RuntimeCoherentSampleCodec _codec;
        private readonly RuntimeCoherentSampleAssembler _assembler;
        private readonly RuntimeCoherentSampleAssemblyLimits _limits;
        private readonly RuntimeCoherentSampleRecoveryLimits _recoveryLimits;
        private readonly long _maintenanceBytes;
        private readonly Dictionary<ulong, RuntimeCoherentSampleReceivedEntry> _entries = new();
        private readonly List<RuntimeTickInputOutbox> _inputs = new();
        private readonly Func<RuntimeCoherentSampleManifest, RuntimeTemporalHistoryResult> _validateDecodeDependencies;
        private Func<bool> _protocolOwner;
        private Action _beforeRetired;
        private RuntimeCoherentSampleReceivedEntry _latest;
        private RuntimeCoherentSampleInputProofSet _appliedInputs;
        private bool _busy;
        private bool _checkingOwner;
        private bool _reserved;
        private double _lastTime;
        private ulong _lastRetrySequence;
        private ulong _highestSeenSequence;
        private ulong _lastRecoveryRequestId;
        private ulong _recoveryTriggerSequence;
        private ulong _lastAcceptedAbsoluteSequence;
        private bool _recoveryBarrierReceived;
        private ulong _recoveryBarrierFloor;
        private double _recoveryStartedAt;
        private double _lastRecoverySentAt;
        private int _recoverySends;
        private bool _recovering;
        private RuntimeCoherentSampleRecoveryReason _recoveryReason;
        private bool _hasDeferredRetirement;
        private ulong _deferredFloor;
        private ulong _deferredRequestId;
        private long _appliedProofBytes;
        public readonly RuntimeCoherentTemporalBinding Binding;
        public readonly IReadOnlyList<RuntimeTickInputOutbox> Inputs;
        public RuntimeCoherentStreamIdentity Stream => Binding.Stream;
        public RuntimeCoherentSampleProfile Profile => Binding.Profile;
        public bool IsDisposed { get; private set; }
        public bool HasAdmittedSamples { get; private set; }
        public bool NeedsReconciliation { get; private set; }
        public RuntimeCoherentSampleIdentity AppliedSample { get; private set; }
        public RuntimeCoherentSampleBoundary AppliedBoundary { get; private set; }
        public RuntimeTemporalHeadStamp AppliedHead { get; private set; }
        public RuntimeCoherentSampleReceiveResult LastReceive { get; private set; }
        public int RetainedCount => _entries.Count;
        public ulong RetiredThrough { get; private set; }
        public bool IsRecovering => _recovering;
        public RuntimeCoherentSampleRetirementReason RetirementReason { get; private set; }
        public event Action<RuntimeCoherentDecodedProof> DecodedProof;
        public event Action<RuntimeCoherentAppliedProof> AppliedProof;
        public event Action ReconciliationRequested;
        public event Action Retired;
        public event Action<RuntimeCoherentSampleRecoveryRequest> RecoveryRequested;

        /// <summary>Binding belongs to this receiver; State, cache and outboxes remain domain/coordinator owned. Dependency callbacks must validate exact historical versions.</summary>
        public RuntimeCoherentSampleReceiver(RuntimeCoherentTemporalBinding binding, RuntimeCoherentSampleCache cache, RuntimeCoherentSampleProfileRegistry profiles, RuntimeCoherentSampleAssemblyLimits assemblyLimits, RuntimeCoherentSampleRecoveryLimits recoveryLimits, Func<RuntimeCoherentSampleManifest, RuntimeTemporalHistoryResult> validateDecodeDependencies)
        {
            Binding = binding ?? throw new ArgumentNullException(nameof(binding));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _validateDecodeDependencies = validateDecodeDependencies ?? throw new ArgumentNullException(nameof(validateDecodeDependencies));
            if (binding.IsDisposed || cache.IsDisposed || !cache.Stream.Equals(binding.Stream) || cache.Profile.ProfileHash != binding.Profile.ProfileHash || !ReferenceEquals(cache.Codecs, binding.State.Codecs) || !ReferenceEquals(cache.Budget, binding.State.Budget) || !assemblyLimits.IsValid || !recoveryLimits.IsValid)
                throw new ArgumentException("A receiver requires its exact temporal cohort, schema, cache and bounded assembler policy.");
            _limits = assemblyLimits;
            _recoveryLimits = recoveryLimits;
            _maintenanceBytes = checked(256L + assemblyLimits.MaxTrackedSamples * 96L);
            Inputs = _inputs.AsReadOnly();
            _codec = new RuntimeCoherentSampleCodec(cache.Codecs, profiles, cache);
            if (!cache.Budget.TryReserve(OWNER_BYTES + _maintenanceBytes))
                throw new InvalidOperationException("The temporal budget cannot retain this receiver owner.");
            try { _assembler = new RuntimeCoherentSampleAssembler(Stream, cache.Budget, assemblyLimits); _reserved = true; }
            catch { cache.Budget.Release(OWNER_BYTES + _maintenanceBytes); throw; }
        }

        public bool RegisterInput(RuntimeTickInputOutbox outbox)
        {
            if (IsDisposed || _busy || _protocolOwner != null || HasAdmittedSamples || outbox == null || !outbox.IsActive || outbox.Binding.SessionId != Stream.SessionId || _inputs.Count >= RuntimeCoherentSampleInputProofCodec.MAX_BINDINGS || _inputs.Any(value => value.Binding.Equals(outbox.Binding)))
                return false;
            if (!_cache.Budget.TryReserve(64))
                return false;
            _inputs.Add(outbox);
            outbox.ReceiptReceived += OnReceipt;
            outbox.Retired += OnInputRetired;
            return true;
        }

        public bool BindProtocolOwner(Func<bool> isCurrent, Action beforeRetired = null)
        {
            if (IsDisposed || _busy || _protocolOwner != null || HasAdmittedSamples || isCurrent == null)
                return false;
            _protocolOwner = isCurrent;
            _beforeRetired = beforeRetired;
            return true;
        }

        public RuntimeCoherentSampleReceiveResult Receive(RuntimeCoherentSampleFragment fragment, double now)
        {
            if (!Current())
                return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, fragment?.Sample ?? default);
            if (_busy)
                return Result(RuntimeCoherentSampleReceiveCode.Busy, fragment?.Sample ?? default);
            if (fragment == null)
                return Result(RuntimeCoherentSampleReceiveCode.InvalidSample, default);
            ObserveTime(now);
            if (ExpireRecovery(now))
                return Result(RuntimeCoherentSampleReceiveCode.RecoveryRequired, fragment.Sample, "The original recovery lifetime has expired.");
            if (!fragment.Sample.Stream.Equals(Stream) || fragment.Sample.Sequence <= RetiredThrough)
                return Result(RuntimeCoherentSampleReceiveCode.StaleStream, fragment.Sample);
            _highestSeenSequence = Math.Max(_highestSeenSequence, fragment.Sample.Sequence);
            _busy = true;
            try
            {
                if (_assembler.Expire(now) != 0)
                    RequestRecovery(RuntimeCoherentSampleRecoveryReason.AssemblyExpired, now);
                var code = _assembler.Receive(fragment, now, out var completed);
                if (code == RuntimeCoherentSampleAssemblyResult.Duplicate && _entries.TryGetValue(fragment.Sample.Sequence, out var previous) && previous.Accepted)
                {
                    NotifyDecoded(previous);
                    return Result(RuntimeCoherentSampleReceiveCode.Duplicate, fragment.Sample);
                }
                if (code == RuntimeCoherentSampleAssemblyResult.Conflict)
                {
                    var conflict = Result(RuntimeCoherentSampleReceiveCode.Conflict, fragment.Sample);
                    Retire(RuntimeCoherentSampleRetirementReason.ContentConflict);
                    return conflict;
                }
                if (code == RuntimeCoherentSampleAssemblyResult.BudgetExceeded || code == RuntimeCoherentSampleAssemblyResult.LeaseLimitExceeded)
                    RequestRecovery(RuntimeCoherentSampleRecoveryReason.WindowExceeded, now);
                if (code != RuntimeCoherentSampleAssemblyResult.Complete)
                    return Result(MapAssembly(code), fragment.Sample);
                if (_entries.Count >= _limits.MaxTrackedSamples || _entries.Values.Count(value => !value.Accepted) >= _limits.MaxPendingSamples || !_cache.Budget.TryReserve(ENTRY_BYTES))
                {
                    completed.Dispose();
                    RequestRecovery(RuntimeCoherentSampleRecoveryReason.WindowExceeded, now);
                    return Result(RuntimeCoherentSampleReceiveCode.BudgetExceeded, fragment.Sample);
                }
                var entry = new RuntimeCoherentSampleReceivedEntry(_cache.Budget, completed, completed.FirstSeen, ENTRY_BYTES);
                _entries.Add(entry.Sample.Sequence, entry);
                HasAdmittedSamples = true;
                return ProcessAttempt(entry, now);
            }
            finally { CompleteOperation(now); }
        }

        /// <summary>Explicit dependency/baseline retry; original first-seen deadline never moves. No automatic keyframe/reset policy is hidden here.</summary>
        public int RetryPending(double now)
        {
            if (_busy)
                return 0;
            if (!Current())
            {
                Retire(RuntimeCoherentSampleRetirementReason.OwnerRetired);
                return 0;
            }
            ObserveTime(now);
            if (ExpireRecovery(now))
                return 0;
            _busy = true;
            var accepted = 0;
            try
            {
                if (_assembler.Expire(now) != 0)
                    RequestRecovery(RuntimeCoherentSampleRecoveryReason.AssemblyExpired, now);
                var pending = _entries.Values.Where(value => !value.Accepted).OrderBy(value => value.Sample.Sequence).ToArray();
                foreach (var entry in pending)
                {
                    if (!Current())
                        break;
                    if (now - entry.FirstSeen >= _limits.TimeoutSeconds)
                    {
                        var reason = entry.LastFailure == RuntimeCoherentSampleReceiveCode.MissingDependencies ? RuntimeCoherentSampleRecoveryReason.DependenciesExpired : RuntimeCoherentSampleRecoveryReason.NoProgress;
                        Remove(entry); Result(RuntimeCoherentSampleReceiveCode.Expired, entry.Sample);
                        RequestRecovery(reason, now);
                        continue;
                    }
                }
                var retried = 0;
                foreach (var entry in pending.OrderBy(value => value.Sample.Sequence <= _lastRetrySequence).ThenBy(value => value.Sample.Sequence))
                {
                    if (!Current() || retried >= _recoveryLimits.MaxRetriesPerMaintenance)
                        break;
                    if (!_entries.TryGetValue(entry.Sample.Sequence, out var current) || !ReferenceEquals(current, entry) || now < entry.RetryAt)
                        continue;
                    _lastRetrySequence = entry.Sample.Sequence;
                    retried++;
                    if (ProcessAttempt(entry, now).Code == RuntimeCoherentSampleReceiveCode.Decoded)
                        accepted++;
                }
                return accepted;
            }
            finally { CompleteOperation(now); }
        }

        /// <summary>The server promises no admissible successor depends on a base at or below this floor. A live replay anchor remains independently pinned.</summary>
        public bool ReceiveRetirement(RuntimeCoherentSampleRetirement retirement, double now)
        {
            if (!Current() || !retirement.IsValid || !retirement.Stream.Equals(Stream) || retirement.RequestId > _lastRecoveryRequestId)
                return false;
            ObserveTime(now);
            if (ExpireRecovery(now))
                return false;
            if (_busy)
            {
                _hasDeferredRetirement = true;
                _deferredFloor = Math.Max(_deferredFloor, retirement.RetiredThrough);
                _deferredRequestId = Math.Max(_deferredRequestId, retirement.RequestId);
                return true;
            }
            ApplyRetirement(retirement.RetiredThrough, retirement.RequestId);
            return true;
        }

        /// <summary>The domain explicitly reports an expected sample making no progress. Idle cadence is never inferred by CMS.</summary>
        public bool RequestFreshSample(double now)
        {
            if (!Current() || _busy || double.IsNaN(now) || double.IsInfinity(now) || now < _lastTime)
                return false;
            ObserveTime(now);
            if (ExpireRecovery(now))
                return false;
            _busy = true;
            try
            {
                RequestRecovery(RuntimeCoherentSampleRecoveryReason.NoProgress, now);
                return _recovering;
            }
            finally { CompleteOperation(now); }
        }

        /// <summary>Synchronous replay only. Native jobs/readiness are completed before this operation; domain callbacks never resend inputs or publish effects.</summary>
        public RuntimeTemporalHistoryResult TryApplyLatest(ulong targetBoundary, Func<RuntimeTemporalWorkspace, RuntimeCoherentSampleInputProofSet, RuntimeTemporalHistoryResult> replay, Func<RuntimeTemporalHistoryResult> completeParticipants = null, Func<RuntimeCoherentSampleManifest, RuntimeTemporalHistoryResult> validateApplyDependencies = null)
        {
            if (!Current())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_busy)
                return RuntimeTemporalHistoryResult.Busy;
            if (_latest == null || !_latest.Accepted)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (!Binding.State.Confirmed.Equals(Binding.AcceptedConfirmed))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            if (replay == null)
                throw new ArgumentNullException(nameof(replay));
            if (targetBoundary < _latest.Values.Frame.Manifest.Boundary.CompletedTick)
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            _busy = true;
            var releases = new List<RuntimeTickInputAppliedRelease>(_inputs.Count);
            long appliedProofReservation = 0;
            try
            {
                var entry = _latest;
                var anchor = Binding.AcceptedConfirmed;
                var manifest = entry.Values.Frame.Manifest;
                if (validateApplyDependencies == null && manifest.Dependencies.Any(value => value.Stage != RuntimeCoherentDependencyStage.Decode))
                    return RuntimeTemporalHistoryResult.HistoryUnavailable;
                if (validateApplyDependencies != null)
                {
                    var dependencyResult = validateApplyDependencies(manifest);
                    var dependencyFence = ApplicationCurrent(entry, anchor);
                    if (dependencyFence != RuntimeTemporalHistoryResult.Success)
                        return dependencyFence;
                    if (dependencyResult != RuntimeTemporalHistoryResult.Success)
                        return dependencyResult;
                }
                var result = PrepareInputs(entry.Inputs, releases);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ReferenceEquals(_appliedInputs, entry.Inputs))
                {
                    appliedProofReservation = entry.Inputs.EstimatedBytes;
                    if (!_cache.Budget.TryReserve(appliedProofReservation))
                    {
                        appliedProofReservation = 0;
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    }
                }
                result = ApplicationCurrent(entry, anchor);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                result = Binding.State.BeginPrediction(anchor, targetBoundary, out var workspace);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                using (workspace)
                {
                    result = replay(workspace, entry.Inputs);
                    var replayFence = ApplicationCurrent(entry, anchor);
                    if (replayFence != RuntimeTemporalHistoryResult.Success)
                        return replayFence;
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    result = workspace.Seal(out var candidate);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    using (candidate)
                    {
                        result = Binding.State.PreparePublication(candidate, entry.Values.Frame.ReferenceMap.Context, out var publication);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        using (publication)
                        {
                            result = publication.Commit(() =>
                            {
                                var participantFence = ApplicationCurrent(entry, anchor);
                                if (participantFence != RuntimeTemporalHistoryResult.Success)
                                    return participantFence;
                                var completed = completeParticipants?.Invoke() ?? RuntimeTemporalHistoryResult.Success;
                                participantFence = ApplicationCurrent(entry, anchor);
                                if (participantFence != RuntimeTemporalHistoryResult.Success)
                                    return participantFence;
                                if (completed != RuntimeTemporalHistoryResult.Success)
                                    return completed;
                                return releases.All(value => value.Validate()) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleBinding;
                            }, head =>
                            {
                                if (ApplicationCurrent(entry, anchor) != RuntimeTemporalHistoryResult.Success || !head.Anchor.Equals(anchor))
                                    return;
                                foreach (var release in releases)
                                {
                                    release.Commit();
                                }
                                AppliedSample = manifest.Sample; AppliedBoundary = manifest.Boundary; AppliedHead = head;
                                if (!ReferenceEquals(_appliedInputs, entry.Inputs))
                                {
                                    _cache.Budget.Release(_appliedProofBytes);
                                    _appliedProofBytes = appliedProofReservation;
                                    appliedProofReservation = 0;
                                }
                                _appliedInputs = entry.Inputs;
                                NeedsReconciliation = false;
                            });
                        }
                    }
                }
                if (result == RuntimeTemporalHistoryResult.Success && Current() && AppliedSample.Equals(manifest.Sample))
                    Notify(AppliedProof, new RuntimeCoherentAppliedProof(manifest.Sample, manifest.ManifestHash));
                return result;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return Binding.State.Status == RuntimeTemporalStateStatus.RecoveryFailed ? RuntimeTemporalHistoryResult.RecoveryFailed : RuntimeTemporalHistoryResult.InstallFailed;
            }
            finally
            {
                foreach (var release in releases)
                {
                    release.Dispose();
                }
                if (appliedProofReservation != 0)
                    _cache.Budget.Release(appliedProofReservation);
                CompleteOperation(_lastTime);
            }
        }

        public void Dispose() => Retire(RuntimeCoherentSampleRetirementReason.OwnerRetired);

        public void Retire(RuntimeCoherentSampleRetirementReason reason)
        {
            if (IsDisposed)
                return;
            if (!Enum.IsDefined(typeof(RuntimeCoherentSampleRetirementReason), reason))
                throw new ArgumentOutOfRangeException(nameof(reason));
            IsDisposed = true;
            RetirementReason = reason;
            _recovering = false;
            _hasDeferredRetirement = false;
            foreach (var outbox in _inputs)
            {
                outbox.ReceiptReceived -= OnReceipt;
                outbox.Retired -= OnInputRetired;
            }
            _cache.Budget.Release(_inputs.Count * 64L);
            foreach (var entry in _entries.Values)
            {
                entry.Dispose();
            }
            if (_latest != null && !_entries.TryGetValue(_latest.Sample.Sequence, out var indexed))
                _latest.Dispose();
            _entries.Clear(); _latest = null; _appliedInputs = null;
            _cache.Budget.Release(_appliedProofBytes); _appliedProofBytes = 0;
            _assembler.Dispose(); Binding.Dispose();
            if (_reserved)
            {
                _cache.Budget.Release(OWNER_BYTES + _maintenanceBytes); _reserved = false;
            }
            var beforeRetired = _beforeRetired;
            _beforeRetired = null;
            try { beforeRetired?.Invoke(); }
            catch (Exception error) { Debug.LogException(error); }
            NotifyRetired(Retired);
            DecodedProof = null; AppliedProof = null; ReconciliationRequested = null; Retired = null; RecoveryRequested = null;
        }

        private RuntimeCoherentSampleReceiveResult ProcessAttempt(RuntimeCoherentSampleReceivedEntry entry, double now)
        {
            entry.RetryAt = now + _recoveryLimits.RetryIntervalSeconds;
            var result = Process(entry);
            entry.LastFailure = result.Code;
            if (result.Code == RuntimeCoherentSampleReceiveCode.MissingBase)
                RequestRecovery(RuntimeCoherentSampleRecoveryReason.MissingBase, now);
            else if (result.Code is RuntimeCoherentSampleReceiveCode.BudgetExceeded or RuntimeCoherentSampleReceiveCode.LeaseLimitExceeded)
                RequestRecovery(RuntimeCoherentSampleRecoveryReason.WindowExceeded, now);
            return result;
        }

        private RuntimeCoherentSampleReceiveResult Process(RuntimeCoherentSampleReceivedEntry entry)
        {
            if (!Current())
                return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, entry.Sample);
            RuntimeCoherentSampleLease baseline = null;
            long staging = 0;
            try
            {
                if (entry.Values == null)
                {
                    staging = checked(4096L + entry.Assembly.EncodedBytes * 64L);
                    if (!_cache.Budget.TryReserve(staging))
                    {
                        staging = 0;
                        return Result(RuntimeCoherentSampleReceiveCode.BudgetExceeded, entry.Sample);
                    }
                    var opened = _codec.TryOpenRead(entry.Assembly, out var read);
                    if (opened == RuntimeTemporalHistoryResult.BaselineMismatch)
                        return Reject(entry, RuntimeCoherentSampleReceiveCode.Conflict);
                    if (opened != RuntimeTemporalHistoryResult.Success)
                        return Result(MapHistory(opened), entry.Sample);
                    using var readScope = read;
                    var header = read.Header;
                    if (header.SampleBase.Encoding == RuntimeCoherentSampleEncoding.Delta)
                    {
                        if (header.SampleBase.Sample.Sequence <= RetiredThrough)
                            return Reject(entry, RuntimeCoherentSampleReceiveCode.InvalidSample, "A successor cannot depend on a retired canonical base.");
                        if (_entries.TryGetValue(header.SampleBase.Sample.Sequence, out var owned) && owned.Accepted && owned.ManifestHash == header.SampleBase.ManifestHash)
                        {
                            var pin = owned.Values.TryRetain(out baseline);
                            if (pin != RuntimeTemporalHistoryResult.Success)
                                return Result(MapHistory(pin), entry.Sample);
                        }
                        else
                            return Result(RuntimeCoherentSampleReceiveCode.MissingBase, entry.Sample);
                    }
                    var prepared = read.TryPrepare(baseline);
                    if (prepared == RuntimeTemporalHistoryResult.BaselineMismatch)
                        return Reject(entry, RuntimeCoherentSampleReceiveCode.InvalidSample);
                    if (prepared != RuntimeTemporalHistoryResult.Success)
                        return Result(MapHistory(prepared), entry.Sample);
                    var manifest = read.Manifest;
                    var inputs = read.InputProofs;
                    if (inputs == null || !inputs.Matches(manifest))
                        return Reject(entry, RuntimeCoherentSampleReceiveCode.InvalidSample);
                    var validation = ValidateInputs(inputs);
                    if (validation != RuntimeTemporalHistoryResult.Success)
                        return validation == RuntimeTemporalHistoryResult.Busy ? Result(RuntimeCoherentSampleReceiveCode.Busy, entry.Sample) : Reject(entry, MapHistory(validation));
                    var dependency = _validateDecodeDependencies(manifest);
                    if (!Current())
                        return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, entry.Sample);
                    if (dependency != RuntimeTemporalHistoryResult.Success)
                        return Result(MapHistory(dependency), entry.Sample);
                    var epochs = new RuntimeCoherentStoreEpoch[Binding.State.StoreCount];
                    for (var i = 0; i < epochs.Length; i++)
                    {
                        var selection = Binding.State.StoreAt(i);
                        epochs[i] = new RuntimeCoherentStoreEpoch(new NetStoreRef(selection.Store.Id, selection.StoreGeneration), selection.Epoch);
                    }
                    var references = new RuntimeCoherentSampleReferenceMap(epochs, manifest.Objects, manifest.Dependencies);
                    var decoded = read.Decode(references, out var values);
                    if (!Current() || !_entries.TryGetValue(entry.Sample.Sequence, out var current) || !ReferenceEquals(current, entry))
                    {
                        values?.Dispose();
                        return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, entry.Sample);
                    }
                    if (decoded != RuntimeTemporalHistoryResult.Success)
                        return Result(MapHistory(decoded), entry.Sample);
                    if (!entry.ReserveProofs(inputs))
                    {
                        values.Dispose();
                        return Result(RuntimeCoherentSampleReceiveCode.BudgetExceeded, entry.Sample);
                    }
                    entry.Values = values;
                    entry.Assembly.Dispose(); entry.Assembly = null;
                }
                var pendingProofs = ValidateInputs(entry.Inputs);
                if (pendingProofs != RuntimeTemporalHistoryResult.Success)
                    return pendingProofs == RuntimeTemporalHistoryResult.Busy ? Result(RuntimeCoherentSampleReceiveCode.Busy, entry.Sample) : Reject(entry, MapHistory(pendingProofs));
                var dependencyResult = _validateDecodeDependencies(entry.Values.Frame.Manifest);
                if (!Current())
                    return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, entry.Sample);
                if (dependencyResult != RuntimeTemporalHistoryResult.Success)
                    return Result(MapHistory(dependencyResult), entry.Sample);
                RuntimeTemporalHistoryResult ValidateFinalCommit()
                {
                    if (!Current())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    var dependency = _validateDecodeDependencies(entry.Values.Frame.Manifest);
                    if (!Current())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (dependency != RuntimeTemporalHistoryResult.Success)
                        return dependency;
                    return ValidateInputs(entry.Inputs);
                }
                var committed = Binding.TryCommitConfirmed(entry.Values, out _, CurrentResult, ValidateFinalCommit);
                if (!Current())
                    return Result(RuntimeCoherentSampleReceiveCode.StaleOwner, entry.Sample);
                if (committed != RuntimeTemporalHistoryResult.Success)
                    return Result(MapHistory(committed), entry.Sample);
                entry.Accepted = true;
                if (Binding.AcceptedSample.Equals(entry.Sample))
                {
                    var previous = _latest;
                    _latest = entry;
                    if (previous != null && !ReferenceEquals(previous, entry) && !_entries.ContainsKey(previous.Sample.Sequence))
                        previous.Dispose();
                    NeedsReconciliation = true;
                }
                if (entry.Values.Frame.Manifest.Base.Encoding == RuntimeCoherentSampleEncoding.Absolute)
                    _lastAcceptedAbsoluteSequence = Math.Max(_lastAcceptedAbsoluteSequence, entry.Sample.Sequence);
                CompleteRecoveryIfReady();
                NotifyDecoded(entry);
                if (Current() && NeedsReconciliation)
                    Notify(ReconciliationRequested);
                return Result(RuntimeCoherentSampleReceiveCode.Decoded, entry.Sample);
            }
            catch (Exception error) when (error is FormatException || error is ArgumentException || error is InvalidOperationException || error is KeyNotFoundException || error is OverflowException)
            {
                return Reject(entry, RuntimeCoherentSampleReceiveCode.InvalidSample, error.Message);
            }
            finally
            {
                baseline?.Dispose();
                if (staging != 0)
                    _cache.Budget.Release(staging);
            }
        }

        private RuntimeTemporalHistoryResult ValidateInputs(RuntimeCoherentSampleInputProofSet inputs)
        {
            var releases = new List<RuntimeTickInputAppliedRelease>(_inputs.Count);
            try { return PrepareInputs(inputs, releases); }
            finally
            {
                foreach (var release in releases)
                {
                    release.Dispose();
                }
            }
        }

        private RuntimeTemporalHistoryResult PrepareInputs(RuntimeCoherentSampleInputProofSet inputs, List<RuntimeTickInputAppliedRelease> releases)
        {
            if (inputs.Proofs.Count != _inputs.Count)
                return RuntimeTemporalHistoryResult.SchemaMismatch;
            foreach (var outbox in _inputs)
            {
                if (!inputs.TryGet(outbox.Binding, out var proof))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                var result = outbox.TryPrepareApplied(proof, out var release);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                releases.Add(release);
            }
            return CurrentResult();
        }

        private void OnReceipt(RuntimeTickInputReceiptEnvelope receipt)
        {
            if (!Current() || receipt.Receipt.Accepted || _appliedInputs != null && _appliedInputs.TryGet(receipt.Unit.Binding, out var proof) && proof.Covers(receipt.Unit))
                return;
            NeedsReconciliation = true;
            Notify(ReconciliationRequested);
        }

        private void OnInputRetired() => Dispose();

        private void ObserveTime(double now)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || now < _lastTime)
                throw new ArgumentOutOfRangeException(nameof(now), "Coherent recovery requires a finite monotonic owner clock.");
            _lastTime = now;
        }

        private void RequestRecovery(RuntimeCoherentSampleRecoveryReason reason, double now)
        {
            if (IsDisposed || _recovering)
                return;
            if (_lastRecoveryRequestId == ulong.MaxValue)
            {
                Retire(RuntimeCoherentSampleRetirementReason.WindowExceeded);
                return;
            }
            _lastRecoveryRequestId++;
            _recovering = true;
            _recoveryReason = reason;
            _recoveryStartedAt = now;
            _lastRecoverySentAt = double.NegativeInfinity;
            _recoverySends = 0;
            _recoveryTriggerSequence = _highestSeenSequence;
            _recoveryBarrierReceived = false;
            _recoveryBarrierFloor = 0;
        }

        private void CompleteOperation(double now)
        {
            _busy = false;
            if (IsDisposed)
                return;
            now = Math.Max(now, _lastTime);
            if (ExpireRecovery(now))
                return;
            if (_hasDeferredRetirement)
            {
                var floor = _deferredFloor;
                var request = _deferredRequestId;
                _hasDeferredRetirement = false;
                _deferredFloor = 0;
                _deferredRequestId = 0;
                if (Current())
                    ApplyRetirement(floor, request);
            }
            if (!_recovering || !Current())
                return;
            if (ExpireRecovery(now))
                return;
            if (now - _lastRecoverySentAt < _recoveryLimits.RetryIntervalSeconds)
                return;
            _recoverySends++;
            _lastRecoverySentAt = now;
            Notify(RecoveryRequested, new RuntimeCoherentSampleRecoveryRequest(Stream, _lastRecoveryRequestId, _recoveryReason));
        }

        private bool ExpireRecovery(double now)
        {
            if (!_recovering || now - _recoveryStartedAt < _recoveryLimits.TimeoutSeconds && (_recoverySends < _recoveryLimits.MaxRequests || now - _lastRecoverySentAt < _recoveryLimits.RetryIntervalSeconds))
                return false;
            Retire(RuntimeCoherentSampleRetirementReason.WindowExceeded);
            return true;
        }

        private void ApplyRetirement(ulong floor, ulong requestId)
        {
            if (_recovering && requestId == _lastRecoveryRequestId)
            {
                _recoveryBarrierReceived = true;
                _recoveryBarrierFloor = Math.Max(_recoveryBarrierFloor, floor);
            }
            if (floor > RetiredThrough)
            {
                RetiredThrough = floor;
                _assembler.RetireThrough(floor);
                _cache.RetireThrough(floor);
                foreach (var entry in _entries.Values.Where(value => value.Sample.Sequence <= floor).ToArray())
                {
                    _entries.Remove(entry.Sample.Sequence);
                    if (!ReferenceEquals(entry, _latest))
                        entry.Dispose();
                }
            }
            CompleteRecoveryIfReady();
        }

        private void CompleteRecoveryIfReady()
        {
            if (_recovering && _recoveryBarrierReceived && _lastAcceptedAbsoluteSequence > Math.Max(_recoveryTriggerSequence, Math.Max(_recoveryBarrierFloor, RetiredThrough)))
                _recovering = false;
        }

        private RuntimeTemporalHistoryResult ApplicationCurrent(RuntimeCoherentSampleReceivedEntry entry, RuntimeTemporalConfirmedHandle anchor)
        {
            if (!Current())
                return RuntimeTemporalHistoryResult.StaleOwner;
            return ReferenceEquals(_latest, entry) && Binding.AcceptedSample.Equals(entry.Sample) && Binding.AcceptedConfirmed.Equals(anchor) && Binding.State.Confirmed.Equals(anchor) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BaselineMismatch;
        }

        private RuntimeTemporalHistoryResult CurrentResult() => Current() ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOwner;
        private bool Current()
        {
            if (_checkingOwner || IsDisposed || Binding.IsDisposed || Binding.State.IsDisposed || _cache.IsDisposed || _inputs.Any(value => !value.IsActive))
                return false;
            _checkingOwner = true;
            try
            {
                var protocolCurrent = _protocolOwner?.Invoke() ?? true;
                return protocolCurrent && !IsDisposed && !Binding.IsDisposed && !Binding.State.IsDisposed && !_cache.IsDisposed && _inputs.All(value => value.IsActive);
            }
            catch (Exception error) { Debug.LogException(error); return false; }
            finally { _checkingOwner = false; }
        }
        private RuntimeCoherentSampleReceiveResult Result(RuntimeCoherentSampleReceiveCode code, RuntimeCoherentSampleIdentity sample, string detail = "") { LastReceive = new RuntimeCoherentSampleReceiveResult(code, sample, detail); return LastReceive; }
        private RuntimeCoherentSampleReceiveResult Reject(RuntimeCoherentSampleReceivedEntry entry, RuntimeCoherentSampleReceiveCode code, string detail = "")
        {
            Remove(entry);
            var result = Result(code, entry.Sample, detail);
            if (code is RuntimeCoherentSampleReceiveCode.Conflict or RuntimeCoherentSampleReceiveCode.InvalidSample)
                Retire(RuntimeCoherentSampleRetirementReason.ContentConflict);
            return result;
        }
        private void Remove(RuntimeCoherentSampleReceivedEntry entry) { _entries.Remove(entry.Sample.Sequence); entry.Dispose(); }
        private void NotifyDecoded(RuntimeCoherentSampleReceivedEntry entry) { if (Current()) Notify(DecodedProof, new RuntimeCoherentDecodedProof(entry.Sample, entry.ManifestHash)); }
        private void Notify<T>(Action<T> notification, T value)
        {
            if (notification == null)
                return;
            foreach (Action<T> callback in notification.GetInvocationList())
            {
                if (!Current())
                    break;
                try { callback(value); } catch (Exception error) { Debug.LogException(error); }
            }
        }

        private void Notify(Action notification)
        {
            if (notification == null)
                return;
            foreach (Action callback in notification.GetInvocationList())
            {
                if (!Current())
                    break;
                try { callback(); } catch (Exception error) { Debug.LogException(error); }
            }
        }

        private static void NotifyRetired(Action notification)
        {
            if (notification == null)
                return;
            foreach (Action callback in notification.GetInvocationList())
            {
                try { callback(); } catch (Exception error) { Debug.LogException(error); }
            }
        }

        private static RuntimeCoherentSampleReceiveCode MapHistory(RuntimeTemporalHistoryResult value) => value switch
        {
            RuntimeTemporalHistoryResult.Success => RuntimeCoherentSampleReceiveCode.Decoded,
            RuntimeTemporalHistoryResult.BudgetExceeded => RuntimeCoherentSampleReceiveCode.BudgetExceeded,
            RuntimeTemporalHistoryResult.LeaseLimitExceeded => RuntimeCoherentSampleReceiveCode.LeaseLimitExceeded,
            RuntimeTemporalHistoryResult.HistoryUnavailable => RuntimeCoherentSampleReceiveCode.MissingDependencies,
            RuntimeTemporalHistoryResult.Busy => RuntimeCoherentSampleReceiveCode.Busy,
            RuntimeTemporalHistoryResult.RecoveryFailed => RuntimeCoherentSampleReceiveCode.RecoveryRequired,
            RuntimeTemporalHistoryResult.StaleOwner => RuntimeCoherentSampleReceiveCode.StaleOwner,
            RuntimeTemporalHistoryResult.StaleBinding => RuntimeCoherentSampleReceiveCode.StaleStream,
            _ => RuntimeCoherentSampleReceiveCode.InvalidSample,
        };

        private static RuntimeCoherentSampleReceiveCode MapAssembly(RuntimeCoherentSampleAssemblyResult value) => value switch
        {
            RuntimeCoherentSampleAssemblyResult.Staged => RuntimeCoherentSampleReceiveCode.Staged,
            RuntimeCoherentSampleAssemblyResult.Duplicate => RuntimeCoherentSampleReceiveCode.Duplicate,
            RuntimeCoherentSampleAssemblyResult.Expired => RuntimeCoherentSampleReceiveCode.Expired,
            RuntimeCoherentSampleAssemblyResult.Conflict => RuntimeCoherentSampleReceiveCode.Conflict,
            RuntimeCoherentSampleAssemblyResult.BudgetExceeded => RuntimeCoherentSampleReceiveCode.BudgetExceeded,
            RuntimeCoherentSampleAssemblyResult.LeaseLimitExceeded => RuntimeCoherentSampleReceiveCode.LeaseLimitExceeded,
            _ => RuntimeCoherentSampleReceiveCode.StaleStream,
        };
    }
}
