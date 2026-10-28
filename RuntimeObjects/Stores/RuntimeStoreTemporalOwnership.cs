using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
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
        private ulong _lastClaimIncarnation;
        private ulong _lastSourceVersion;
        private object _publishingOwner;

        public bool Retired { get; private set; }
        public bool HasClosedWrites => _closedOwners.Count != 0 || _poisonedClaims.Count != 0;

        public RuntimeStoreTemporalOwnership(RuntimeStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            Retired = store.Retired;
        }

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
            if (_poisonedClaims.ContainsKey(key))
                return false;
            if (_claims.TryGetValue(key, out var existing))
                return ReferenceEquals(existing.Owner, owner);
            if (_lastClaimIncarnation == ulong.MaxValue)
                throw new InvalidOperationException("Temporal component claim identity range is exhausted.");
            _claims.Add(key, (owner, ++_lastClaimIncarnation, 0));
            if (_authoritativeSources.ContainsKey(owner))
                _authoritativeRequired.Add(key);
            return true;
        }

        public RuntimeStoreWriteResult CheckWrite(long objectId, uint? componentTypeId)
        {
            if (Retired || _store.Retired)
                return RuntimeStoreWriteResult.Retired;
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
        }

        public bool IsRecoveryFailed(object owner)
        {
            foreach (var failedOwner in _poisonedClaims.Values)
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
        }

        public void RegisterAuthoritativeSource(object owner, Func<long, uint, GameRuntimeComponent> source)
        {
            if (Retired || _store.Retired || !_owners.ContainsKey(owner))
                throw new InvalidOperationException("An authoritative schema source requires an active temporal registration.");
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (_lastSourceVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal authoritative source identity range is exhausted.");
            _authoritativeSources[owner] = (++_lastSourceVersion, source);
            foreach (var pair in _claims)
            {
                if (ReferenceEquals(pair.Value.Owner, owner))
                    _authoritativeRequired.Add(pair.Key);
            }
        }

        public void UnregisterAuthoritativeSource(object owner) => _authoritativeSources.Remove(owner);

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
            if (value == null || current != null && value.GetType() != current.GetType())
                throw new InvalidOperationException($"The authoritative schema source has no matching confirmed component {objectId}/{componentTypeId}.");
            return value;
        }

        public void Release(object owner, long objectId, uint componentTypeId)
        {
            var key = (objectId, componentTypeId);
            if (_claims.TryGetValue(key, out var existing) && ReferenceEquals(existing.Owner, owner))
                _claims.Remove(key);
        }

        public void Unregister(object owner)
        {
            _owners.Remove(owner);
            _closedOwners.Remove(owner);
            EndPublication(owner);
            _authoritativeSources.Remove(owner);
            var released = new List<(long, uint)>();
            foreach (var claim in _claims)
            {
                if (ReferenceEquals(claim.Value.Owner, owner))
                    released.Add(claim.Key);
            }
            foreach (var key in released)
            {
                _claims.Remove(key);
            }
        }

        public void Retire()
        {
            if (Retired)
                return;
            Retired = true;
            var callbacks = new List<Action>(_owners.Values);
            _owners.Clear();
            _claims.Clear();
            _closedOwners.Clear();
            _publishingOwner = null;
            _authoritativeSources.Clear();
            _authoritativeRequired.Clear();
            _poisonedClaims.Clear();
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
        }
    }
}
