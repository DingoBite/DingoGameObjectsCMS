using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public static class RuntimePlacementAccess
    {
        public static RuntimePlacementRegistry GetPlacements(this RuntimeSessionLife life)
        {
            // Diagnostics may still query an old life after its owned feature table has been released.
            if (!life.IsCurrent)
                return life.FindFeature<RuntimePlacementRegistry>() ?? new RuntimePlacementRegistry(life);
            return life.GetOrCreateFeature(static owner =>
            {
                var placements = new RuntimePlacementRegistry(owner);
                owner.BeforeResourceRelease(placements.Close);
                return placements;
            });
        }

        internal static RuntimePlacementRegistry FindPlacements(this RuntimeSessionLife life) => life.FindFeature<RuntimePlacementRegistry>();
    }

    public class RuntimePlacementRegistry
    {
        private readonly Dictionary<ulong, RuntimePlacementScope> _scopes = new();
        private readonly Dictionary<GameObject, List<RuntimePlacementBinding>> _views = new();
        private readonly Dictionary<GameObject, List<RuntimePlacementBinding>> _authoringRoots = new();
        private readonly Dictionary<(RuntimeStore, long), List<RuntimePlacementBinding>> _objects = new();
        private ulong _lastScope;
        public readonly RuntimeSessionLife Life;
        public int ScopeCount => _scopes.Count;
        public int BindingCount { get; private set; }

        internal RuntimePlacementRegistry(RuntimeSessionLife life) => Life = life;

        public RuntimePlacementScope OpenScope(string composition)
        {
            if (!Life.IsCurrent)
                throw new InvalidOperationException("Cannot open a placement scope in a retired runtime life.");
            if (string.IsNullOrWhiteSpace(composition))
                throw new ArgumentException("A placement scope requires the authored composition identity.", nameof(composition));
            var scope = new RuntimePlacementScope(this, checked(++_lastScope), composition);
            _scopes.Add(scope.Id, scope);
            return scope;
        }

        public bool TryResolve(RuntimePlacementAddress address, out RuntimePlacementBinding binding) => TryResolve(address, out binding, out _);

        public bool TryResolve(RuntimePlacementAddress address, out RuntimePlacementBinding binding, out int candidates)
        {
            binding = null;
            candidates = 0;
            return Life.IsCurrent && Life.Context.SessionId == address.SessionId && Life.LifeGeneration == address.LifeGeneration && _scopes.TryGetValue(address.ScopeId, out var scope) && scope.TryResolve(address, out binding, out candidates);
        }

        public IReadOnlyList<RuntimePlacementBinding> Find(GameObject view) => view != null && Life.IsCurrent ? Find(_views, view, out _) : Array.Empty<RuntimePlacementBinding>();

        internal IReadOnlyList<RuntimePlacementBinding> FindAuthoring(GameObject root) => root != null && Life.IsCurrent ? Find(_authoringRoots, root, out _) : Array.Empty<RuntimePlacementBinding>();

        public IReadOnlyList<RuntimePlacementBinding> Find(RuntimeStore store, long objectId) => Find(store, objectId, out _);

        public IReadOnlyList<RuntimePlacementBinding> Find(RuntimeStore store, long objectId, out int candidates)
        {
            candidates = 0;
            return store != null && Life.IsCurrent ? Find(_objects, (store, objectId), out candidates) : Array.Empty<RuntimePlacementBinding>();
        }

        internal void Add(RuntimePlacementBinding binding)
        {
            if (!ReferenceEquals(binding.View, null))
                Add(_views, binding.View, binding);
            if (!ReferenceEquals(binding.AuthoringRoot, null))
                Add(_authoringRoots, binding.AuthoringRoot, binding);
            AddSource(binding);
            BindingCount++;
        }

        internal void AddSource(RuntimePlacementBinding binding)
        {
            if (binding.Source.HasObject)
                Add(_objects, (binding.Source.Store, binding.Source.ObjectId), binding);
        }

        internal void Remove(RuntimePlacementBinding binding)
        {
            if (!ReferenceEquals(binding.View, null))
                Remove(_views, binding.View, binding);
            if (!ReferenceEquals(binding.AuthoringRoot, null))
                Remove(_authoringRoots, binding.AuthoringRoot, binding);
            if (binding.Source.HasObject)
                Remove(_objects, (binding.Source.Store, binding.Source.ObjectId), binding);
            BindingCount--;
        }

        internal void RemoveScope(RuntimePlacementScope scope) => _scopes.Remove(scope.Id);

        internal void Close(List<Exception> failures)
        {
            foreach (var scope in new List<RuntimePlacementScope>(_scopes.Values))
            {
                RuntimeSessionCleanup.Run(failures, scope.Dispose);
            }
        }

        private static IReadOnlyList<RuntimePlacementBinding> Find<TKey>(Dictionary<TKey, List<RuntimePlacementBinding>> index, TKey key, out int candidates)
        {
            candidates = 0;
            if (!index.TryGetValue(key, out var entries))
                return Array.Empty<RuntimePlacementBinding>();
            candidates = entries.Count;
            return entries.FindAll(binding => binding.IsCurrent);
        }

        private static void Add<TKey>(Dictionary<TKey, List<RuntimePlacementBinding>> index, TKey key, RuntimePlacementBinding binding)
        {
            if (!index.TryGetValue(key, out var entries))
                index.Add(key, entries = new List<RuntimePlacementBinding>());
            entries.Add(binding);
        }

        private static void Remove<TKey>(Dictionary<TKey, List<RuntimePlacementBinding>> index, TKey key, RuntimePlacementBinding binding)
        {
            var entries = index[key];
            entries.Remove(binding);
            if (entries.Count == 0)
                index.Remove(key);
        }
    }
}
