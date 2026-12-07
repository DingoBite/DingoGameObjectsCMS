using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public class RuntimePlacementScope : IDisposable
    {
        private readonly Dictionary<(string, string), RuntimePlacementBinding> _entries = new();
        private readonly HashSet<(string, string)> _preparing = new();
        private ulong _lastBinding;
        private bool _closed;
        public readonly RuntimePlacementRegistry Registry;
        public readonly ulong Id;
        public readonly string Composition;
        public RuntimeSessionLife Life => Registry.Life;
        public bool IsCurrent => !_closed && Life.IsCurrent;
        public int Count => _entries.Count;

        internal RuntimePlacementScope(RuntimePlacementRegistry registry, ulong id, string composition)
        {
            Registry = registry;
            Id = id;
            Composition = composition;
        }

        /// <summary>Registers an already prepared source. On failure any release callback remains with its caller. Use TryPrepare to allocate resources exactly once on first registration.</summary>
        public bool TryBind<TPolicy>(string authoredId, GameObject view, RuntimePlacementSource source, out RuntimePlacementBinding binding, out string reason, GameAssetAuthoring authoring = null)
        {
            var role = RuntimePlacementPolicy<TPolicy>.Role;
            if (!TrySelect(authoredId, role, view, out binding, out reason))
                return false;
            if (binding == null)
                return TryRegister(NextAddress(authoredId, role), view, source, out binding, out reason, authoring);
            if ((authoring == null || binding.Authoring == authoring) && binding.Source.Matches(source) && (source.Release == null || source.Release == binding.Source.Release))
                return true;
            binding = null;
            reason = $"Placement '{authoredId}' already has a different '{role}' source or authoring root. Release its lease before rebinding.";
            return false;
        }

        public bool TryPrepare(string authoredId, GameObject view, IRuntimePlacementSpawner spawner, out RuntimePlacementBinding binding, out string reason)
        {
            return TryPrepare(authoredId, view, spawner, out binding, out reason, out _);
        }

        internal bool TryPrepare(string authoredId, GameObject view, IRuntimePlacementSpawner spawner, out RuntimePlacementBinding binding, out string reason, out bool added)
        {
            added = false;
            var role = spawner == null ? null : RuntimePlacementPolicyAttribute.GetRole(spawner.GetType());
            if (!TrySelect(authoredId, role, view, out binding, out reason))
                return false;
            if (binding != null)
                return true;
            var address = NextAddress(authoredId, role);
            var key = (authoredId, role);
            _preparing.Add(key);
            try
            {
                if (!spawner.TryPrepare(new RuntimePlacementRequest(this, address, view), out var source, out reason))
                {
                    reason = $"{Composition}/{authoredId} ({role}): {reason}";
                    return false;
                }
                if (!TryRegister(address, view, source, out binding, out reason))
                {
                    source.Release?.Invoke();
                    return false;
                }
                added = true;
                return true;
            }
            finally
            {
                _preparing.Remove(key);
            }
        }

        public RuntimePlacementPreparation BeginPreparation() => new(this);

        internal bool TryResolve(RuntimePlacementAddress address, out RuntimePlacementBinding binding, out int candidates)
        {
            candidates = _entries.TryGetValue((address.AuthoredId, address.Role), out binding) ? 1 : 0;
            if (candidates != 0 && binding.Address.BindingId == address.BindingId && binding.IsCurrent)
                return true;
            binding = null;
            return false;
        }

        internal void Remove(RuntimePlacementBinding binding)
        {
            _entries.Remove((binding.Address.AuthoredId, binding.Address.Role));
            Registry.Remove(binding);
        }

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            Registry.RemoveScope(this);
            var failures = new List<Exception>();
            var entries = new List<RuntimePlacementBinding>(_entries.Values);
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                RuntimeSessionCleanup.Run(failures, entries[i].Dispose);
            }
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }

        private bool TrySelect(string authoredId, string role, GameObject view, out RuntimePlacementBinding binding, out string reason)
        {
            binding = null;
            reason = null;
            if (!IsCurrent)
                reason = "The placement scope or its runtime life has closed.";
            else if (string.IsNullOrWhiteSpace(authoredId) || string.IsNullOrWhiteSpace(role))
                reason = "An authored identity and a declared placement policy role are required.";
            else if (!ReferenceEquals(view, null) && view == null)
                reason = "The placement view was destroyed.";
            else if (_preparing.Contains((authoredId, role)))
                reason = "This placement is already being prepared.";
            else if (_entries.TryGetValue((authoredId, role), out var existing))
            {
                if (existing.IsCurrent && existing.View == view)
                    binding = existing;
                else
                    reason = "The authored identity and role are already registered by another or expired placement.";
            }
            if (reason == null)
                return true;
            reason = $"{Composition}/{authoredId} ({role}): {reason}";
            return false;
        }

        private RuntimePlacementAddress NextAddress(string authoredId, string role) => new(Life.Context.SessionId, Life.LifeGeneration, Id, checked(++_lastBinding), authoredId, role);

        private bool TryRegister(RuntimePlacementAddress address, GameObject view, RuntimePlacementSource source, out RuntimePlacementBinding binding, out string reason, GameAssetAuthoring authoring = null)
        {
            binding = null;
            if (!IsCurrent || !ReferenceEquals(view, null) && view == null)
            {
                reason = $"Placement '{address.AuthoredId}' retired during preparation.";
                return false;
            }
            if (authoring == null && view != null)
                view.TryGetComponent(out authoring);
            var next = new RuntimePlacementBinding(this, address, view, authoring);
            if (!next.TrySetSource(source, out reason))
            {
                reason = $"{Composition}/{address.AuthoredId} ({address.Role}): {reason}";
                return false;
            }
            _entries.Add((address.AuthoredId, address.Role), next);
            Registry.Add(next);
            binding = next;
            return true;
        }
    }

    static class RuntimePlacementPolicy<T>
    {
        // static: type metadata — an attribute declaration is immutable across runtime sessions.
        public static readonly string Role = RuntimePlacementPolicyAttribute.GetRole(typeof(T));
    }
}
