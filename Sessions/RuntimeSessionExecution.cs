using System;
using System.Collections.Generic;
using Bind;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.Sessions
{
    public sealed class RuntimeSessionExecution
    {
        private readonly RuntimeStoreRegistry _stores;
        private readonly Bind<RuntimeExecutionState> _state = new();
        private readonly Bind<RuntimeExecutionPhase> _phase = new();
        private readonly Bind<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> _activeStores = new();
        private readonly RuntimeExecutionRole _executionRole;
        private bool _replicaReady;
        private bool _disposed;

        public IReadonlyBind<RuntimeExecutionState> State => _state;
        public IReadonlyBind<RuntimeExecutionPhase> Phase => _phase;
        public IReadonlyBind<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> ActiveStores => _activeStores;
        public RuntimeExecutionState Current => _state.V;
        public StoreRealm ReadRealm => _state.V.ReadRealm;
        public StoreRealm WriteRealm => _state.V.WriteRealm;
        public bool CanMutateStores => _state.V.CanMutateStores;
        public bool IsReplicaReady => _state.V.IsReplicaReady;

        internal RuntimeSessionExecution(RuntimeStoreRegistry stores, RuntimeExecutionRole role)
        {
            ValidateRole(role);
            _stores = stores;
            _executionRole = role;
            _stores.ServerStores.AddListener(OnServerStoresChanged);
            _stores.ClientStores.AddListener(OnClientStoresChanged);
            RefreshState();
        }

        public void SetReplicaReady(bool ready)
        {
            ThrowIfDisposed();
            _replicaReady = _executionRole == RuntimeExecutionRole.ClientReplica && ready;
            RefreshState();
        }

        public RuntimeStore GetActiveStore(FixedString32Bytes id)
        {
            TryGetActiveStore(id, out var store);
            return store;
        }

        public bool TryGetActiveStore(FixedString32Bytes id, out RuntimeStore store)
        {
            var stores = _activeStores.V;
            if (stores != null && stores.TryGetValue(id, out store))
                return true;

            store = null;
            return false;
        }

        internal void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _stores.ServerStores.RemoveListener(OnServerStoresChanged);
            _stores.ClientStores.RemoveListener(OnClientStoresChanged);
            _state.RemoveAllListeners();
            _phase.RemoveAllListeners();
            _activeStores.RemoveAllListeners();
        }

        private void OnServerStoresChanged(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> _)
        {
            if (!_disposed && _state.V.ReadRealm == StoreRealm.Server)
                RefreshState();
        }

        private void OnClientStoresChanged(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> _)
        {
            if (!_disposed && _state.V.ReadRealm == StoreRealm.Client)
                RefreshState();
        }

        private void RefreshState()
        {
            var phase = ResolvePhase(_executionRole, _replicaReady);
            var stableRole = ResolveStableRole(phase);
            var readRealm = ResolveReadRealm(phase);
            var writeRealm = ResolveWriteRealm(phase);
            var canMutateStores = ResolveCanMutateStores(phase);
            var isReplicaReady = phase == RuntimeExecutionPhase.ClientReplicaReady;
            var activeStores = readRealm == StoreRealm.Server ? _stores.ServerStores.V : _stores.ClientStores.V;


            _state.V = new RuntimeExecutionState(phase, stableRole, readRealm, writeRealm, canMutateStores, isReplicaReady);
            _phase.V = phase;
            _activeStores.V = activeStores;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionExecution));
        }

        private static RuntimeExecutionPhase ResolvePhase(RuntimeExecutionRole role, bool replicaReady)
        {
            return role switch
            {
                RuntimeExecutionRole.OfflineAuthoritative => RuntimeExecutionPhase.OfflineAuthoritative,
                RuntimeExecutionRole.ServerAuthoritative => RuntimeExecutionPhase.ServerAuthoritative,
                RuntimeExecutionRole.HostAuthoritative => RuntimeExecutionPhase.HostAuthoritative,
                RuntimeExecutionRole.ClientReplica => replicaReady ? RuntimeExecutionPhase.ClientReplicaReady : RuntimeExecutionPhase.ClientConnectingReplica,
                _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown runtime execution role."),
            };
        }

        private static void ValidateRole(RuntimeExecutionRole role)
        {
            switch (role)
            {
                case RuntimeExecutionRole.OfflineAuthoritative:
                case RuntimeExecutionRole.ServerAuthoritative:
                case RuntimeExecutionRole.HostAuthoritative:
                case RuntimeExecutionRole.ClientReplica:
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown runtime execution role.");
            }
        }

        private static RuntimeExecutionRole ResolveStableRole(RuntimeExecutionPhase phase)
        {
            return phase switch
            {
                RuntimeExecutionPhase.ServerAuthoritative => RuntimeExecutionRole.ServerAuthoritative,
                RuntimeExecutionPhase.HostAuthoritative => RuntimeExecutionRole.HostAuthoritative,
                RuntimeExecutionPhase.ClientConnectingReplica => RuntimeExecutionRole.ClientReplica,
                RuntimeExecutionPhase.ClientReplicaReady => RuntimeExecutionRole.ClientReplica,
                _ => RuntimeExecutionRole.OfflineAuthoritative,
            };
        }

        private static StoreRealm ResolveReadRealm(RuntimeExecutionPhase phase)
        {
            return phase switch
            {
                RuntimeExecutionPhase.ClientConnectingReplica => StoreRealm.Client,
                RuntimeExecutionPhase.ClientReplicaReady => StoreRealm.Client,
                _ => StoreRealm.Server,
            };
        }

        private static StoreRealm ResolveWriteRealm(RuntimeExecutionPhase phase)
        {
            return phase switch
            {
                RuntimeExecutionPhase.ClientConnectingReplica => StoreRealm.Client,
                RuntimeExecutionPhase.ClientReplicaReady => StoreRealm.Client,
                _ => StoreRealm.Server,
            };
        }

        private static bool ResolveCanMutateStores(RuntimeExecutionPhase phase)
        {
            return phase != RuntimeExecutionPhase.ClientConnectingReplica && phase != RuntimeExecutionPhase.ClientReplicaReady;
        }
    }
}
