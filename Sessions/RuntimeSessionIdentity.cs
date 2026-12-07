using System;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public sealed class RuntimeSessionIdentity
    {
        private RuntimeDeterministicIdentityAllocator _allocator;
        private bool _disposed;

        public bool HasDeterministicSession => _allocator != null;

        public RuntimeDeterministicIdentityState State =>
            _allocator?.State ?? throw new InvalidOperationException("No deterministic runtime identity session is active.");

        internal RuntimeSessionIdentity(RuntimeDeterministicIdentityState? state)
        {
            if (state.HasValue)
                Restore(state.Value);
        }

        public Hash128 Next()
        {
            ThrowIfDisposed();
            return _allocator?.Next() ?? IdUtils.NewHash128FromGuid();
        }

        public void Restore(in RuntimeDeterministicIdentityState state)
        {
            ThrowIfDisposed();
            var next = new RuntimeDeterministicIdentityAllocator(state.Seed, state.Scope, state.NextSequence);
            var previous = _allocator;
            _allocator = next;
            previous?.Dispose();
        }

        internal void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var previous = _allocator;
            _allocator = null;
            previous?.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionIdentity));
        }
    }
}
