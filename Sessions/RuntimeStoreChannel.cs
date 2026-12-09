using System;
using System.Collections.Generic;
using Bind;
using DingoGameObjectsCMS;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public class RuntimeStoreChannel : IDisposable
    {
        private readonly Bind<RuntimeStore> _activeStore;
        private IReadonlyBind<RuntimeStore> _activeSource;
        private Action<RuntimeStore> _activeSourceChanged;
        private Action<RuntimeStore> _storeChanged;
        private Action<RuntimeStoreLifecycleChange> _lifecycleChanged;
        private RuntimeSessionLife _life;
        private RuntimeStoreRegistry _registry;
        private ulong _attemptVersion;
        private RuntimeStore _authoritativeStore;
        private RuntimeStore _ownedStore;
        private RuntimeStore _replicaStore;
        private RuntimeStore _notifiedReplica;
        private Action<RuntimeStoreDirtyPublish> _replicaDirtyPublish;
        private ulong _replicaBindingVersion;
        private ulong _replicaPublishVersion;
        private uint _generation;
        private bool _prepared;
        private bool _isHost;
        private bool _stopping;
        private bool _clearing;
        private bool _seedComplete;
        private bool _adoptingRestoredStore;
        private bool _replicaNotificationsEnabled;

        public readonly FixedString32Bytes StoreId;
        public readonly IReadonlyBind<RuntimeStore> Store;

        public event Action<RuntimeStore> AuthoritativeStoreCreated;
        public event Action<RuntimeStore> ReplicaSynchronized;

        public RuntimeSessionLife Life => _life;
        public RuntimeStore AuthoritativeStore => _authoritativeStore;
        public uint Generation => _generation;
        public bool SeedComplete => _seedComplete;
        private bool IsPreparedCurrent => _prepared && _life?.IsCurrent == true;
        public bool IsAuthoritativeReady => IsPreparedCurrent && !_stopping && _seedComplete && _authoritativeStore != null && !_authoritativeStore.Retired && _authoritativeStore.StoreGeneration == _generation;
        public bool IsReplicaReady => IsCurrentReplica(_replicaStore, _replicaBindingVersion);

        public RuntimeStoreChannel(FixedString32Bytes storeId)
        {
            StoreId = storeId;
            _activeStore = new Bind<RuntimeStore>(equalityCheck: true);
            Store = _activeStore;
        }

#if UNITY_EDITOR
        // Editor fixtures can control when their source publishes the owned Store.
        public RuntimeStoreChannel(FixedString32Bytes storeId, IReadonlyBind<RuntimeStore> store)
        {
            StoreId = storeId;
            Store = store;
        }
#endif

        public bool TryPrepareAttempt(bool isHost, RuntimeSessionLife life)
        {
            if (_prepared || life?.IsCurrent != true)
                return false;

            var registry = life.Context.Stores;
            if (FindStore(registry, StoreId, StoreRealm.Server) != null || FindStore(registry, StoreId, StoreRealm.Client) != null)
                return false;

            return PrepareAttempt(isHost, life, registry, null);
        }

        public bool TryAdoptRestoredAuthority(RuntimeSessionLife life)
        {
            if (_prepared || life?.IsCurrent != true)
                return false;

            var registry = life.Context.Stores;
            var restored = FindStore(registry, StoreId, StoreRealm.Server);
            if (restored?.HasFinalizedRestoreSnapshot != true || restored.Retired || FindStore(registry, StoreId, StoreRealm.Client) != null || !ReferenceEquals(registry.ActiveBind(StoreId).V, restored))
                return false;
            if (!life.Context.TryCreateStoreHandle(restored, out _))
                return false;

            return PrepareAttempt(true, life, registry, restored);
        }

        private bool PrepareAttempt(bool isHost, RuntimeSessionLife life, RuntimeStoreRegistry registry, RuntimeStore restored)
        {
            _life = life;
            _registry = registry;
            _isHost = isHost;
            _authoritativeStore = restored;
            _ownedStore = restored;
            _generation = restored?.StoreGeneration ?? 0;
            _seedComplete = restored != null;
            _adoptingRestoredStore = restored != null;
            _prepared = true;
            _stopping = false;
            var attemptVersion = ++_attemptVersion;
            try
            {
                SubscribeLifecycle(attemptVersion);
                _storeChanged = store =>
                {
                    if (OwnsCurrentAttempt(attemptVersion))
                        OnStoreChanged(store);
                };
                Store.AddListener(_storeChanged);
                if (_activeStore != null)
                    BindActiveSource(registry.ActiveBind(StoreId), attemptVersion);
                if (OwnsCurrentAttempt(attemptVersion) && (restored == null || ReferenceEquals(Store.V, restored)))
                {
                    life.Domains.Attach(new ChannelLifetime(this, attemptVersion));
                    _adoptingRestoredStore = false;
                    return true;
                }
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            if (_attemptVersion == attemptVersion)
                StopAttempt();
            return false;
        }

        public bool TryCreateAuthoritativeStore()
        {
            if (!IsPreparedCurrent || !_isHost || _stopping || _authoritativeStore != null || FindStore(_registry, StoreId, StoreRealm.Server) != null)
                return false;

            var registry = _registry;
            var attemptVersion = _attemptVersion;
            RuntimeStore store;
            try
            {
                store = registry.GetOrAddRuntimeStore(StoreId, StoreNetDir.S2C, StoreRealm.Server);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                // The registry can report a binding observer failure after the Store was committed.
                if (_attemptVersion == attemptVersion)
                    _ownedStore = FindStore(registry, StoreId, StoreRealm.Server);
                return false;
            }
            if (!OwnsCurrentAttempt(attemptVersion))
            {
                RunCleanup(() => RemoveOwnedStore(registry, store));
                return false;
            }
            _authoritativeStore = store;
            _ownedStore = _authoritativeStore;
            _generation = _authoritativeStore.StoreGeneration;
            return true;
        }

        public bool OwnsAuthoritativeStore(RuntimeStore store) => OwnsCurrentAuthoritativeStore(store, _attemptVersion) && store.StoreGeneration == _generation;

        public bool IsAuthoritativeReadyFor(RuntimeStore store) => IsAuthoritativeReady && ReferenceEquals(_authoritativeStore, store);

        public void SeedAuthoritativeStore()
        {
            if (_authoritativeStore?.HasFinalizedRestoreSnapshot == true)
                return;

            var attemptVersion = _attemptVersion;
            var store = _authoritativeStore;
            var callbacks = AuthoritativeStoreCreated;
            if (callbacks != null)
            {
                foreach (Action<RuntimeStore> callback in callbacks.GetInvocationList())
                {
                    if (!OwnsCurrentAuthoritativeStore(store, attemptVersion))
                        return;
                    callback(store);
                }
            }
            if (OwnsCurrentAuthoritativeStore(store, attemptVersion))
                _seedComplete = true;
        }

        public bool TryGetStoreHandle(out RuntimeStoreHandle handle)
        {
            handle = default;
            var life = _life;
            var store = _ownedStore;
            return IsPreparedCurrent && !_stopping && store != null && store.StoreGeneration == _generation && ReferenceEquals(Store.V, store) && life.Context.TryCreateStoreHandle(store, out handle);
        }

        public bool TryBindReplica()
        {
            var store = FindStore(_registry, StoreId, StoreRealm.Client);
            if (!IsPreparedCurrent || _isHost || _stopping || store == null || !ReferenceEquals(Store.V, store) || store.Retired || _generation != 0 && _generation != store.StoreGeneration)
            {
                DetachReplica();
                return false;
            }

            _generation = store.StoreGeneration;
            _ownedStore = store;
            if (!ReferenceEquals(_replicaStore, store))
            {
                DetachReplica();
                _replicaStore = store;
                _replicaPublishVersion = store.DirtyPublishVersion;
                var bindingVersion = _replicaBindingVersion;
                _replicaDirtyPublish = publish => OnReplicaDirtyPublish(store, bindingVersion, publish);
                store.DirtyPublishCompleted += _replicaDirtyPublish;
            }
            if (_replicaNotificationsEnabled)
                NotifyReplicaSynchronized();
            return IsReplicaReady;
        }

        public void NotifyReplicaSynchronized()
        {
            var store = _replicaStore;
            var bindingVersion = _replicaBindingVersion;
            if (!IsCurrentReplica(store, bindingVersion))
                return;
            _replicaNotificationsEnabled = true;
            if (ReferenceEquals(_notifiedReplica, store))
                return;
            _notifiedReplica = store;
            _replicaPublishVersion = store.DirtyPublishVersion;
            PublishReplicaSynchronized(store, bindingVersion);
        }

        public void BeginTeardown()
        {
            _stopping = true;
            DetachReplica();
        }

        public void StopAttempt()
        {
            if (!_prepared || _clearing)
            {
                return;
            }

            var registry = _registry;
            var store = _adoptingRestoredStore ? null : _ownedStore;
            _clearing = true;
            try
            {
                RunCleanup(
                    () => Store.RemoveListener(_storeChanged),
                    UnsubscribeLifecycle,
                    BeginTeardown,
                    () => RemoveOwnedStore(registry, store),
                    UnbindActiveSource,
                    ResetAttemptState);
            }
            finally
            {
                _clearing = false;
            }
        }

        public void Dispose()
        {
            try
            {
                StopAttempt();
            }
            finally
            {
                AuthoritativeStoreCreated = null;
                ReplicaSynchronized = null;
            }
        }

        private void OnStoreChanged(RuntimeStore store)
        {
            if (!_isHost && ReferenceEquals(Store.V, store))
                TryBindReplica();
        }

        private void OnStoreLifecycleChanged(RuntimeStoreLifecycleChange change)
        {
            // Capture protocol publication before the active-read bind catches up. A stopped
            // attempt never borrows a later registry entry, even when generation numbers repeat.
            if (IsPreparedCurrent && !_isHost && !_stopping && change.StoreId.Equals(StoreId) && change.Realm == StoreRealm.Client && change.Kind != RuntimeStoreLifecycleKind.Removed && (_generation == 0 || _generation == change.StoreGeneration))
            {
                _ownedStore = change.Store;
                _generation = change.StoreGeneration;
            }
        }

        private void OnReplicaDirtyPublish(RuntimeStore store, ulong bindingVersion, RuntimeStoreDirtyPublish publish)
        {
            if (!_replicaNotificationsEnabled || !IsCurrentReplica(store, bindingVersion) || publish.StoreGeneration != _generation || publish.Version <= _replicaPublishVersion)
                return;
            _replicaPublishVersion = publish.Version;
            if ((publish.Kinds & RuntimeStoreDirtyKinds.Presentation) != 0 && !publish.HasAuthoritativeMutation)
                return;
            PublishReplicaSynchronized(store, bindingVersion);
        }

        private bool IsCurrentReplica(RuntimeStore store, ulong bindingVersion) => IsPreparedCurrent && !_isHost && !_stopping && store != null && !store.Retired && bindingVersion == _replicaBindingVersion && ReferenceEquals(_replicaStore, store) && store.StoreGeneration == _generation && ReferenceEquals(Store.V, store) && ReferenceEquals(FindStore(_registry, StoreId, StoreRealm.Client), store);

        private bool OwnsCurrentAttempt(ulong attemptVersion) => IsPreparedCurrent && !_stopping && _attemptVersion == attemptVersion;

        private bool OwnsCurrentAuthoritativeStore(RuntimeStore store, ulong attemptVersion) => OwnsCurrentAttempt(attemptVersion) && _isHost && store != null && !store.Retired && ReferenceEquals(store, _authoritativeStore) && ReferenceEquals(FindStore(_registry, StoreId, StoreRealm.Server), store);

        private void PublishReplicaSynchronized(RuntimeStore store, ulong bindingVersion)
        {
            var callbacks = ReplicaSynchronized;
            if (callbacks == null)
                return;
            foreach (Action<RuntimeStore> callback in callbacks.GetInvocationList())
            {
                if (!IsCurrentReplica(store, bindingVersion))
                    return;
                try
                {
                    callback(store);
                }
                catch (Exception error)
                {
                    Debug.LogException(error);
                }
            }
        }

        private void DetachReplica()
        {
            var store = _replicaStore;
            var dirtyPublish = _replicaDirtyPublish;
            _replicaStore = null;
            _replicaDirtyPublish = null;
            _notifiedReplica = null;
            _replicaPublishVersion = 0;
            _replicaBindingVersion++;
            if (store != null)
                store.DirtyPublishCompleted -= dirtyPublish;
        }

        private void BindActiveSource(IReadonlyBind<RuntimeStore> source, ulong attemptVersion)
        {
            _activeSource = source;
            _activeSourceChanged = store =>
            {
                if (IsPreparedCurrent && _attemptVersion == attemptVersion && ReferenceEquals(_activeSource, source) && ReferenceEquals(source.V, store))
                    _activeStore.V = store;
            };
            source.AddListener(_activeSourceChanged);
            _activeSourceChanged(source.V);
        }

        private void UnbindActiveSource()
        {
            var source = _activeSource;
            if (source == null)
                return;

            var listener = _activeSourceChanged;
            _activeSource = null;
            _activeSourceChanged = null;
            RunCleanup(() => source.RemoveListener(listener), () => _activeStore.V = null);
        }

        private void SubscribeLifecycle(ulong attemptVersion)
        {
            _lifecycleChanged = change =>
            {
                if (OwnsCurrentAttempt(attemptVersion))
                    OnStoreLifecycleChanged(change);
            };
            _registry.StoreLifecycleChanged += _lifecycleChanged;
        }

        private void UnsubscribeLifecycle() => _registry.StoreLifecycleChanged -= _lifecycleChanged;

        private static RuntimeStore FindStore(RuntimeStoreRegistry registry, FixedString32Bytes storeId, StoreRealm realm) => registry?.GetRuntimeStore(storeId, realm);

        private static void RemoveOwnedStore(RuntimeStoreRegistry registry, RuntimeStore store)
        {
            if (store != null && ReferenceEquals(FindStore(registry, store.Id, store.Realm), store))
                registry.RemoveRuntimeStore(store.Id, store.StoreGeneration, store.Realm);
        }

        private static void RunCleanup(params Action[] steps)
        {
            var failures = new List<Exception>();
            foreach (var cleanup in steps)
                RuntimeSessionCleanup.Run(failures, cleanup);
            foreach (var failure in failures)
                Debug.LogException(failure);
        }

        private sealed class ChannelLifetime : IRuntimeSessionDomain
        {
            private readonly RuntimeStoreChannel _channel;
            private readonly ulong _attemptVersion;

            public ChannelLifetime(RuntimeStoreChannel channel, ulong attemptVersion)
            {
                _channel = channel;
                _attemptVersion = attemptVersion;
            }

            public void Dispose()
            {
                if (_channel._attemptVersion == _attemptVersion)
                    _channel.StopAttempt();
            }
        }

        private void ResetAttemptState()
        {
            _attemptVersion++;
            _life = null;
            _registry = null;
            _lifecycleChanged = null;
            _storeChanged = null;
            _authoritativeStore = null;
            _ownedStore = null;
            _generation = 0;
            _seedComplete = false;
            _adoptingRestoredStore = false;
            _prepared = false;
            _isHost = false;
            _stopping = false;
            _replicaNotificationsEnabled = false;
        }
    }
}
