using System;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public class RuntimePlacementBinding : IDisposable
    {
        private GameRuntimeObject _captured;
        private bool _released;
        public readonly RuntimePlacementAddress Address;
        public readonly RuntimePlacementScope Scope;
        public GameObject View { get; private set; }
        public GameAssetAuthoring Authoring { get; private set; }
        public GameObject AuthoringRoot { get; private set; }
        public RuntimePlacementSource Source { get; private set; }
        public RuntimeStoreHandle StoreHandle { get; private set; }

        public bool IsCurrent => !_released && Scope.IsCurrent && (ReferenceEquals(View, null) || View != null) && (!Source.HasObject || StoreHandle.TryResolve(Scope.Life.Context, out var store) && store.TryTakeRO(Source.ObjectId, out var current) && ReferenceEquals(current, _captured));

        internal RuntimePlacementBinding(RuntimePlacementScope scope, RuntimePlacementAddress address, GameObject view, GameAssetAuthoring authoring)
        {
            Scope = scope;
            Address = address;
            View = view;
            Authoring = authoring;
            AuthoringRoot = authoring != null ? authoring.gameObject : null;
        }

        internal bool TrySetSource(RuntimePlacementSource source, out string reason)
        {
            reason = null;
            RuntimeStoreHandle handle = default;
            GameRuntimeObject captured = null;
            if (source.HasObject)
            {
                if (!Scope.Life.Context.TryCreateStoreHandle(source.Store, out handle) || !source.Store.TryTakeRO(source.ObjectId, out captured))
                    reason = $"The target GRO {source.ObjectId} is unavailable in the owning Store and life.";
            }
            else if ((source.Ownership != RuntimePlacementOwnership.Pending && source.Ownership != RuntimePlacementOwnership.Local) || source.Store != null || source.ObjectId != 0)
                reason = "A placement needs a live GRO, a pending source, or an explicitly local policy.";
            if (reason != null)
                return false;
            Source = source;
            _captured = captured;
            StoreHandle = handle;
            return true;
        }

        public bool TryAttach(RuntimePlacementSource source, out string reason)
        {
            if (!IsCurrent || Source.Ownership != RuntimePlacementOwnership.Pending || !source.HasObject)
            {
                reason = "Only a current pending placement can attach a domain source.";
                return false;
            }
            var previousCleanup = Source.Release;
            if (!TrySetSource(source, out reason))
                return false;
            Scope.Registry.AddSource(this);
            previousCleanup?.Invoke();
            return true;
        }

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            Scope.Remove(this);
            var cleanup = Source.Release;
            Source = default;
            StoreHandle = default;
            View = null;
            Authoring = null;
            AuthoringRoot = null;
            _captured = null;
            cleanup?.Invoke();
        }
    }
}
