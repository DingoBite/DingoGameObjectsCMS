using System;
using System.Collections.Generic;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    /// <summary>Exact slot lifetime and exclusive enrolled component claims, independent of resettable slot numbers.</summary>
    public class RuntimeStoreTemporalOwnership
    {
        private readonly RuntimeStore _store;
        private readonly Dictionary<object, Action> _owners = new();
        private readonly Dictionary<(long, uint), object> _claims = new();

        public bool Retired { get; private set; }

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
            if (_claims.TryGetValue(key, out var existing))
                return ReferenceEquals(existing, owner);
            _claims.Add(key, owner);
            return true;
        }

        public void Release(object owner, long objectId, uint componentTypeId)
        {
            var key = (objectId, componentTypeId);
            if (_claims.TryGetValue(key, out var existing) && ReferenceEquals(existing, owner))
                _claims.Remove(key);
        }

        public void Unregister(object owner)
        {
            _owners.Remove(owner);
            var released = new List<(long, uint)>();
            foreach (var claim in _claims)
            {
                if (ReferenceEquals(claim.Value, owner))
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
