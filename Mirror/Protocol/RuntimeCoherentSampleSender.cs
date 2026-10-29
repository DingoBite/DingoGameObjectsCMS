using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using UnityEngine;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeCoherentSampleRetirementReason : byte { OwnerRetired = 1, SessionChanged = 2, AuthorizationChanged = 3, ContentConflict = 4, WindowExceeded = 5, TransportUnavailable = 6, HandlerFailed = 7 }
    public enum RuntimeCoherentSampleSendResult : byte { Sent, Duplicate, NotReady, BaselineMismatch, InvalidSample, BudgetExceeded, Busy, Retired, TransportUnavailable, Conflict, Stale }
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
        private readonly long _bytes;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly RuntimeCoherentSampleInputProofSet Inputs;
        public RuntimeCoherentSampleLease Values { get; private set; }
        public RuntimeCoherentSampleLease Base { get; private set; }
        public bool Offered;
        public bool Decoded;
        public bool Applied;

        public RuntimeCoherentSampleEmission(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeCoherentSampleLease values, RuntimeCoherentSampleLease baseline, RuntimeCoherentSampleInputProofSet inputs)
        {
            _budget = budget;
            _bytes = bytes;
            Values = values;
            Base = baseline;
            Inputs = inputs;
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
            values.Dispose();
            baseline?.Dispose();
            _budget.Release(_bytes);
        }
    }

    /// <summary>One connection and stream lifetime. Only exact offered identities can acknowledge retained canonical values or application.</summary>
    public class RuntimeCoherentSampleSender : IDisposable
    {
        public const long OWNER_BYTES = 512;
        public const long EMISSION_BYTES = 768;

        private readonly RuntimeCoherentSampleCodec _codec;
        private readonly RuntimeCoherentSampleSenderLimits _limits;
        private readonly Func<bool> _current;
        private readonly Func<RuntimeCoherentSampleManifest, bool> _authorizeScope;
        private readonly Dictionary<ulong, RuntimeCoherentSampleEmission> _emitted = new();
        private Func<bool> _protocolCurrent;
        private Func<RuntimeCoherentSampleManifest, bool> _authorize;
        private bool _protocolBound;
        private bool _checkingCurrent;
        private bool _sending;
        private bool _disposed;
        private bool _hasSent;
        public readonly int ConnectionId;
        public readonly RuntimeCoherentSampleCache Cache;
        public RuntimeCoherentStreamIdentity Stream => Cache.Stream;
        public RuntimeCoherentSampleProfile Profile => Cache.Profile;
        public bool IsDisposed => _disposed;
        public bool HasExplicitScopeAuthorization => _authorizeScope != null;
        public int EmittedCount => _emitted.Count;
        public ulong RetiredThrough { get; private set; }
        public RuntimeCoherentDecodedProof LatestDecoded { get; private set; }
        public RuntimeCoherentAppliedProof LatestApplied { get; private set; }
        public event Action<RuntimeCoherentSampleRetirementReason> Retired;

        public RuntimeCoherentSampleSender(RuntimeCoherentSampleCache cache, RuntimeCoherentSampleCodec codec, int connectionId, RuntimeCoherentSampleSenderLimits limits, Func<bool> isCurrent, Func<RuntimeCoherentSampleManifest, bool> authorizeScope = null)
        {
            Cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _codec = codec ?? throw new ArgumentNullException(nameof(codec));
            _current = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
            _authorizeScope = authorizeScope;
            if (!ReferenceEquals(codec.Cache, cache) || cache.IsDisposed || connectionId < 0 || !limits.IsValid)
                throw new ArgumentException("A coherent sender requires its exact live cache, connection and bounded emission policy.");
            if (!cache.Budget.TryReserve(OWNER_BYTES))
                throw new InvalidOperationException("The shared temporal budget cannot retain a coherent sender.");
            ConnectionId = connectionId;
            _limits = limits;
        }

        /// <summary>One-use endpoint admission, before any sample is offered. Domain and protocol fences both remain authoritative.</summary>
        public bool BindProtocolOwner(Func<bool> current, Func<RuntimeCoherentSampleManifest, bool> authorize)
        {
            if (_disposed || _protocolBound || _hasSent || current == null || authorize == null)
                return false;
            _protocolBound = true;
            _protocolCurrent = current;
            _authorize = authorize;
            return true;
        }

        /// <summary>Select before sealing the next manifest: its exact base is part of that immutable manifest hash.</summary>
        public RuntimeTemporalHistoryResult TryReadAcknowledgedBase(out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (!Current())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (!LatestDecoded.IsValid || !_emitted.TryGetValue(LatestDecoded.Sample.Sequence, out var value))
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

        public RuntimeCoherentSampleSendResult SendCompleted(RuntimeCoherentSampleLease sample, RuntimeCoherentSampleInputProofSet inputs, int fragmentPayloadBytes, Action<RuntimeCoherentSampleFragment> emit)
        {
            if (_sending)
                return RuntimeCoherentSampleSendResult.Busy;
            _sending = true;
            RuntimeCoherentSampleLease values = null;
            RuntimeCoherentSampleLease baseline = null;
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
                if (manifest.Sample.Sequence <= RetiredThrough)
                    return RuntimeCoherentSampleSendResult.Stale;
                if (_emitted.TryGetValue(manifest.Sample.Sequence, out var previous))
                {
                    if (previous.ManifestHash == manifest.ManifestHash)
                        return RuntimeCoherentSampleSendResult.Duplicate;
                    Retire(RuntimeCoherentSampleRetirementReason.ContentConflict);
                    return RuntimeCoherentSampleSendResult.Conflict;
                }
                if (_emitted.Count >= _limits.MaxEmittedSamples)
                    return RuntimeCoherentSampleSendResult.BudgetExceeded;
                if (manifest.Base.Encoding == RuntimeCoherentSampleEncoding.Delta)
                {
                    if (!_emitted.TryGetValue(manifest.Base.Sample.Sequence, out var entry) || !entry.Decoded || entry.ManifestHash != manifest.Base.ManifestHash || entry.Values.TryRetain(out baseline) != RuntimeTemporalHistoryResult.Success)
                        return RuntimeCoherentSampleSendResult.BaselineMismatch;
                }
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
                var fragments = RuntimeCoherentSampleFragmenter.Split(manifest.Sample, manifest.ManifestHash, encoded, fragmentPayloadBytes);
                if (!Current())
                    return RuntimeCoherentSampleSendResult.Retired;
                offered = new RuntimeCoherentSampleEmission(Cache.Budget, metadata, values, baseline, inputs);
                _emitted.Add(manifest.Sample.Sequence, offered);
                values = null;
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
                    offered.Offered = true;
                    _hasSent = true;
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
            if (!LatestDecoded.IsValid || proof.Sample.Sequence > LatestDecoded.Sample.Sequence)
                LatestDecoded = proof;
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
            _protocolCurrent = null;
            _authorize = null;
            Cache.Budget.Release(OWNER_BYTES);
            var retired = Retired;
            Retired = null;
            if (retired == null)
                return;
            foreach (Action<RuntimeCoherentSampleRetirementReason> callback in retired.GetInvocationList())
            {
                try { callback(reason); }
                catch (Exception error) { Debug.LogException(error); }
            }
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
            finally { _checkingCurrent = false; }
        }
        private bool Authorized(RuntimeCoherentSampleManifest manifest) => Current() && (_authorizeScope == null || _authorizeScope(manifest)) && Current() && (_authorize == null || _authorize(manifest)) && Current();

        private void PruneCompleted()
        {
            if (!LatestDecoded.IsValid || !LatestApplied.IsValid)
                return;
            var nextFloor = Math.Min(LatestDecoded.Sample.Sequence, LatestApplied.Sample.Sequence) - 1;
            if (nextFloor <= RetiredThrough)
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
                value.Dispose();
            }
        }
    }
}
