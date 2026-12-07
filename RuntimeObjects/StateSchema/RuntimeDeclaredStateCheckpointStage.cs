using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    public readonly struct RuntimeDeclaredStateObject
    {
        public readonly GameRuntimeObject Value;
        public readonly RuntimeStateAddress Address;

        public RuntimeDeclaredStateObject(GameRuntimeObject value, RuntimeStateAddress address)
        {
            Value = value;
            Address = address;
        }
    }

    public class RuntimeDeclaredStateCheckpointStage : IDisposable
    {
        private readonly RuntimeSessionLife _life;
        private readonly RuntimeStoreRegistry _registry;
        private readonly IReadOnlyDictionary<FixedString32Bytes, StoreNetDir> _directions;
        private readonly Dictionary<FixedString32Bytes, RuntimeStore> _byId;
        private bool _ready;
        private bool _disposed;

        public IReadOnlyList<RuntimeStore> Stores { get; }
        public bool IsPublished { get; private set; }

        internal RuntimeDeclaredStateCheckpointStage(RuntimeSessionLife life, RuntimeStore[] stores, IReadOnlyDictionary<FixedString32Bytes, StoreNetDir> directions)
        {
            _life = life;
            _registry = life.Context.Stores;
            _directions = directions;
            Stores = Array.AsReadOnly(stores);
            _byId = stores.ToDictionary(store => store.Id);
        }

        public bool TryTakeStore(FixedString32Bytes storeId, out RuntimeStore store)
        {
            ThrowIfDisposed();
            return _byId.TryGetValue(storeId, out store);
        }

        public RuntimeStore TakeStore(FixedString32Bytes storeId)
        {
            if (TryTakeStore(storeId, out var store))
                return store;

            throw new InvalidOperationException($"Declared checkpoint has no prepared Store '{storeId}'.");
        }

        public void Publish(bool beginNewLife = true)
        {
            ThrowIfDisposed();
            if (IsPublished)
                throw new InvalidOperationException("Declared checkpoint stage is already published.");
            if (!_ready)
                throw new InvalidOperationException("Declared checkpoint stage has not been validated and finalized.");
            if (!_life.IsCurrent)
                throw new OperationCanceledException("The runtime life ended before declared checkpoint publication.");

            try
            {
                _registry.PublishPreparedRestoreStores(Stores, _directions, replaceRealm: false, beginNewLife: beginNewLife);
            }
            finally
            {
                // Publication can commit before an observer throws. Preserve the committed cohort in that case.
                IsPublished = Stores.All(store => _registry.TryGetRuntimeStore(store.Id, store.Realm, out var current) && ReferenceEquals(current, store));
            }
        }

        internal void MarkReady() => _ready = true;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (!IsPublished)
                Abort(Stores);
        }

        internal static void Abort(IReadOnlyList<RuntimeStore> stores)
        {
            var failures = new List<Exception>();
            foreach (var store in stores)
            {
                if (store != null)
                    RuntimeSessionCleanup.Run(failures, store.Retire);
            }

            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeDeclaredStateCheckpointStage));
        }
    }
}
