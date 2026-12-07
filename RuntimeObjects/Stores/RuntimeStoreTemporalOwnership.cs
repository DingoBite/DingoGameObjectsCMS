using System;
using System.Collections.Generic;
using System.Threading;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    /// <summary>A saturated validation certificate disables reuse instead of wrapping to an earlier identity.</summary>
    public readonly struct RuntimeTemporalValidationVersion
    {
        public readonly ulong Value;
        public bool CanCache => Value != ulong.MaxValue;

        public RuntimeTemporalValidationVersion(ulong value) => Value = value;
        public RuntimeTemporalValidationVersion Advance() => new(Value == ulong.MaxValue ? Value : Value + 1);

        public static ulong Read(ref long value) => unchecked((ulong)Interlocked.Read(ref value));

        public static void Advance(ref long value)
        {
            var previous = Interlocked.Read(ref value);
            while (previous != -1L)
            {
                var next = unchecked(previous + 1);
                var observed = Interlocked.CompareExchange(ref value, next, previous);
                if (observed == previous)
                    return;
                previous = observed;
            }
        }
    }

    /// <summary>Exact slot lifetime and exclusive enrolled component claims, independent of resettable slot numbers.</summary>
    public class RuntimeStoreTemporalOwnership
    {
        private readonly RuntimeStore _store;
        private readonly Dictionary<object, Action> _owners = new();
        private readonly Dictionary<(long, uint), (object Owner, ulong Incarnation, ulong WriteVersion)> _claims = new();
        private readonly HashSet<object> _closedOwners = new();
        private readonly Dictionary<object, (ulong Version, Func<long, uint, GameRuntimeComponent> Source)> _authoritativeSources = new();
        private readonly HashSet<(long, uint)> _authoritativeRequired = new();
        private readonly Dictionary<(long, uint), object> _poisonedClaims = new();
        private readonly Dictionary<long, object> _structureClaims = new();
        private readonly Dictionary<(long, uint), object> _presenceClaims = new();
        private readonly Dictionary<long, object> _poisonedStructures = new();
        private readonly Dictionary<object, (ulong Version, Func<RuntimeStoreAuthoritativeObject[]> Source)> _structureSources = new();
        private readonly Dictionary<long, object> _requiredStructures = new();
        private readonly Dictionary<object, IDisposable> _recoveryResources = new();
        private readonly Dictionary<object, Func<ulong>> _confirmedVersions = new();
        private readonly HashSet<object> _structuralRecoveryOwners = new();
        private readonly HashSet<(long, uint)> _unpublishedRequiredAdditions = new();
        private ulong _lastClaimIncarnation;
        private ulong _lastSourceVersion;
        private object _publishingOwner;
        private long _validationVersion;

        public bool Retired { get; private set; }
        public ulong ValidationVersion => RuntimeTemporalValidationVersion.Read(ref _validationVersion);
        public bool CanCacheValidation => !Retired && ValidationVersion != ulong.MaxValue && !_store.IsStructuralMutationInProgress;
        public bool HasClosedWrites => _closedOwners.Count != 0 || _poisonedClaims.Count != 0 || _poisonedStructures.Count != 0;
        public bool HasStructuralClaims => _structureClaims.Count != 0 || _presenceClaims.Count != 0 || _poisonedStructures.Count != 0 || _structuralRecoveryOwners.Count != 0;
        public bool HasAuthoritativeStructureRequirements => _requiredStructures.Count != 0;

        public RuntimeStoreTemporalOwnership(RuntimeStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            Retired = store.Retired;
        }

        public void InvalidateValidation() => RuntimeTemporalValidationVersion.Advance(ref _validationVersion);

        public void Register(object owner, Action onRetired)
        {
            if (Retired || _store.Retired || _store.Epoch == 0 || _store.StoreGeneration == 0)
                throw new InvalidOperationException($"Store '{_store.Id}' has no active temporal slot.");
            if (owner == null || onRetired == null)
                throw new ArgumentNullException(owner == null ? nameof(owner) : nameof(onRetired));
            _owners.Add(owner, onRetired);
        }

        public bool TryClaim(object owner, long objectId, uint componentTypeId)
        {
            if (Retired || !_owners.ContainsKey(owner))
                return false;
            var key = (objectId, componentTypeId);
            if (_poisonedClaims.ContainsKey(key) || _poisonedStructures.ContainsKey(objectId) || _structureClaims.TryGetValue(objectId, out var structuralOwner) && !ReferenceEquals(structuralOwner, owner))
                return false;
            if (_claims.TryGetValue(key, out var existing))
                return ReferenceEquals(existing.Owner, owner);
            if (_lastClaimIncarnation == ulong.MaxValue)
                throw new InvalidOperationException("Temporal component claim identity range is exhausted.");
            _claims.Add(key, (owner, ++_lastClaimIncarnation, 0));
            InvalidateValidation();
            if (_authoritativeSources.ContainsKey(owner) && _authoritativeRequired.Add(key))
                _unpublishedRequiredAdditions.Add(key);
            return true;
        }

        public bool TryClaimStructure(object owner, long objectId)
        {
            if (Retired || !_owners.ContainsKey(owner) || _poisonedStructures.ContainsKey(objectId))
                return false;
            if (_structureClaims.TryGetValue(objectId, out var existing))
                return ReferenceEquals(existing, owner);
            foreach (var claim in _claims)
            {
                if (claim.Key.Item1 == objectId && !ReferenceEquals(claim.Value.Owner, owner))
                    return false;
            }
            foreach (var key in _poisonedClaims.Keys)
            {
                if (key.Item1 == objectId)
                    return false;
            }
            _structureClaims.Add(objectId, owner);
            InvalidateValidation();
            if (_structureSources.ContainsKey(owner))
                _requiredStructures[objectId] = owner;
            return true;
        }

        public bool TryClaimPresence(object owner, long objectId, uint componentTypeId)
        {
            if (!TryClaim(owner, objectId, componentTypeId))
                return false;
            _presenceClaims[(objectId, componentTypeId)] = owner;
            InvalidateValidation();
            return true;
        }

        public bool IsStructureOwner(object owner, long objectId) => _structureClaims.TryGetValue(objectId, out var current) && ReferenceEquals(current, owner);
        public bool IsComponentOwner(object owner, long objectId, uint componentTypeId) => _claims.TryGetValue((objectId, componentTypeId), out var current) && ReferenceEquals(current.Owner, owner);
        public bool IsPresenceOwner(object owner, long objectId, uint componentTypeId) => _presenceClaims.TryGetValue((objectId, componentTypeId), out var current) && ReferenceEquals(current, owner);

        public RuntimeStoreWriteResult CheckStructureWrite(long objectId, uint? componentTypeId = null)
        {
            if (Retired || _store.Retired)
                return RuntimeStoreWriteResult.Retired;
            if (_publishingOwner != null || _structuralRecoveryOwners.Count != 0)
                return RuntimeStoreWriteResult.Busy;
            if (_structureClaims.ContainsKey(objectId) || _poisonedStructures.ContainsKey(objectId))
                return RuntimeStoreWriteResult.Busy;
            if (CheckWrite(objectId, null) == RuntimeStoreWriteResult.Busy)
                return RuntimeStoreWriteResult.Busy;
            if (componentTypeId.HasValue)
                return _presenceClaims.ContainsKey((objectId, componentTypeId.Value)) || _poisonedClaims.ContainsKey((objectId, componentTypeId.Value)) ? RuntimeStoreWriteResult.Busy : CheckWrite(objectId, componentTypeId);
            foreach (var key in _presenceClaims.Keys)
            {
                if (key.Item1 == objectId)
                    return RuntimeStoreWriteResult.Busy;
            }
            return CheckWrite(objectId, null);
        }

        public void ReleaseStructure(object owner, long objectId)
        {
            if (IsStructureOwner(owner, objectId))
            {
                _structureClaims.Remove(objectId);
                InvalidateValidation();
            }
        }

        public void ReleasePresence(object owner, long objectId, uint componentTypeId)
        {
            if (IsPresenceOwner(owner, objectId, componentTypeId))
            {
                _presenceClaims.Remove((objectId, componentTypeId));
                InvalidateValidation();
            }
        }

        /// <summary>Composition rollback for a brand-new unpublished slot, never release of an accepted authoritative binding.</summary>
        public void ReleaseUnpublishedClaim(object owner, long objectId, uint componentTypeId)
        {
            var key = (objectId, componentTypeId);
            if (!_claims.TryGetValue(key, out var claim) || !ReferenceEquals(claim.Owner, owner) || claim.WriteVersion != 0 || _closedOwners.Contains(owner) || _poisonedClaims.ContainsKey(key))
                throw new InvalidOperationException("Only a new unpublished temporal claim may be rolled back.");
            _claims.Remove(key);
            _presenceClaims.Remove(key);
            InvalidateValidation();
            if (_unpublishedRequiredAdditions.Remove(key))
                _authoritativeRequired.Remove(key);
        }

        public RuntimeStoreWriteResult CheckWrite(long objectId, uint? componentTypeId)
        {
            if (Retired || _store.Retired)
                return RuntimeStoreWriteResult.Retired;
            if (_poisonedStructures.ContainsKey(objectId) || _structureClaims.TryGetValue(objectId, out var structuralOwner) && _closedOwners.Contains(structuralOwner))
                return RuntimeStoreWriteResult.Busy;
            if (componentTypeId.HasValue)
            {
                var key = (objectId, componentTypeId.Value);
                return _poisonedClaims.ContainsKey(key) || _claims.TryGetValue(key, out var claim) && _closedOwners.Contains(claim.Owner)
                    ? RuntimeStoreWriteResult.Busy
                    : RuntimeStoreWriteResult.Success;
            }
            foreach (var key in _poisonedClaims.Keys)
            {
                if (key.Item1 == objectId)
                    return RuntimeStoreWriteResult.Busy;
            }
            foreach (var pair in _claims)
            {
                if (pair.Key.Item1 == objectId && _closedOwners.Contains(pair.Value.Owner))
                    return RuntimeStoreWriteResult.Busy;
            }
            return RuntimeStoreWriteResult.Success;
        }

        public bool TryCloseWrites(object owner)
        {
            if (Retired || _store.Retired || !_store.CanCloseTemporalWrites || !_owners.ContainsKey(owner) || !CanBeginPublication(owner))
                return false;
            _closedOwners.Add(owner);
            _publishingOwner = owner;
            return true;
        }

        public bool CanBeginPublication(object owner) => _publishingOwner == null || ReferenceEquals(_publishingOwner, owner);
        public bool IsPublishing(object owner) => !Retired && !_store.Retired && ReferenceEquals(_publishingOwner, owner) && _closedOwners.Contains(owner);

        public void EndPublication(object owner)
        {
            if (ReferenceEquals(_publishingOwner, owner))
                _publishingOwner = null;
        }

        public void OpenWrites(object owner)
        {
            _closedOwners.Remove(owner);
            EndPublication(owner);
        }
        public void MarkRecoveryFailed(object owner)
        {
            if (Retired || !_owners.ContainsKey(owner))
                return;
            foreach (var pair in _claims)
            {
                if (ReferenceEquals(pair.Value.Owner, owner))
                    _poisonedClaims[pair.Key] = owner;
            }
            foreach (var pair in _structureClaims)
            {
                if (ReferenceEquals(pair.Value, owner))
                {
                    _poisonedStructures[pair.Key] = owner;
                    _structuralRecoveryOwners.Add(owner);
                }
            }
            foreach (var pair in _presenceClaims)
            {
                if (ReferenceEquals(pair.Value, owner))
                    _structuralRecoveryOwners.Add(owner);
            }
        }

        public bool IsRecoveryFailed(object owner)
        {
            foreach (var failedOwner in _poisonedClaims.Values)
            {
                if (ReferenceEquals(failedOwner, owner))
                    return true;
            }
            foreach (var failedOwner in _poisonedStructures.Values)
            {
                if (ReferenceEquals(failedOwner, owner))
                    return true;
            }
            return false;
        }

        public void ClearRecoveryFailed(object owner)
        {
            if (Retired || _store.Retired || !_owners.ContainsKey(owner))
                return;
            var recovered = new List<(long, uint)>();
            foreach (var pair in _poisonedClaims)
            {
                if (ReferenceEquals(pair.Value, owner))
                    recovered.Add(pair.Key);
            }
            foreach (var key in recovered)
            {
                _poisonedClaims.Remove(key);
            }
            var recoveredObjects = new List<long>();
            foreach (var pair in _poisonedStructures)
            {
                if (ReferenceEquals(pair.Value, owner))
                    recoveredObjects.Add(pair.Key);
            }
            foreach (var key in recoveredObjects)
            {
                _poisonedStructures.Remove(key);
            }
            _structuralRecoveryOwners.Remove(owner);
            if (_recoveryResources.Remove(owner, out var resource))
                resource.Dispose();
        }

        public void RetainRecoveryResource(object owner, IDisposable resource)
        {
            if (resource == null)
                throw new ArgumentNullException(nameof(resource));
            if (Retired || _store.Retired || !IsRecoveryFailed(owner))
                throw new InvalidOperationException("Only an unresolved exact-slot recovery may retain lifecycle resources.");
            if (_recoveryResources.TryGetValue(owner, out var current))
            {
                if (!ReferenceEquals(current, resource))
                    throw new InvalidOperationException("This recovery owner already retained its lifecycle resources.");
                return;
            }
            _recoveryResources.Add(owner, resource);
        }

        public ulong GetWriteVersion(long objectId, uint componentTypeId)
        {
            return _claims.TryGetValue((objectId, componentTypeId), out var claim) ? claim.WriteVersion : 0;
        }

        /// <summary>Specific component write intent. Broad object access never advances every enrolled component.</summary>
        public void RecordWrite(long objectId, uint componentTypeId)
        {
            if (CheckWrite(objectId, componentTypeId) == RuntimeStoreWriteResult.Busy)
                throw new RuntimeStoreWriteBusyException($"Store '{_store.Id}' component {objectId}/{componentTypeId} is publishing a temporal cohort.");
            if (Retired || _store.Retired || !_claims.TryGetValue((objectId, componentTypeId), out var claim))
                return;
            if (claim.WriteVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal component write version range is exhausted.");
            _claims[(objectId, componentTypeId)] = (claim.Owner, claim.Incarnation, claim.WriteVersion + 1);
            InvalidateValidation();
        }

        public void RegisterAuthoritativeSource(object owner, Func<long, uint, GameRuntimeComponent> source, Func<ulong> confirmedVersion = null)
        {
            if (Retired || _store.Retired || !_owners.ContainsKey(owner))
                throw new InvalidOperationException("An authoritative schema source requires an active temporal registration.");
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (_lastSourceVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal authoritative source identity range is exhausted.");
            _authoritativeSources[owner] = (++_lastSourceVersion, source);
            if (confirmedVersion == null)
                _confirmedVersions.Remove(owner);
            else
                _confirmedVersions[owner] = confirmedVersion;
            foreach (var pair in _claims)
            {
                if (ReferenceEquals(pair.Value.Owner, owner))
                    _authoritativeRequired.Add(pair.Key);
            }
        }

        public void UnregisterAuthoritativeSource(object owner)
        {
            _authoritativeSources.Remove(owner);
            _confirmedVersions.Remove(owner);
        }

        public Func<long, uint, GameRuntimeComponent, GameRuntimeComponent> CaptureAuthoritativeComponentSource()
        {
            var claims = new Dictionary<(long, uint), (object Owner, ulong Incarnation, ulong WriteVersion)>(_claims);
            var providers = new Dictionary<object, (ulong Version, Func<long, uint, GameRuntimeComponent> Source)>(_authoritativeSources);
            var required = new HashSet<(long, uint)>(_authoritativeRequired);
            var confirmed = new Dictionary<object, (Func<ulong> Read, ulong Version)>();
            foreach (var provider in providers)
            {
                if (_confirmedVersions.TryGetValue(provider.Key, out var read))
                    confirmed.Add(provider.Key, (read, read()));
            }
            return (objectId, typeId, current) =>
            {
                var key = (objectId, typeId);
                if (Retired || _store.Retired)
                    throw new InvalidOperationException("An authoritative read view lost its Store slot.");
                if (!claims.TryGetValue(key, out var claim) || !providers.TryGetValue(claim.Owner, out var provider))
                {
                    if (required.Contains(key) || _authoritativeRequired.Contains(key))
                        throw new InvalidOperationException($"Confirmed component {objectId}/{typeId} was unavailable when this read view was captured.");
                    return current;
                }
                ValidateCapturedAuthoritativeSource(key, claim.Owner, claim.Incarnation, provider.Version, confirmed);
                var value = ResolveAuthoritativeComponent(objectId, typeId, current);
                ValidateCapturedAuthoritativeSource(key, claim.Owner, claim.Incarnation, provider.Version, confirmed);
                return value;
            };
        }

        private void ValidateCapturedAuthoritativeSource((long, uint) key, object owner, ulong incarnation, ulong providerVersion, Dictionary<object, (Func<ulong> Read, ulong Version)> confirmed)
        {
            if (Retired || _store.Retired || !_claims.TryGetValue(key, out var claim) || !ReferenceEquals(claim.Owner, owner) || claim.Incarnation != incarnation || !_authoritativeSources.TryGetValue(owner, out var provider) || provider.Version != providerVersion)
                throw new InvalidOperationException("An authoritative read view lost its exact component source.");
            if (confirmed.TryGetValue(owner, out var source) && source.Read() != source.Version)
                throw new InvalidOperationException("An authoritative read view lost its accepted confirmed root.");
            if (Retired || _store.Retired || !_claims.TryGetValue(key, out claim) || !ReferenceEquals(claim.Owner, owner) || claim.Incarnation != incarnation || !_authoritativeSources.TryGetValue(owner, out provider) || provider.Version != providerVersion)
                throw new InvalidOperationException("An authoritative read view lost its source during confirmed-root validation.");
        }

        public void RegisterAuthoritativeStructureSource(object owner, Func<RuntimeStoreAuthoritativeObject[]> source)
        {
            if (Retired || _store.Retired || !_owners.ContainsKey(owner))
                throw new InvalidOperationException("An authoritative structure source requires an active temporal registration.");
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (_lastSourceVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal authoritative source identity range is exhausted.");
            _structureSources[owner] = (++_lastSourceVersion, source);
            foreach (var pair in _structureClaims)
            {
                if (ReferenceEquals(pair.Value, owner))
                    _requiredStructures[pair.Key] = owner;
            }
        }

        public void UnregisterAuthoritativeStructureSource(object owner) => _structureSources.Remove(owner);

        public uint[] GetAuthoritativeComponentTypeIds(long objectId)
        {
            var types = new HashSet<uint>();
            foreach (var key in _claims.Keys)
            {
                if (key.Item1 == objectId)
                    types.Add(key.Item2);
            }
            foreach (var key in _authoritativeRequired)
            {
                if (key.Item1 == objectId)
                    types.Add(key.Item2);
            }
            var result = new uint[types.Count];
            types.CopyTo(result);
            Array.Sort(result);
            return result;
        }

        public RuntimeStoreAuthoritativeObject[] ResolveAuthoritativeStructure()
        {
            if (Retired || _store.Retired)
                throw new InvalidOperationException("Cannot materialize authoritative structure from a retired temporal slot.");
            var providers = new List<KeyValuePair<object, (ulong Version, Func<RuntimeStoreAuthoritativeObject[]> Source)>>(_structureSources);
            var confirmed = new Dictionary<object, (Func<ulong> Read, ulong Version)>();
            foreach (var provider in providers)
            {
                if (_confirmedVersions.TryGetValue(provider.Key, out var read))
                    confirmed.Add(provider.Key, (read, read()));
            }
            var resolved = new Dictionary<long, RuntimeStoreAuthoritativeObject>();
            foreach (var provider in providers)
            {
                var records = provider.Value.Source() ?? throw new InvalidOperationException("An authoritative structure source returned no records.");
                if (Retired || _store.Retired || !_owners.ContainsKey(provider.Key) || !_structureSources.TryGetValue(provider.Key, out var current) || current.Version != provider.Value.Version)
                    throw new InvalidOperationException("An authoritative structure source retired or changed while materializing structure.");
                foreach (var record in records)
                {
                    if (!_requiredStructures.TryGetValue(record.ObjectId, out var required) || !ReferenceEquals(required, provider.Key) || !IsStructureOwner(provider.Key, record.ObjectId) || record.Value != null && record.Value.InstanceId != record.ObjectId || !resolved.TryAdd(record.ObjectId, record))
                        throw new InvalidOperationException("An authoritative structure source returned an unclaimed, duplicate or mismatched object.");
                }
            }
            foreach (var required in _requiredStructures)
            {
                if (!_structureSources.ContainsKey(required.Value) || !resolved.ContainsKey(required.Key))
                    throw new InvalidOperationException($"Confirmed object {required.Key} is required but its authoritative structure source is unavailable.");
            }
            foreach (var provider in providers)
            {
                if (!_structureSources.TryGetValue(provider.Key, out var current) || current.Version != provider.Value.Version)
                    throw new InvalidOperationException("An authoritative structure source changed during cohort materialization.");
                if (confirmed.TryGetValue(provider.Key, out var root) && root.Read() != root.Version)
                    throw new InvalidOperationException("An authoritative structure source changed its confirmed root during cohort materialization.");
            }
            var result = new RuntimeStoreAuthoritativeObject[resolved.Count];
            resolved.Values.CopyTo(result, 0);
            Array.Sort(result, (left, right) => left.ObjectId.CompareTo(right.ObjectId));
            return result;
        }

        public bool HasAuthoritativeSource(long objectId)
        {
            if (Retired || _store.Retired)
                return false;
            foreach (var key in _authoritativeRequired)
            {
                if (key.Item1 == objectId)
                    return true;
            }
            return false;
        }

        public GameRuntimeComponent ResolveAuthoritativeComponent(long objectId, uint componentTypeId, GameRuntimeComponent current)
        {
            if (Retired || _store.Retired)
                throw new InvalidOperationException("Cannot materialize an authoritative component from a retired temporal slot.");
            var key = (objectId, componentTypeId);
            if (!_claims.TryGetValue(key, out var claim) || !_authoritativeSources.TryGetValue(claim.Owner, out var provider))
            {
                if (_authoritativeRequired.Contains(key))
                    throw new InvalidOperationException($"Confirmed component {objectId}/{componentTypeId} is required but its authoritative source is unavailable.");
                return current;
            }
            var value = provider.Source(objectId, componentTypeId);
            if (Retired || _store.Retired || !_owners.ContainsKey(claim.Owner)
                || !_claims.TryGetValue(key, out var activeClaim) || activeClaim.Incarnation != claim.Incarnation || !ReferenceEquals(activeClaim.Owner, claim.Owner)
                || !_authoritativeSources.TryGetValue(claim.Owner, out var activeProvider) || activeProvider.Version != provider.Version)
                throw new InvalidOperationException("The authoritative schema source retired or changed while materializing a component.");
            if (value != null && current != null && value.GetType() != current.GetType())
                throw new InvalidOperationException($"The authoritative schema source has no matching confirmed component {objectId}/{componentTypeId}.");
            return value;
        }

        public void Release(object owner, long objectId, uint componentTypeId)
        {
            var key = (objectId, componentTypeId);
            if (_claims.TryGetValue(key, out var existing) && ReferenceEquals(existing.Owner, owner))
            {
                _claims.Remove(key);
                _presenceClaims.Remove(key);
                _unpublishedRequiredAdditions.Remove(key);
                InvalidateValidation();
            }
        }

        public void Unregister(object owner)
        {
            InvalidateValidation();
            _owners.Remove(owner);
            _closedOwners.Remove(owner);
            EndPublication(owner);
            _authoritativeSources.Remove(owner);
            _confirmedVersions.Remove(owner);
            _structureSources.Remove(owner);
            var releasedObjects = new List<long>();
            foreach (var claim in _structureClaims)
            {
                if (ReferenceEquals(claim.Value, owner))
                    releasedObjects.Add(claim.Key);
            }
            foreach (var key in releasedObjects)
            {
                _structureClaims.Remove(key);
            }
            var released = new List<(long, uint)>();
            foreach (var claim in _claims)
            {
                if (ReferenceEquals(claim.Value.Owner, owner))
                    released.Add(claim.Key);
            }
            foreach (var key in released)
            {
                _claims.Remove(key);
                _presenceClaims.Remove(key);
                _unpublishedRequiredAdditions.Remove(key);
            }
        }

        public void Retire()
        {
            if (Retired)
                return;
            Retired = true;
            InvalidateValidation();
            var callbacks = new List<Action>(_owners.Values);
            var resources = new List<IDisposable>(_recoveryResources.Values);
            _recoveryResources.Clear();
            _owners.Clear();
            _claims.Clear();
            _closedOwners.Clear();
            _publishingOwner = null;
            _authoritativeSources.Clear();
            _authoritativeRequired.Clear();
            _poisonedClaims.Clear();
            _structureClaims.Clear();
            _presenceClaims.Clear();
            _poisonedStructures.Clear();
            _structureSources.Clear();
            _requiredStructures.Clear();
            _confirmedVersions.Clear();
            _structuralRecoveryOwners.Clear();
            _unpublishedRequiredAdditions.Clear();
            foreach (var callback in callbacks)
            {
                try
                {
                    callback();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
            foreach (var resource in resources)
            {
                try
                {
                    resource.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}
