using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using UnityEngine;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeCoherentSampleRetirementReason : byte { OwnerRetired = 1, SessionChanged = 2, AuthorizationChanged = 3, ContentConflict = 4, WindowExceeded = 5, TransportUnavailable = 6, HandlerFailed = 7, RecoveryFailed = 8 }
    public enum RuntimeCoherentSampleSendResult : byte { Sent, Duplicate, NotReady, BaselineMismatch, InvalidSample, BudgetExceeded, Busy, Retired, TransportUnavailable, Conflict, Stale, AbsoluteRequired, RecoveryPending }
    public enum RuntimeCoherentSampleProofResult : byte { Accepted, Duplicate, Stale, UnknownSample, Conflict, InvalidProof, Retired }

    public readonly struct RuntimeCoherentSampleSenderLimits
    {
        public readonly int MaxEmittedSamples;
        public RuntimeCoherentSampleSenderLimits(int maxEmittedSamples)
        {
            if (maxEmittedSamples <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxEmittedSamples));
            MaxEmittedSamples = maxEmittedSamples;
        }
        public bool IsValid => MaxEmittedSamples > 0;
    }

    /// <summary>One exact offered sample and its independently pinned decode base. Applied acknowledgement never selects a value baseline.</summary>
    public class RuntimeCoherentSampleEmission : IDisposable
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private long _bytes;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly RuntimeCoherentSampleInputProofSet Inputs;
        public RuntimeCoherentSampleLease Values { get; private set; }
        public RuntimeCoherentSampleLease Base { get; private set; }
        public IReadOnlyList<RuntimeCoherentSampleFragment> Fragments { get; private set; }
        public readonly long FragmentBytesCharge;
        public bool Offered;
        public bool Decoded;
        public bool Applied;

        public RuntimeCoherentSampleEmission(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeCoherentSampleLease values, RuntimeCoherentSampleLease baseline, RuntimeCoherentSampleInputProofSet inputs, IReadOnlyList<RuntimeCoherentSampleFragment> fragments = null, long fragmentBytesCharge = 0)
        {
            _budget = budget;
            _bytes = bytes;
            Values = values;
            Base = baseline;
            Inputs = inputs;
            Fragments = fragments;
            FragmentBytesCharge = fragmentBytesCharge;
            Sample = values.Frame.Manifest.Sample;
            ManifestHash = values.Frame.Manifest.ManifestHash;
        }

        public void Dispose()
        {
            if (Values == null)
                return;
            var values = Values;
            var baseline = Base;
            Values = null;
            Base = null;
            Fragments = null;
            values.Dispose();
            baseline?.Dispose();
            _budget.Release(_bytes);
            _bytes = 0;
        }

        public void ReleaseFragments()
        {
            if (Fragments == null)
                return;
            Fragments = null;
            _bytes -= FragmentBytesCharge;
            _budget.Release(FragmentBytesCharge);
        }

        public void ReleaseBase()
        {
            var baseline = Base;
            Base = null;
            baseline?.Dispose();
        }
    }

    /// <summary>One connection and stream lifetime. Only exact offered identities can acknowledge retained canonical values or application.</summary>
    public class RuntimeCoherentSampleSender : IDisposable
    {
        public const long OWNER_BYTES = 512;
        public const long EMISSION_BYTES = 768;

        private readonly RuntimeCoherentSampleCodec _codec;
        private readonly RuntimeCoherentSampleSenderLimits _limits;
        private readonly RuntimeCoherentSampleRecoveryLimits _recoveryLimits;
        private readonly Func<bool> _current;
        private readonly Func<RuntimeCoherentSampleManifest, bool> _authorizeScope;
        private readonly Dictionary<ulong, RuntimeCoherentSampleEmission> _emitted = new();
        private Func<bool> _protocolCurrent;
        private Func<RuntimeCoherentSampleManifest, bool> _authorize;
        private Action<RuntimeCoherentSampleRetirementReason> _beforeRetired;
        private bool _protocolBound;
        private bool _checkingCurrent;
        private bool _sending;
        private bool _disposed;
        private bool _hasSent;
        private bool _rosterFrozen;
        private bool _changingRecovery;
        private RuntimeTickInputBindingIdentity[] _inputBindings = Array.Empty<RuntimeTickInputBindingIdentity>();
        private long _inputBindingBytes;
        private ulong _highestOffered;
        private ulong _lastRecoveryRequest;
        private RuntimeCoherentSampleRecoveryReason _lastRecoveryReason;
        private int _recoveryRequests;
        private int _recoveryRetries;
        private double _recoveryStarted;
        private double _lastRecoveryRequestAt;
        private double _nextRecoveryRetryAt;
        private double _lastRecoveryNow;
        private bool _retryDue;
        private RuntimeCoherentSampleEmission _recoveryEmission;
        public readonly int ConnectionId;
        public readonly RuntimeCoherentSampleCache Cache;
        public RuntimeCoherentStreamIdentity Stream => Cache.Stream;
        public RuntimeCoherentSampleProfile Profile => Cache.Profile;
        public bool IsDisposed => _disposed;
        public bool HasExplicitScopeAuthorization => _authorizeScope != null;
        public int EmittedCount => _emitted.Count;
        public IReadOnlyList<RuntimeTickInputBindingIdentity> InputBindings { get; private set; } = Array.Empty<RuntimeTickInputBindingIdentity>();
        public bool NeedsAbsolute { get; private set; }
        public ulong RetiredThrough { get; private set; }
        public RuntimeCoherentDecodedProof LatestDecoded { get; private set; }
        public RuntimeCoherentAppliedProof LatestApplied { get; private set; }
        public event Action<RuntimeCoherentSampleRetirementReason> Retired;
        public event Action<RuntimeCoherentSampleRetirement> RetirementAdvanced;
        public event Action<RuntimeCoherentSampleRecoveryRequest> AbsoluteSampleRequested;

        public RuntimeCoherentSampleSender(RuntimeCoherentSampleCache cache, RuntimeCoherentSampleCodec codec, int connectionId, RuntimeCoherentSampleSenderLimits limits, RuntimeCoherentSampleRecoveryLimits recoveryLimits, Func<bool> isCurrent, Func<RuntimeCoherentSampleManifest, bool> authorizeScope = null)
        {
            Cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _codec = codec ?? throw new ArgumentNullException(nameof(codec));
            _current = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
            _authorizeScope = authorizeScope;
            if (!ReferenceEquals(codec.Cache, cache) || cache.IsDisposed || connectionId < 0 || !limits.IsValid || !recoveryLimits.IsValid)
                throw new ArgumentException("A coherent sender requires its exact live cache, connection and bounded emission policy.");
            if (!cache.Budget.TryReserve(OWNER_BYTES))
                throw new InvalidOperationException("The shared temporal budget cannot retain a coherent sender.");
            ConnectionId = connectionId;
            _limits = limits;
            _recoveryLimits = recoveryLimits;
        }

        /// <summary>One-use endpoint admission, before any sample is offered. Domain and protocol fences both remain authoritative.</summary>
        public bool BindProtocolOwner(Func<bool> current, Func<RuntimeCoherentSampleManifest, bool> authorize, Action<RuntimeCoherentSampleRetirementReason> beforeRetired = null)
        {
            if (_disposed || _protocolBound || _hasSent || current == null || authorize == null)
                return false;
            _protocolBound = true;
            _protocolCurrent = current;
            _authorize = authorize;
            _beforeRetired = beforeRetired;
            return true;
        }

        /// <summary>Reserves the exact input roster before endpoint budget, codec or authorization callbacks can reenter admission.</summary>
        public bool TryBindInputRoster(RuntimeCoherentSampleInputProofSet inputs)
        {
            return !_disposed && !Cache.IsDisposed && inputs != null && inputs.Sample.Stream.Equals(Stream) && FreezeInputRoster(inputs);
        }

        /// <summary>Select before sealing the next manifest: its exact base is part of that immutable manifest hash.</summary>
        public RuntimeTemporalHistoryResult TryReadAcknowledgedBase(out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (!Current())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (NeedsAbsolute || !LatestDecoded.IsValid || LatestDecoded.Sample.Sequence <= RetiredThrough || !_emitted.TryGetValue(LatestDecoded.Sample.Sequence, out var value))
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            var result = value.Values.TryRetain(out lease);
            if (result == RuntimeTemporalHistoryResult.Success && !Current())
            {
                lease.Dispose();
                lease = null;
                return RuntimeTemporalHistoryResult.StaleOwner;
            }
            return result;
        }

        /// <summary>Advisory recovery abandons the old network window. It never acknowledges inputs or publishes a CMS head.</summary>
        public RuntimeCoherentSampleRecoveryResult ReceiveRecovery(RuntimeCoherentSampleRecoveryRequest request, double now)
        {
            if (_changingRecovery)
                return RuntimeCoherentSampleRecoveryResult.RateLimited;
            _changingRecovery = true;
            try
            {
                if (!Current())
                    return RuntimeCoherentSampleRecoveryResult.Retired;
                if (!request.IsValid || !request.Stream.Equals(Stream) || !ValidTime(now) || now < _lastRecoveryNow)
                    return RuntimeCoherentSampleRecoveryResult.Invalid;
                if (request.RequestId < _lastRecoveryRequest)
                    return RuntimeCoherentSampleRecoveryResult.Stale;
                if (request.RequestId == _lastRecoveryRequest)
                    return request.Reason == _lastRecoveryReason ? RuntimeCoherentSampleRecoveryResult.Duplicate : RuntimeCoherentSampleRecoveryResult.Invalid;
                if (_lastRecoveryRequest != 0 && now - _lastRecoveryRequestAt < _recoveryLimits.RetryIntervalSeconds)
                    return RuntimeCoherentSampleRecoveryResult.RateLimited;
                if (NeedsAbsolute && (now - _recoveryStarted >= _recoveryLimits.TimeoutSeconds || _recoveryRequests >= _recoveryLimits.MaxRequests))
                {
                    Retire(RuntimeCoherentSampleRetirementReason.RecoveryFailed);
                    return RuntimeCoherentSampleRecoveryResult.Retired;
                }
                if (!NeedsAbsolute)
                {
                    _recoveryStarted = now;
                    _recoveryRequests = 0;
                    _recoveryRetries = 0;
                }
                _lastRecoveryNow = now;
                _lastRecoveryRequestAt = now;
                _lastRecoveryRequest = request.RequestId;
                _lastRecoveryReason = request.Reason;
                _recoveryRequests++;
                _nextRecoveryRetryAt = now + _recoveryLimits.RetryIntervalSeconds;
                _retryDue = false;
                NeedsAbsolute = true;
                AdvanceRetirement(_highestOffered, request.RequestId);
                if (!Current())
                    return RuntimeCoherentSampleRecoveryResult.Retired;
                Notify(AbsoluteSampleRequested, request);
                return Current() ? RuntimeCoherentSampleRecoveryResult.Accepted : RuntimeCoherentSampleRecoveryResult.Retired;
            }
            finally { _changingRecovery = false; }
        }

        /// <summary>Fresh control admission checks the original deadline without scheduling or consuming a resend.</summary>
        public bool ObserveRecoveryTime(double now)
        {
            if (!Current())
            {
                Retire(RuntimeCoherentSampleRetirementReason.OwnerRetired);
                return false;
            }
            if (!ValidTime(now) || now < _lastRecoveryNow)
                return false;
            _lastRecoveryNow = now;
            if (NeedsAbsolute && now - _recoveryStarted >= _recoveryLimits.TimeoutSeconds)
            {
                Retire(RuntimeCoherentSampleRetirementReason.RecoveryFailed);
                return false;
            }
            return true;
        }

        /// <summary>Explicit owner maintenance. No completed capture, input or clock is manufactured by a timeout.</summary>
        public int MaintainRecovery(double now)
        {
            if (_sending || _changingRecovery || !ObserveRecoveryTime(now) || !NeedsAbsolute)
                return 0;
            if (_recoveryEmission == null || _recoveryEmission.Values == null || _recoveryEmission.Fragments == null || now < _nextRecoveryRetryAt)
                return 0;
            if (_recoveryRetries >= _recoveryLimits.MaxRequests)
            {
                Retire(RuntimeCoherentSampleRetirementReason.RecoveryFailed);
                return 0;
            }
            _retryDue = true;
            _nextRecoveryRetryAt = now + _recoveryLimits.RetryIntervalSeconds;
            return Math.Min(1, _recoveryLimits.MaxRetriesPerMaintenance);
        }

        /// <summary>Retries the exact original recovery partitions. A smaller MTU cannot reframe an existing identity.</summary>
        public RuntimeCoherentSampleSendResult ResendRecovery(int fragmentPayloadBytes, Action<RuntimeCoherentSampleFragment> emit)
        {
            if (_sending)
                return RuntimeCoherentSampleSendResult.Busy;
            _sending = true;
            long charge = 0;
            RuntimeCoherentSampleLease operationValues = null;
            try
            {
                if (!Current())
                    return RuntimeCoherentSampleSendResult.Retired;
                if (!NeedsAbsolute || !_retryDue || _recoveryEmission == null || !_recoveryEmission.Offered || _recoveryEmission.Fragments == null)
                    return RuntimeCoherentSampleSendResult.NotReady;
                _retryDue = false;
                if (emit == null)
                    return RuntimeCoherentSampleSendResult.InvalidSample;
                var entry = _recoveryEmission;
                var fragments = entry.Fragments;
                if (fragmentPayloadBytes <= 0 || fragments[0].FragmentBytes > fragmentPayloadBytes)
                    return RuntimeCoherentSampleSendResult.TransportUnavailable;
                charge = entry.FragmentBytesCharge;
                if (!Cache.Budget.TryReserve(charge))
                {
                    charge = 0;
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                }
                if (entry.Values.TryRetain(out operationValues) != RuntimeTemporalHistoryResult.Success)
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                _recoveryRetries++;
                var manifest = operationValues.Frame.Manifest;
                foreach (var fragment in fragments)
                {
                    if (!Current())
                        return RuntimeCoherentSampleSendResult.Retired;
                    if (!_emitted.TryGetValue(entry.Sample.Sequence, out var exact) || !ReferenceEquals(exact, entry))
                        return RuntimeCoherentSampleSendResult.Stale;
                    if (!Authorized(manifest))
                        return Current() ? RuntimeCoherentSampleSendResult.NotReady : RuntimeCoherentSampleSendResult.Retired;
                    if (!_emitted.TryGetValue(entry.Sample.Sequence, out exact) || !ReferenceEquals(exact, entry))
                        return RuntimeCoherentSampleSendResult.Stale;
                    emit(fragment);
                }
                return Current() ? RuntimeCoherentSampleSendResult.Sent : RuntimeCoherentSampleSendResult.Retired;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Retire(RuntimeCoherentSampleRetirementReason.HandlerFailed);
                return RuntimeCoherentSampleSendResult.Retired;
            }
            finally
            {
                if (charge != 0)
                    Cache.Budget.Release(charge);
                operationValues?.Dispose();
                _sending = false;
            }
        }

        public RuntimeCoherentSampleSendResult SendCompleted(RuntimeCoherentSampleLease sample, RuntimeCoherentSampleInputProofSet inputs, int fragmentPayloadBytes, Action<RuntimeCoherentSampleFragment> emit)
        {
            if (_sending)
                return RuntimeCoherentSampleSendResult.Busy;
            _sending = true;
            RuntimeCoherentSampleLease values = null;
            RuntimeCoherentSampleLease baseline = null;
            RuntimeCoherentSampleLease emissionValues = null;
            RuntimeCoherentSampleEmission offered = null;
            long metadata = 0;
            long workspace = 0;
            long fragmentsCharge = 0;
            long selectionCharge = 0;
            try
            {
                if (!Current())
                    return RuntimeCoherentSampleSendResult.Retired;
                if (sample == null || sample.IsReleased || inputs == null || emit == null)
                    return RuntimeCoherentSampleSendResult.InvalidSample;
                if (fragmentPayloadBytes <= 0)
                    return RuntimeCoherentSampleSendResult.TransportUnavailable;
                if (sample.TryRetain(out values) != RuntimeTemporalHistoryResult.Success)
                    return RuntimeCoherentSampleSendResult.NotReady;
                var frame = values.Frame;
                var manifest = frame.Manifest;
                if (!manifest.Sample.Stream.Equals(Stream) || manifest.Profile.ProfileHash != Profile.ProfileHash || !inputs.Matches(manifest))
                    return RuntimeCoherentSampleSendResult.InvalidSample;
                if (!MatchesInputRoster(inputs))
                    return RuntimeCoherentSampleSendResult.InvalidSample;
                if (manifest.Sample.Sequence <= RetiredThrough)
                    return RuntimeCoherentSampleSendResult.Stale;
                if (_emitted.TryGetValue(manifest.Sample.Sequence, out var previous))
                {
                    if (previous.ManifestHash == manifest.ManifestHash)
                        return RuntimeCoherentSampleSendResult.Duplicate;
                    Retire(RuntimeCoherentSampleRetirementReason.ContentConflict);
                    return RuntimeCoherentSampleSendResult.Conflict;
                }
                if (NeedsAbsolute && manifest.Base.Encoding != RuntimeCoherentSampleEncoding.Absolute)
                    return RuntimeCoherentSampleSendResult.AbsoluteRequired;
                if (NeedsAbsolute && _recoveryEmission != null)
                    return RuntimeCoherentSampleSendResult.RecoveryPending;
                if (_emitted.Count >= _limits.MaxEmittedSamples)
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                if (manifest.Base.Encoding == RuntimeCoherentSampleEncoding.Delta)
                {
                    if (!_emitted.TryGetValue(manifest.Base.Sample.Sequence, out var entry) || !entry.Decoded || entry.ManifestHash != manifest.Base.ManifestHash || entry.Values.TryRetain(out baseline) != RuntimeTemporalHistoryResult.Success)
                        return RuntimeCoherentSampleSendResult.BaselineMismatch;
                }
                if (!TryBindInputRoster(inputs))
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                if (!Authorized(manifest))
                    return Current() ? RuntimeCoherentSampleSendResult.NotReady : RuntimeCoherentSampleSendResult.Retired;
                metadata = checked(EMISSION_BYTES + inputs.EstimatedBytes);
                if (!Cache.Budget.TryReserve(metadata))
                {
                    metadata = 0;
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                }
                selectionCharge = checked(64L + frame.Count * 128L);
                if (!Cache.Budget.TryReserve(selectionCharge))
                {
                    selectionCharge = 0;
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                }
                var selected = new RuntimeCoherentSampleValue[frame.Count];
                for (var i = 0; i < selected.Length; i++)
                {
                    selected[i] = frame.ComponentAt(i);
                }
                workspace = checked(RuntimeCoherentSampleStateCanonical.EstimateWorkspace(manifest.Objects, selected) + inputs.EstimatedBytes);
                if (!Cache.Budget.TryReserve(workspace))
                {
                    workspace = 0;
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                }
                var encoded = _codec.Encode(values, baseline, inputs);
                if (!Authorized(manifest))
                    return Current() ? RuntimeCoherentSampleSendResult.NotReady : RuntimeCoherentSampleSendResult.Retired;
                if (manifest.Sample.Sequence <= RetiredThrough)
                    return RuntimeCoherentSampleSendResult.Stale;
                if (NeedsAbsolute && manifest.Base.Encoding != RuntimeCoherentSampleEncoding.Absolute)
                    return RuntimeCoherentSampleSendResult.AbsoluteRequired;
                if (NeedsAbsolute && _recoveryEmission != null)
                    return RuntimeCoherentSampleSendResult.RecoveryPending;
                var fragmentBytes = Math.Min(encoded.Length, fragmentPayloadBytes);
                var fragmentCount = ((long)encoded.Length + fragmentBytes - 1) / fragmentBytes;
                if (fragmentCount > RuntimeCoherentSampleFragment.MAX_FRAGMENTS)
                    return RuntimeCoherentSampleSendResult.TransportUnavailable;
                fragmentsCharge = checked(256L + encoded.Length * 2L + fragmentCount * 768L);
                if (!Cache.Budget.TryReserve(fragmentsCharge))
                {
                    fragmentsCharge = 0;
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                }
                var retainedFragments = NeedsAbsolute ? checked(256L + encoded.Length + fragmentCount * 768L) : 0;
                if (retainedFragments != 0 && !Cache.Budget.TryReserve(retainedFragments))
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                metadata += retainedFragments;
                var fragments = RuntimeCoherentSampleFragmenter.Split(manifest.Sample, manifest.ManifestHash, encoded, fragmentPayloadBytes);
                if (!Current())
                    return RuntimeCoherentSampleSendResult.Retired;
                if (values.TryRetain(out emissionValues) != RuntimeTemporalHistoryResult.Success)
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                offered = new RuntimeCoherentSampleEmission(Cache.Budget, metadata, emissionValues, baseline, inputs, retainedFragments != 0 ? fragments : null, retainedFragments);
                _emitted.Add(manifest.Sample.Sequence, offered);
                if (retainedFragments != 0)
                    _recoveryEmission = offered;
                emissionValues = null;
                baseline = null;
                metadata = 0;
                foreach (var fragment in fragments)
                {
                    if (!Current())
                        return RuntimeCoherentSampleSendResult.Retired;
                    if (!_emitted.TryGetValue(manifest.Sample.Sequence, out var currentEmission) || !ReferenceEquals(currentEmission, offered))
                        return RuntimeCoherentSampleSendResult.Stale;
                    if (!Authorized(manifest))
                        return Current() ? RuntimeCoherentSampleSendResult.NotReady : RuntimeCoherentSampleSendResult.Retired;
                    if (!_emitted.TryGetValue(manifest.Sample.Sequence, out currentEmission) || !ReferenceEquals(currentEmission, offered))
                        return RuntimeCoherentSampleSendResult.Stale;
                    if (NeedsAbsolute && (manifest.Base.Encoding != RuntimeCoherentSampleEncoding.Absolute || offered.Fragments == null))
                        return RuntimeCoherentSampleSendResult.AbsoluteRequired;
                    if (!FreezeInputRoster(inputs))
                        return RuntimeCoherentSampleSendResult.BudgetExceeded;
                    offered.Offered = true;
                    _hasSent = true;
                    _highestOffered = Math.Max(_highestOffered, offered.Sample.Sequence);
                    emit(fragment);
                }
                return Current() ? RuntimeCoherentSampleSendResult.Sent : RuntimeCoherentSampleSendResult.Retired;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Retire(RuntimeCoherentSampleRetirementReason.HandlerFailed);
                return RuntimeCoherentSampleSendResult.Retired;
            }
            finally
            {
                if (offered != null && !offered.Offered && _emitted.TryGetValue(offered.Sample.Sequence, out var pending) && ReferenceEquals(pending, offered))
                {
                    _emitted.Remove(offered.Sample.Sequence);
                    if (ReferenceEquals(_recoveryEmission, offered))
                        _recoveryEmission = null;
                    offered.Dispose();
                }
                if (workspace != 0)
                    Cache.Budget.Release(workspace);
                if (fragmentsCharge != 0)
                    Cache.Budget.Release(fragmentsCharge);
                if (selectionCharge != 0)
                    Cache.Budget.Release(selectionCharge);
                if (metadata != 0)
                    Cache.Budget.Release(metadata);
                baseline?.Dispose();
                emissionValues?.Dispose();
                values?.Dispose();
                _sending = false;
            }
        }

        public RuntimeCoherentSampleProofResult ReceiveDecoded(RuntimeCoherentDecodedProof proof)
        {
            var result = ResolveProof(proof.Sample, proof.ManifestHash, proof.IsValid, out var entry);
            if (result != RuntimeCoherentSampleProofResult.Accepted)
                return result;
            if (entry.Decoded)
                return RuntimeCoherentSampleProofResult.Duplicate;
            entry.Decoded = true;
            entry.ReleaseBase();
            if (!LatestDecoded.IsValid || proof.Sample.Sequence > LatestDecoded.Sample.Sequence)
                LatestDecoded = proof;
            if (NeedsAbsolute && ReferenceEquals(entry, _recoveryEmission) && entry.Values.Frame.Manifest.Base.Encoding == RuntimeCoherentSampleEncoding.Absolute && entry.Sample.Sequence > RetiredThrough)
            {
                NeedsAbsolute = false;
                _retryDue = false;
                _recoveryEmission = null;
                entry.ReleaseFragments();
            }
            PruneCompleted();
            return RuntimeCoherentSampleProofResult.Accepted;
        }

        public RuntimeCoherentSampleProofResult ReceiveApplied(RuntimeCoherentAppliedProof proof)
        {
            var result = ResolveProof(proof.Sample, proof.ManifestHash, proof.IsValid, out var entry);
            if (result != RuntimeCoherentSampleProofResult.Accepted)
                return result;
            if (entry.Applied)
                return RuntimeCoherentSampleProofResult.Duplicate;
            entry.Applied = true;
            if (!LatestApplied.IsValid || proof.Sample.Sequence > LatestApplied.Sample.Sequence)
                LatestApplied = proof;
            PruneCompleted();
            return RuntimeCoherentSampleProofResult.Accepted;
        }

        public void Retire(RuntimeCoherentSampleRetirementReason reason)
        {
            if (_disposed)
                return;
            if (!Enum.IsDefined(typeof(RuntimeCoherentSampleRetirementReason), reason))
                throw new ArgumentOutOfRangeException(nameof(reason));
            _disposed = true;
            foreach (var entry in _emitted.Values)
            {
                entry.Dispose();
            }
            _emitted.Clear();
            _recoveryEmission = null;
            _retryDue = false;
            _protocolCurrent = null;
            _authorize = null;
            RetirementAdvanced = null;
            AbsoluteSampleRequested = null;
            Cache.Budget.Release(OWNER_BYTES);
            var beforeRetired = _beforeRetired;
            _beforeRetired = null;
            var retired = Retired;
            Retired = null;
            try
            {
                try { beforeRetired?.Invoke(reason); }
                catch (Exception error) { Debug.LogException(error); }
                if (retired != null)
                {
                    foreach (Action<RuntimeCoherentSampleRetirementReason> callback in retired.GetInvocationList())
                    {
                        try { callback(reason); }
                        catch (Exception error) { Debug.LogException(error); }
                    }
                }
            }
            finally { Cache.Budget.Release(_inputBindingBytes); _inputBindingBytes = 0; _inputBindings = Array.Empty<RuntimeTickInputBindingIdentity>(); InputBindings = _inputBindings; }
        }

        public void Dispose() => Retire(RuntimeCoherentSampleRetirementReason.OwnerRetired);

        private RuntimeCoherentSampleProofResult ResolveProof(RuntimeCoherentSampleIdentity sample, string manifestHash, bool valid, out RuntimeCoherentSampleEmission entry)
        {
            entry = null;
            if (!Current())
                return RuntimeCoherentSampleProofResult.Retired;
            if (!valid || !sample.Stream.Equals(Stream))
                return RuntimeCoherentSampleProofResult.InvalidProof;
            if (sample.Sequence <= RetiredThrough)
                return RuntimeCoherentSampleProofResult.Stale;
            if (!_emitted.TryGetValue(sample.Sequence, out entry) || !entry.Offered)
                return RuntimeCoherentSampleProofResult.UnknownSample;
            return entry.ManifestHash == manifestHash ? RuntimeCoherentSampleProofResult.Accepted : RuntimeCoherentSampleProofResult.Conflict;
        }

        private bool Current()
        {
            if (_disposed || Cache.IsDisposed || _checkingCurrent)
                return false;
            _checkingCurrent = true;
            try { return _current() && !_disposed && (_protocolCurrent == null || _protocolCurrent()) && !_disposed && !Cache.IsDisposed; }
            catch (Exception error) { Debug.LogException(error); return false; }
            finally { _checkingCurrent = false; }
        }
        private bool Authorized(RuntimeCoherentSampleManifest manifest) => Current() && (_authorizeScope == null || _authorizeScope(manifest)) && Current() && (_authorize == null || _authorize(manifest)) && Current();

        private bool MatchesInputRoster(RuntimeCoherentSampleInputProofSet inputs)
        {
            if (!_rosterFrozen)
                return true;
            if (inputs.Proofs.Count != _inputBindings.Length)
                return false;
            for (var i = 0; i < _inputBindings.Length; i++)
            {
                if (!_inputBindings[i].Equals(inputs.Proofs[i].Binding))
                    return false;
            }
            return true;
        }

        private bool FreezeInputRoster(RuntimeCoherentSampleInputProofSet inputs)
        {
            if (_rosterFrozen)
                return MatchesInputRoster(inputs);
            var bytes = inputs.Proofs.Count == 0 ? 0 : checked(64L + inputs.Proofs.Count * 128L);
            if (!Cache.Budget.TryReserve(bytes))
                return false;
            _inputBindingBytes = bytes;
            _inputBindings = inputs.Proofs.Count == 0 ? Array.Empty<RuntimeTickInputBindingIdentity>() : new RuntimeTickInputBindingIdentity[inputs.Proofs.Count];
            for (var i = 0; i < _inputBindings.Length; i++)
            {
                _inputBindings[i] = inputs.Proofs[i].Binding;
            }
            InputBindings = Array.AsReadOnly(_inputBindings);
            _rosterFrozen = true;
            return true;
        }

        private static bool ValidTime(double now) => now >= 0 && !double.IsNaN(now) && !double.IsInfinity(now);

        private void Notify<T>(Action<T> notification, T value)
        {
            if (notification == null)
                return;
            foreach (Action<T> callback in notification.GetInvocationList())
            {
                if (!Current())
                    break;
                try { callback(value); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        private void PruneCompleted()
        {
            if (!LatestDecoded.IsValid || !LatestApplied.IsValid)
                return;
            var nextFloor = Math.Min(LatestDecoded.Sample.Sequence, LatestApplied.Sample.Sequence) - 1;
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var pair in _emitted)
                {
                    if (pair.Key > nextFloor && pair.Value.Base != null && pair.Value.Base.Frame.Manifest.Sample.Sequence <= nextFloor)
                    {
                        nextFloor = pair.Value.Base.Frame.Manifest.Sample.Sequence - 1;
                        changed = true;
                    }
                }
            }
            if (nextFloor <= RetiredThrough)
                return;
            AdvanceRetirement(nextFloor, 0);
        }

        private void AdvanceRetirement(ulong nextFloor, ulong requestId)
        {
            if (nextFloor < RetiredThrough)
                return;
            RetiredThrough = nextFloor;
            var removed = new List<ulong>();
            foreach (var pair in _emitted)
            {
                if (pair.Key <= nextFloor)
                    removed.Add(pair.Key);
            }
            foreach (var key in removed)
            {
                var value = _emitted[key];
                _emitted.Remove(key);
                if (ReferenceEquals(_recoveryEmission, value))
                    _recoveryEmission = null;
                value.Dispose();
            }
            Cache.RetireThrough(nextFloor);
            Notify(RetirementAdvanced, new RuntimeCoherentSampleRetirement(Stream, nextFloor, requestId));
        }
    }
}
