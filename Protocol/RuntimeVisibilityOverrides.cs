using System;
using System.Collections.Generic;
using DingoGameObjectsCMS;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;

namespace DingoGameObjectsCMS.Protocol
{
    public sealed class RuntimeVisibilityOverrides : IDisposable
    {
        private readonly RuntimeStoreNetServer _server;
        private readonly HashSet<VisibilityKey> _hidden = new();
        private bool _disposed;

        public RuntimeVisibilityOverrides(RuntimeStoreNetServer server)
        {
            _server = server
                              ?? throw new ArgumentNullException(nameof(server));
            _server.ConnectionRemoved += ClearConnection;
        }

        public bool IsVisible(int connectionId, RuntimeStore store, long objectId)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));

            var storeReference = new NetStoreRef(store.Id, store.StoreGeneration);
            return !_hidden.Contains(new VisibilityKey(connectionId, storeReference, objectId));
        }

        public RuntimeInterestRefreshResult SetVisible(
            int connectionId,
            in NetObjectRef objectReference,
            bool visible)
        {
            ThrowIfDisposed();
            if (!objectReference.IsValid)
                throw new ArgumentException("Visibility override requires a valid network object reference.", nameof(objectReference));
            if (!_server.TryGetAuthoritativeStore(objectReference.Store, out var store)
                || store == null
                || !store.TryTakeRO(objectReference.ObjectId, out _))
            {
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.InvalidStore,
                    detail: $"Visibility override references inactive object '{objectReference}'.");
            }

            var key = new VisibilityKey(connectionId, objectReference.Store, objectReference.ObjectId);
            var wasHidden = _hidden.Contains(key);
            var shouldHide = !visible;
            if (wasHidden == shouldHide)
            {
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.NoChange,
                    detail: $"Visibility of '{objectReference}' is already {(visible ? "visible" : "hidden")}.");
            }

            if (shouldHide)
                _hidden.Add(key);
            else
                _hidden.Remove(key);

            var result = _server.RefreshInterest(connectionId, objectReference.Store);
            if (result.Status == RuntimeInterestRefreshStatus.InvalidProjection
                || result.Status == RuntimeInterestRefreshStatus.InvalidStore)
            {
                Restore(key, wasHidden);
            }

            return result;
        }

        public RuntimeInterestRefreshResult RefreshInterest(
            int connectionId,
            in NetStoreRef store)
        {
            ThrowIfDisposed();
            return _server.RefreshInterest(connectionId, store);
        }

        public int RefreshInterest(int connectionId)
        {
            ThrowIfDisposed();
            return _server.RefreshInterest(connectionId);
        }

        public int RefreshInterestAll()
        {
            ThrowIfDisposed();
            return _server.RefreshInterestAll();
        }

        public void ClearConnection(int connectionId)
        {
            _hidden.RemoveWhere(value => value.ConnectionId == connectionId);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _server.ConnectionRemoved -= ClearConnection;
            _hidden.Clear();
        }

        private void Restore(in VisibilityKey key, bool hidden)
        {
            if (hidden)
                _hidden.Add(key);
            else
                _hidden.Remove(key);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeVisibilityOverrides));
        }

        private readonly struct VisibilityKey : IEquatable<VisibilityKey>
        {
            public readonly int ConnectionId;
            public readonly NetStoreRef Store;
            public readonly long ObjectId;

            public VisibilityKey(int connectionId, NetStoreRef store, long objectId)
            {
                ConnectionId = connectionId;
                Store = store;
                ObjectId = objectId;
            }

            public bool Equals(VisibilityKey other)
            {
                return ConnectionId == other.ConnectionId
                       && Store == other.Store
                       && ObjectId == other.ObjectId;
            }

            public override bool Equals(object value)
            {
                return value is VisibilityKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(ConnectionId, Store, ObjectId);
            }
        }
    }
}
