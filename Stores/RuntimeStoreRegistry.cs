using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using Bind;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using Unity.Collections;
using Unity.Entities;

namespace DingoGameObjectsCMS.Sessions
{
    public class RuntimeStoreRegistry
    {
        private readonly Bind<RuntimeExecutionRole> _role = new();
        private readonly SafeMulticast<RuntimeStoreLifecycleChange> _storeLifecycleDispatcher = new();
        private readonly SafeMulticast<RuntimeStoresRestoreCompleted> _restoreCompletedDispatcher = new();

        private readonly Dictionary<FixedString32Bytes, RuntimeStore> _serverStoresById = new();
        private readonly Dictionary<FixedString32Bytes, RuntimeStore> _clientStoresById = new();
        private readonly Dictionary<FixedString32Bytes, uint> _serverStoreEpochById = new();
        private readonly Dictionary<FixedString32Bytes, uint> _clientStoreEpochById = new();

        private readonly BindDict<FixedString32Bytes, RuntimeStore> _serverStores = new();
        private readonly BindDict<FixedString32Bytes, RuntimeStore> _clientStores = new();

        private readonly Dictionary<FixedString32Bytes, StoreNetDir> _netDirById = new();
        private readonly List<RuntimeStore> _serverFlushScratch = new();
        private readonly List<RuntimeStore> _clientFlushScratch = new();
        private static readonly Comparison<RuntimeStore> _storeIdComparison =
            CompareStoreIds;
        private bool _serverFlushScratchInUse;
        private bool _clientFlushScratchInUse;
        private readonly Dictionary<RuntimeStore, PreparedStore> _preparedStores = new();
        private readonly Dictionary<FixedString32Bytes, uint> _publishedReplicaGenerations = new();
        private RuntimeStore[] _transferringRestore;

        private readonly World _world;
        private int _publicationDepth;
        private bool _retiringStores;
        private bool _disposed;

        public IReadonlyBind<RuntimeExecutionRole> Role => _role;
        public RuntimeExecutionRole Current => _role.V;
        public bool IsAuthoritative => _role.V != RuntimeExecutionRole.ClientReplica;
        public bool IsRemoteReplica => _role.V == RuntimeExecutionRole.ClientReplica;
        public ulong LifecycleRevision { get; private set; }

        public IReadonlyBind<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> ServerStores => _serverStores;
        public IReadonlyBind<IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>> ClientStores => _clientStores;

        internal RuntimeSessionContext Context { get; }
        internal RuntimeActiveStoreBindings ActiveStoreBindings { get; set; }
        internal bool IsPublishing => _publicationDepth != 0;

        public bool ActiveStoreBindingNotificationsSuspended => ActiveStoreBindings.ActiveStoreBindingNotificationsSuspended;
        public bool IsFlushingActiveStoreBindings => ActiveStoreBindings.IsFlushingActiveStoreBindings;

        public IReadonlyBind<RuntimeStore> ActiveBind(FixedString32Bytes storeId)
        {
            EnsureAlive();
            return ActiveStoreBindings.Bind(storeId);
        }

        public IDisposable SuspendActiveStoreBindingNotifications()
        {
            EnsureMutable();
            return ActiveStoreBindings.SuspendActiveStoreBindingNotifications();
        }

        public event Action<RuntimeStoreLifecycleChange> StoreLifecycleChanged
        {
            add
            {
                EnsureAlive();
                _storeLifecycleDispatcher.Subscribe(value);
            }
            remove => _storeLifecycleDispatcher.Unsubscribe(value);
        }

        public event Action<RuntimeStoresRestoreCompleted> RestoreCompleted
        {
            add
            {
                EnsureAlive();
                _restoreCompletedDispatcher.Subscribe(value);
            }
            remove => _restoreCompletedDispatcher.Unsubscribe(value);
        }

        internal RuntimeStoreRegistry(World world, RuntimeSessionContext context, RuntimeExecutionRole role)
        {
            _world = world;
            Context = context;
            _role.V = role;
        }

        public RuntimeStore CreateDetachedStore(FixedString32Bytes id, StoreRealm realm, string inspectionName = null)
        {
            EnsureAdmission();
            var store = CreateStore(id, realm, inspectionName);
            TrackPreparation(store, PreparationKind.Detached);
            return store;
        }

        private RuntimeStore CreateStore(FixedString32Bytes id, StoreRealm realm, string inspectionName = null) => new(id, realm, RequireWorld(), this, inspectionName);

        private World RequireWorld()
        {
            if (_world == null || !_world.IsCreated)
                throw new InvalidOperationException("RuntimeStore creation requires the owning session's live ECS World.");

            return _world;
        }

        internal void RetireForLife(RuntimeStore[] retained = null)
        {
            EnsureMutable();
            var stores = _serverStoresById.Values.Concat(_clientStoresById.Values).ToArray();
            var retainedSet = retained == null ? null : new HashSet<RuntimeStore>(retained);
            var prepared = _preparedStores.Keys.Where(store => retainedSet == null || !retainedSet.Contains(store)).ToArray();
            var hadStores = stores.Length != 0 || _netDirById.Count != 0 || _serverStores.V.Count != 0 || _clientStores.V.Count != 0;
            var failures = new List<Exception>();
            _retiringStores = true;
            try
            {
                _serverStoresById.Clear();
                _clientStoresById.Clear();
                _netDirById.Clear();
                _serverStores.V.Clear();
                _clientStores.V.Clear();

                foreach (var store in stores)
                {
                    CollectFailure(store.RetireForCohort, failures);
                }

                foreach (var store in prepared)
                {
                    CollectFailure(store.RetireForCohort, failures);
                }

                CollectFailure(() => RemoveUnlinkedRetiredEntities(_world, stores.Concat(prepared)), failures);
                ActiveStoreBindings?.EndLife(failures);
                if (hadStores)
                {
                    CollectFailure(() => _serverStores.V = _serverStores.V, failures);
                    CollectFailure(() => _clientStores.V = _clientStores.V, failures);
                }
                foreach (var store in stores)
                {
                    PublishStoreLifecycleChange(RuntimeStoreLifecycleChange.Removed(store));
                }
            }
            finally
            {
                _retiringStores = false;
            }

            if (failures.Count == 1)
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Runtime stores retired with cleanup failures.", failures);
        }

        internal void Retire()
        {
            if (_disposed)
                return;

            try
            {
                RetireForLife();
            }
            finally
            {
                _disposed = true;
                _preparedStores.Clear();
                _publishedReplicaGenerations.Clear();
                _serverStoreEpochById.Clear();
                _clientStoreEpochById.Clear();
                _storeLifecycleDispatcher.Clear();
                _restoreCompletedDispatcher.Clear();
            }
        }

        internal void RemoveUnlinkedRetiredEntities(World world, IEnumerable<RuntimeStore> stores)
        {
            if (world is not { IsCreated: true } || Context.IsWorldClosing)
                return;

            // Linked entities are already marked for deletion by Store.Retire. A World
            // can also have projections that the linker has not observed yet.
            var slots = new HashSet<(FixedString32Bytes, StoreRealm, uint)>();
            foreach (var store in stores)
                slots.Add((store.Id, store.Realm, store.Epoch));
            if (slots.Count == 0)
                return;

            var manager = world.EntityManager;
            using var query = manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<RuntimeInstance>(), ComponentType.ReadOnly<RuntimeRealm>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            if (query.IsEmptyIgnoreFilter)
                return;

            using var entities = query.ToEntityArray(Allocator.Temp);
            using var commands = new EntityCommandBuffer(Allocator.Temp);
            foreach (var entity in entities)
            {
                var instance = manager.GetComponentData<RuntimeInstance>(entity);
                var realm = manager.GetComponentData<RuntimeRealm>(entity).Realm;
                if (!slots.Contains((instance.StoreId, realm, instance.Epoch)))
                    continue;
                if (manager.HasComponent<RuntimeEntityDestroyState>(entity)
                    && manager.GetComponentData<RuntimeEntityDestroyState>(entity).Pending != 0)
                    continue;
                commands.DestroyEntity(entity);
            }
            commands.Playback(manager);
        }

        private static void CollectFailure(Action cleanup, List<Exception> failures)
        {
            try
            {
                cleanup();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        private void EnsureAlive()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeStoreRegistry));
        }

        private void EnsureMutable()
        {
            EnsureAlive();
            if (_retiringStores)
                throw new InvalidOperationException("Runtime stores are being retired.");
        }

        private void EnsureAdmission()
        {
            EnsureMutable();
            if (Context.IsWorldClosing)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));
            if (Context.CurrentLife?.IsCurrent != true)
                throw new InvalidOperationException("Store publication and preparation require a current session life.");
        }

        private void EnsureCompatibleRegistry(RuntimeStore store)
        {
            if (!ReferenceEquals(store.Registry, this))
                throw new InvalidOperationException($"RuntimeStore '{store.Id}' belongs to another registry.");
        }

        private void EnsurePreparedWorld(RuntimeStore store)
        {
            if (!ReferenceEquals(store.World, RequireWorld()))
                throw new InvalidOperationException($"Prepared RuntimeStore '{store.Id}' belongs to a different ECS World.");
        }

        private enum PreparationKind : byte { Detached, Replica, Restore }

        private readonly struct PreparedStore
        {
            public readonly ulong LifeGeneration;
            public readonly PreparationKind Kind;
            public readonly uint PreviousEpoch;

            public PreparedStore(ulong lifeGeneration, PreparationKind kind, uint previousEpoch)
            {
                LifeGeneration = lifeGeneration;
                Kind = kind;
                PreviousEpoch = previousEpoch;
            }
        }

        private void TrackPreparation(RuntimeStore store, PreparationKind kind)
        {
            _preparedStores[store] = new PreparedStore(Context.CurrentLife.LifeGeneration, kind, PublishedEpoch(store.Id, store.Realm));
        }

        internal void ForgetPreparedStore(RuntimeStore store) => _preparedStores.Remove(store);

        private RuntimeStore LatestReplicaPreparation(FixedString32Bytes id)
        {
            RuntimeStore latest = null;
            foreach (var pair in _preparedStores)
            {
                if (pair.Value.Kind == PreparationKind.Replica && pair.Key.Id.Equals(id)
                    && (latest == null || pair.Key.Epoch > latest.Epoch))
                    latest = pair.Key;
            }
            return latest;
        }

        internal bool IsTransferringRestoreStore(RuntimeStore store) =>
            _transferringRestore != null && Array.IndexOf(_transferringRestore, store) >= 0;

        private PreparedStore RequirePreparation(RuntimeStore store, PreparationKind kind)
        {
            if (!_preparedStores.TryGetValue(store, out var prepared) || prepared.Kind != kind
                || prepared.LifeGeneration != Context.CurrentLife?.LifeGeneration)
                throw new InvalidOperationException($"RuntimeStore '{store.Id}' has no {kind} preparation in the current session life.");

            return prepared;
        }

        private void AbortPreparedCohort(RuntimeStore[] stores, PreparationKind kind, Exception error)
        {
            var failures = new List<Exception>();
            if (stores != null)
            {
                foreach (var store in stores)
                {
                    if (store != null && _preparedStores.TryGetValue(store, out var prepared) && prepared.Kind == kind)
                        CollectFailure(store.Retire, failures);
                }
            }

            if (failures.Count == 0)
                return;
            failures.Insert(0, error);
            throw new AggregateException("Store publication failed and preparation cleanup reported errors.", failures);
        }

        private uint PublishedEpoch(FixedString32Bytes id, StoreRealm realm) => GetEpochDict(realm).GetValueOrDefault(id);

        private static void ReserveLocalSlot(FixedString32Bytes id, StoreRealm realm, out uint epoch, out uint generation) =>
            RuntimeStoreSlotCounters.Reserve(id, realm, out epoch, out generation);

        private void MarkPublished(RuntimeStore store)
        {
            GetEpochDict(store.Realm)[store.Id] = store.Epoch;
            ForgetPreparedStore(store);
        }

        private Dictionary<FixedString32Bytes, RuntimeStore> GetDict(StoreRealm realm) => realm == StoreRealm.Server ? _serverStoresById : _clientStoresById;
        private Dictionary<FixedString32Bytes, uint> GetEpochDict(StoreRealm realm) => realm == StoreRealm.Server ? _serverStoreEpochById : _clientStoreEpochById;
        private BindDict<FixedString32Bytes, RuntimeStore> GetBind(StoreRealm realm) => realm == StoreRealm.Server ? _serverStores : _clientStores;

        public bool TryGetRuntimeStore(FixedString32Bytes id, StoreRealm realm, out RuntimeStore runtimeStore) => GetDict(realm).TryGetValue(id, out runtimeStore);
        public bool TryGetRuntimeStore(FixedString32Bytes id, uint storeGeneration, StoreRealm realm, out RuntimeStore runtimeStore)
        {
            if (!GetDict(realm).TryGetValue(id, out runtimeStore) || runtimeStore.Retired || runtimeStore.StoreGeneration != storeGeneration)
            {
                runtimeStore = null;
                return false;
            }

            return true;
        }

        public RuntimeStore GetRuntimeStore(FixedString32Bytes id, StoreRealm realm) => GetDict(realm).GetValueOrDefault(id);
        public IEnumerable<RuntimeStore> EnumerateStores(StoreRealm realm) => GetDict(realm).Values;

        public bool RemoveRuntimeStore(FixedString32Bytes id, StoreRealm realm)
        {
            EnsureMutable();
            using var publication = new StorePublication(this);
            List<Exception> failures = null;
            var dict = GetDict(realm);
            if (!dict.Remove(id, out var store))
                return false;

            RetirePublishedStore(store, ref failures);

            var bind = GetBind(realm);
            bind.V.Remove(id);
            NotifyStoreBinding(bind, ref failures);

            if (!_serverStoresById.ContainsKey(id) && !_clientStoresById.ContainsKey(id))
                _netDirById.Remove(id);

            PublishStoreLifecycleChange(
                RuntimeStoreLifecycleChange.Removed(store));

            ThrowPublicationFailures(failures);
            return true;
        }

        public bool RemoveRuntimeStore(FixedString32Bytes id, uint storeGeneration, StoreRealm realm)
        {
            EnsureMutable();
            if (!TryGetRuntimeStore(id, storeGeneration, realm, out _))
                return false;
            return RemoveRuntimeStore(id, realm);
        }

        public bool TryGetNetDir(FixedString32Bytes storeId, out StoreNetDir dir) => _netDirById.TryGetValue(storeId, out dir);
        public StoreNetDir GetNetDir(FixedString32Bytes storeId) => _netDirById.GetValueOrDefault(storeId, StoreNetDir.None);

        private void ValidateAuthoritativeS2CStore(
            FixedString32Bytes storeId,
            StoreNetDir effectiveDirection,
            RuntimeStore candidate = null)
        {
            if (effectiveDirection != StoreNetDir.S2C)
                return;

            var authoritative = candidate != null && candidate.Realm == StoreRealm.Server
                ? candidate
                : _serverStoresById.GetValueOrDefault(storeId);
            authoritative?.ValidateGameAssetOriginsForS2CRegistration();
        }

        public IEnumerable<FixedString32Bytes> GetStores(StoreNetDir dir) => _netDirById.Where(p => p.Value == dir).Select(p => p.Key);

        public IEnumerable<FixedString32Bytes> GetS2CStoresForSnapshot(StoreRealm realm = StoreRealm.Server)
        {
            var explicitStores = GetStores(StoreNetDir.S2C).ToArray();
            if (explicitStores.Length > 0)
                return explicitStores;

            return GetDict(realm).Keys;
        }

        public IEnumerable<FixedString32Bytes> GetC2SStores(StoreRealm realm = StoreRealm.Server)
        {
            var explicitStores = GetStores(StoreNetDir.C2S).ToArray();
            if (explicitStores.Length > 0)
                return explicitStores;

            return GetDict(realm).Keys;
        }

        public int FlushToQuiescence(StoreRealm realm, int maxPassesPerStore = 64)
        {
            EnsureMutable();
            using var publication = new StorePublication(this);
            if (maxPassesPerStore <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxPassesPerStore));

            var stores = realm == StoreRealm.Server
                ? _serverFlushScratch
                : _clientFlushScratch;
            if (realm == StoreRealm.Server
                    ? _serverFlushScratchInUse
                    : _clientFlushScratchInUse)
            {
                throw new InvalidOperationException(
                    $"RuntimeStore flush-to-quiescence cannot be re-entered for realm {realm}.");
            }

            if (realm == StoreRealm.Server)
                _serverFlushScratchInUse = true;
            else
                _clientFlushScratchInUse = true;

            try
            {
                stores.Clear();
                foreach (var store in GetDict(realm).Values)
                    stores.Add(store);
                stores.Sort(_storeIdComparison);

                var totalPasses = 0;
                for (var i = 0; i < stores.Count; i++)
                    totalPasses += stores[i].FlushToQuiescence(maxPassesPerStore);
                return totalPasses;
            }
            finally
            {
                stores.Clear();
                if (realm == StoreRealm.Server)
                    _serverFlushScratchInUse = false;
                else
                    _clientFlushScratchInUse = false;
            }
        }

        private static int CompareStoreIds(RuntimeStore left, RuntimeStore right) =>
            left.Id.CompareTo(right.Id);

        public RuntimeStore SetRuntimeStore(RuntimeStore store, StoreNetDir dir = StoreNetDir.None, bool ensurePair = false)
        {
            EnsureAdmission();
            using var publication = new StorePublication(this);
            List<Exception> failures = null;
            if (store == null)
                throw new ArgumentNullException(nameof(store));

            EnsureCompatibleRegistry(store);
            if (store.Retired)
                throw new InvalidOperationException($"Cannot publish retired RuntimeStore '{store.Id}'.");

            var key = store.Id;
            var realm = store.Realm;
            var effectiveDirection = dir != StoreNetDir.None ? dir : GetNetDir(key);

            ValidateAuthoritativeS2CStore(key, effectiveDirection, store);

            store.LinkWorld(RequireWorld());

            var dict = GetDict(realm);
            var bind = GetBind(realm);
            if (dict.TryGetValue(key, out var active) && ReferenceEquals(active, store))
            {
                if (dir != StoreNetDir.None)
                    _netDirById[key] = dir;

                if (bind.V.TryAdd(key, store))
                    NotifyStoreBinding(bind, ref failures);

                CompleteStorePublication(key, ensurePair, failures);

                return store;
            }

            RequirePreparation(store, PreparationKind.Detached);

            var previous = active;
            ReserveLocalSlot(key, realm, out var epoch, out var generation);
            if (previous != null)
                RetirePublishedStore(previous, ref failures);

            store.AdoptSlot(epoch, generation);
            MarkPublished(store);
            dict[key] = store;
            bind.V[key] = store;
            NotifyStoreBinding(bind, ref failures);

            if (dir != StoreNetDir.None)
                _netDirById[key] = dir;

            PublishStoreLifecycleChange(
                previous == null
                    ? RuntimeStoreLifecycleChange.Registered(store)
                    : RuntimeStoreLifecycleChange.Replaced(
                        store,
                        previous));

            CompleteStorePublication(key, ensurePair, failures);

            return store;
        }

        // Generations belong to the remote authority. Local epochs survive a
        // connection change so handles from the previous authority stay stale.
        public void BeginReplicaSession(IReadOnlyList<FixedString32Bytes> storeIds)
        {
            EnsureAdmission();
            if (storeIds == null)
                throw new ArgumentNullException(nameof(storeIds));

            var seen = new HashSet<FixedString32Bytes>();
            for (var i = 0; i < storeIds.Count; i++)
            {
                var id = storeIds[i];
                if (id.Length == 0 || !seen.Add(id))
                    throw new ArgumentException("Replica session store ids must be non-empty and unique.", nameof(storeIds));
                if (_clientStoresById.ContainsKey(id))
                    throw new InvalidOperationException($"Replica store '{id}' still has an active lifecycle owner; remove it before beginning another session.");
            }

            using var publication = new StorePublication(this);
            foreach (var id in seen)
            {
                _publishedReplicaGenerations.Remove(id);
            }

            var abandoned = _preparedStores.Where(pair => pair.Value.Kind == PreparationKind.Replica && seen.Contains(pair.Key.Id)).Select(pair => pair.Key).ToArray();
            var failures = new List<Exception>();
            foreach (var store in abandoned)
            {
                CollectFailure(store.Retire, failures);
            }
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }

        public RuntimeStore PrepareReplicaStore(FixedString32Bytes storeId, uint authoritativeGeneration)
        {
            var store = CreateDetachedStore(storeId, StoreRealm.Client);
            try
            {
                PrepareReplicaStore(store, authoritativeGeneration);
                return store;
            }
            catch
            {
                store.Retire();
                throw;
            }
        }

        public void PrepareReplicaStore(RuntimeStore store, uint authoritativeGeneration)
        {
            EnsureAdmission();
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            EnsureCompatibleRegistry(store);
            if (store.Realm != StoreRealm.Client)
                throw new InvalidOperationException($"Replica staging requires realm {StoreRealm.Client}, received {store.Realm}.");
            if (authoritativeGeneration == 0)
                throw new ArgumentOutOfRangeException(nameof(authoritativeGeneration), "Authoritative store generation must be non-zero.");
            if (store.Retired)
                throw new InvalidOperationException($"Cannot prepare retired replica store '{store.Id}'.");
            if (store.StoreGeneration != 0 || store.Epoch != 0)
                throw new InvalidOperationException($"Replica staging store '{store.Id}' has already adopted a slot.");

            store.LinkWorld(RequireWorld());
            RequirePreparation(store, PreparationKind.Detached);
            var publishedGeneration = _publishedReplicaGenerations.GetValueOrDefault(store.Id);
            var pendingGeneration = LatestReplicaPreparation(store.Id)?.StoreGeneration ?? 0u;
            var minimumGeneration = Math.Max(publishedGeneration, pendingGeneration);
            if (authoritativeGeneration < minimumGeneration)
                throw new InvalidOperationException($"Replica store '{store.Id}' generation {authoritativeGeneration} is older than generation {minimumGeneration} for the current slot.");

            var localEpoch = RuntimeStoreSlotCounters.ReserveEpoch(store.Id, StoreRealm.Client);
            store.AdoptSlot(localEpoch, authoritativeGeneration);
            TrackPreparation(store, PreparationKind.Replica);
        }

        public RuntimeStore PrepareRestoreStore(FixedString32Bytes storeId, StoreRealm realm)
        {
            EnsureAdmission();
            if (storeId.Length == 0)
                throw new ArgumentException("Restore staging requires a non-empty store id.", nameof(storeId));

            RuntimeStoreSlotCounters.Reserve(storeId, realm, out var epoch, out var generation);
            var staged = CreateStore(storeId, realm);
            staged.AdoptSlot(epoch, generation);
            TrackPreparation(staged, PreparationKind.Restore);
            return staged;
        }

        public void FinalizeRestoredSnapshot(RuntimeStore store, ulong storeRevision)
        {
            EnsureMutable();
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            EnsureCompatibleRegistry(store);
            EnsureAdmission();
            RequirePreparation(store, PreparationKind.Restore);
            store.FinalizeRestoredSnapshot(storeRevision);
        }

        public void PublishPreparedRestoreStores(
            IReadOnlyList<RuntimeStore> stores,
            IReadOnlyDictionary<FixedString32Bytes, StoreNetDir> directions,
            bool replaceRealm = true) => PublishPreparedRestoreStores(stores, directions, replaceRealm, beginNewLife: false);

        public void PublishPreparedRestoreStores(
            IReadOnlyList<RuntimeStore> stores,
            IReadOnlyDictionary<FixedString32Bytes, StoreNetDir> directions,
            bool replaceRealm,
            bool beginNewLife)
        {

            var prepared = stores?.ToArray();
            using var publication = new StorePublication(this);
            try
            {
                EnsureAdmission();
                if (beginNewLife && _publicationDepth != 1)
                    throw new InvalidOperationException("Cannot replace the restore life during another Store publication.");
                PublishRestoreGroup(prepared, directions, replaceRealm, beginNewLife);
            }
            catch (Exception exception)
            {
                AbortPreparedCohort(prepared, PreparationKind.Restore, exception);
                throw;
            }
        }

        private void PublishRestoreGroup(
            IReadOnlyList<RuntimeStore> stores,
            IReadOnlyDictionary<FixedString32Bytes, StoreNetDir> directions,
            bool replaceRealm,
            bool beginNewLife)
        {
            if (stores == null)
                throw new ArgumentNullException(nameof(stores));
            if (stores.Count == 0)
                throw new ArgumentException("Restore publication group cannot be empty.", nameof(stores));

            var realm = stores[0]?.Realm
                        ?? throw new InvalidOperationException("Restore publication group begins with a null store.");
            var dict = GetDict(realm);
            var bind = GetBind(realm);
            var seen = new HashSet<FixedString32Bytes>();
            var previous = new RuntimeStore[stores.Count];
            var committedDirections = new StoreNetDir?[stores.Count];

            for (var i = 0; i < stores.Count; i++)
            {
                var store = stores[i]
                            ?? throw new InvalidOperationException($"Restore publication group contains a null store at index {i}.");
                EnsureCompatibleRegistry(store);
                EnsurePreparedWorld(store);
                if (store.Realm != realm)
                    throw new InvalidOperationException("Restore publication group cannot mix store realms.");
                if (store.Retired || store.Epoch == 0 || store.StoreGeneration == 0)
                    throw new InvalidOperationException($"Restore store '{store.Id}' has not been prepared.");
                if (!seen.Add(store.Id))
                    throw new InvalidOperationException($"Restore publication group contains duplicate store '{store.Id}'.");

                ValidateRestorePreparation(store);

                dict.TryGetValue(store.Id, out previous[i]);
                if (directions != null && directions.TryGetValue(store.Id, out var configured))
                    committedDirections[i] = configured;
                else if (beginNewLife && TryGetNetDir(store.Id, out var inherited))
                    committedDirections[i] = inherited;
                ValidateAuthoritativeS2CStore(store.Id, committedDirections[i] ?? GetNetDir(store.Id), store);
            }

            foreach (var store in stores)
            {
                ValidateRestorePreparation(store);
            }

            var publicationFailures = new List<Exception>();
            if (beginNewLife)
            {
                // Block direct retirement or mutation by callbacks closing the old life.
                _transferringRestore = (RuntimeStore[])stores;
                try
                {
                    Context.BeginLifeForRestore(_transferringRestore, publicationFailures);
                }
                finally
                {
                    _transferringRestore = null;
                }
                Array.Clear(previous, 0, previous.Length);
            }

            List<RuntimeStore> removed = null;
            if (replaceRealm && !beginNewLife)
            {
                foreach (var pair in dict)
                {
                    if (seen.Contains(pair.Key))
                        continue;
                    removed ??= new List<RuntimeStore>();
                    removed.Add(pair.Value);
                }
            }

            if (replaceRealm)
            {
                dict.Clear();
                bind.V.Clear();
            }

            for (var i = 0; i < stores.Count; i++)
            {
                var store = stores[i];
                MarkPublished(store);
                dict[store.Id] = store;
                bind.V[store.Id] = store;
                if (committedDirections[i].HasValue)
                    _netDirById[store.Id] = committedDirections[i].Value;
            }

            for (var i = 0; i < previous.Length; i++)
            {
                if (!ReferenceEquals(previous[i], stores[i]))
                    previous[i]?.CloseWritesForRetirement();
            }
            if (removed != null)
            {
                foreach (var store in removed)
                    store.CloseWritesForRetirement();
            }

            // The complete cohort is committed before binding observers run.
            CollectFailure(() => bind.V = bind.V, publicationFailures);

            for (var i = 0; i < previous.Length; i++)
            {
                var old = previous[i];
                if (old != null && !ReferenceEquals(old, stores[i]))
                    CollectFailure(old.Retire, publicationFailures);
            }
            if (removed != null)
            {
                for (var i = 0; i < removed.Count; i++)
                {
                    CollectFailure(removed[i].Retire, publicationFailures);
                }
            }

            if (replaceRealm)
            {
                var netStoreIds = _netDirById.Keys.ToArray();
                for (var i = 0; i < netStoreIds.Length; i++)
                {
                    var storeId = netStoreIds[i];
                    if (!_serverStoresById.ContainsKey(storeId) && !_clientStoresById.ContainsKey(storeId))
                        _netDirById.Remove(storeId);
                }
            }

            for (var i = 0; i < stores.Count; i++)
            {
                if (ReferenceEquals(previous[i], stores[i]))
                    continue;
                PublishStoreLifecycleChange(
                    previous[i] == null
                        ? RuntimeStoreLifecycleChange.Registered(stores[i])
                        : RuntimeStoreLifecycleChange.Replaced(
                            stores[i],
                            previous[i]));
            }
            if (removed != null)
            {
                for (var i = 0; i < removed.Count; i++)
                {
                    PublishStoreLifecycleChange(
                        RuntimeStoreLifecycleChange.Removed(removed[i]));
                }
            }

            var published = new RuntimeStore[stores.Count];
            for (var i = 0; i < stores.Count; i++)
            {
                published[i] = stores[i];
            }
            _restoreCompletedDispatcher.Invoke(new RuntimeStoresRestoreCompleted(
                realm,
                Array.AsReadOnly(published)));
            if (publicationFailures.Count == 1)
                ExceptionDispatchInfo.Capture(publicationFailures[0]).Throw();
            RuntimeSessionCleanup.ThrowIfFailed(publicationFailures);
        }

        private void ValidateRestorePreparation(RuntimeStore store)
        {
            var prepared = RequirePreparation(store, PreparationKind.Restore);
            if (prepared.PreviousEpoch != PublishedEpoch(store.Id, store.Realm))
                throw new InvalidOperationException($"Restore store '{store.Id}' was prepared before a slot replacement.");
        }

        public RuntimeStore PublishPreparedReplicaStore(RuntimeStore store, StoreNetDir dir = StoreNetDir.S2C)
        {
            EnsureAdmission();
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            PublishPreparedReplicaStores(new[] { store }, dir);
            return store;
        }

        public void PublishPreparedReplicaStores(
            IReadOnlyList<RuntimeStore> stores,
            StoreNetDir dir = StoreNetDir.S2C)
        {
            using var publication = new StorePublication(this);

            var prepared = stores?.ToArray();
            try
            {
                EnsureAdmission();
                PublishReplicaGroup(prepared, dir);
            }
            catch (Exception exception)
            {
                AbortPreparedCohort(prepared, PreparationKind.Replica, exception);
                throw;
            }
        }

        private void PublishReplicaGroup(IReadOnlyList<RuntimeStore> stores, StoreNetDir dir)
        {
            if (stores == null)
                throw new ArgumentNullException(nameof(stores));
            if (stores.Count == 0)
                throw new ArgumentException("Replica publication group cannot be empty.", nameof(stores));

            var dict = GetDict(StoreRealm.Client);
            var bind = GetBind(StoreRealm.Client);
            var seen = new HashSet<FixedString32Bytes>();
            var previous = new RuntimeStore[stores.Count];
            var changed = false;
            for (var i = 0; i < stores.Count; i++)
            {
                var store = stores[i] ?? throw new InvalidOperationException($"Replica publication group contains a null store at index {i}.");
                EnsureCompatibleRegistry(store);
                EnsurePreparedWorld(store);
                if (store.Realm != StoreRealm.Client || store.StoreGeneration == 0 || store.Epoch == 0)
                    throw new InvalidOperationException($"Replica store '{store.Id}' has not been prepared.");
                if (store.Retired)
                    throw new InvalidOperationException($"Cannot publish retired replica store '{store.Id}'.");
                if (!seen.Add(store.Id))
                    throw new InvalidOperationException($"Replica publication group contains duplicate store '{store.Id}'.");

                dict.TryGetValue(store.Id, out var previousStore);
                if (!ReferenceEquals(previousStore, store))
                    RequirePreparation(store, PreparationKind.Replica);

                if (store.Epoch < PublishedEpoch(store.Id, StoreRealm.Client)
                    || store.StoreGeneration < _publishedReplicaGenerations.GetValueOrDefault(store.Id)
                    || (!ReferenceEquals(previousStore, store) && !ReferenceEquals(LatestReplicaPreparation(store.Id), store)))
                    throw new InvalidOperationException($"Replica store '{store.Id}' was prepared before a newer slot publication.");

                previous[i] = previousStore;
                changed |= !ReferenceEquals(previousStore, store);
                if (previous[i] != null && previous[i].StoreGeneration > store.StoreGeneration)
                {
                    throw new InvalidOperationException(
                        $"Cannot replace newer replica store '{store.Id}' generation {previous[i].StoreGeneration} with {store.StoreGeneration}.");
                }

                var effectiveDirection = dir != StoreNetDir.None ? dir : GetNetDir(store.Id);
                ValidateAuthoritativeS2CStore(store.Id, effectiveDirection);
            }

            if (!changed)
                return;

            for (var i = 0; i < stores.Count; i++)
            {
                var store = stores[i];
                MarkPublished(store);
                _publishedReplicaGenerations[store.Id] = store.StoreGeneration;
                if (!ReferenceEquals(previous[i], store))
                    previous[i]?.CloseWritesForRetirement();
                dict[store.Id] = store;
                bind.V[store.Id] = store;
                if (dir != StoreNetDir.None)
                    _netDirById[store.Id] = dir;
            }
            List<Exception> publicationFailures = null;
            try
            {
                bind.V = bind.V;
            }
            catch (Exception exception)
            {
                // The complete cohort is committed before binding observers run.
                // Finish all retirement and lifecycle work without rolling it back.
                publicationFailures = new List<Exception> { exception };
            }

            for (var i = 0; i < stores.Count; i++)
            {
                if (ReferenceEquals(previous[i], stores[i]))
                    continue;
                try
                {
                    previous[i]?.Retire();
                }
                catch (Exception exception)
                {
                    (publicationFailures ??= new List<Exception>()).Add(exception);
                }
            }

            for (var i = 0; i < stores.Count; i++)
            {
                if (ReferenceEquals(previous[i], stores[i]))
                    continue;
                try
                {
                    PublishStoreLifecycleChange(
                        previous[i] == null
                            ? RuntimeStoreLifecycleChange.Registered(stores[i])
                            : RuntimeStoreLifecycleChange.Replaced(stores[i], previous[i]));
                }
                catch (Exception exception)
                {
                    (publicationFailures ??= new List<Exception>()).Add(exception);
                }
            }
            if (publicationFailures?.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo
                    .Capture(publicationFailures[0]).Throw();
            }
            if (publicationFailures?.Count > 1)
            {
                throw new AggregateException("Replica publication committed, but notification or retirement failed.", publicationFailures);
            }
        }

        public void FinalizeReplicaBaseline(RuntimeStore store, ulong storeRevision)
        {
            EnsureMutable();
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            EnsureCompatibleRegistry(store);
            EnsureAdmission();
            RequirePreparation(store, PreparationKind.Replica);
            store.FinalizeReplicaBaseline(storeRevision);
        }

        public RuntimeStore GetOrAddRuntimeStore(FixedString32Bytes key, StoreNetDir dir = StoreNetDir.None, StoreRealm realm = StoreRealm.Server, bool ensurePair = false)
        {
            EnsureAdmission();
            using var publication = new StorePublication(this);
            List<Exception> failures = null;
            var dict = GetDict(realm);
            var bind = GetBind(realm);

            if (dict.TryGetValue(key, out var existing))
            {
                var effectiveDirection = _netDirById.TryGetValue(key, out var configuredDirection)
                    ? configuredDirection
                    : dir;
                ValidateAuthoritativeS2CStore(key, effectiveDirection, existing);

                if (dir != StoreNetDir.None)
                    _netDirById.TryAdd(key, dir);

                if (bind.V.TryAdd(key, existing))
                    NotifyStoreBinding(bind, ref failures);

                CompleteStorePublication(key, ensurePair, failures);

                return existing;
            }

            var store = CreateStore(key, realm);
            var effectiveNewDirection = dir != StoreNetDir.None ? dir : GetNetDir(key);
            ValidateAuthoritativeS2CStore(key, effectiveNewDirection, store);
            ReserveLocalSlot(key, realm, out var epoch, out var generation);
            store.AdoptSlot(epoch, generation);
            MarkPublished(store);
            dict[key] = store;
            bind.V[key] = store;
            NotifyStoreBinding(bind, ref failures);

            if (dir != StoreNetDir.None)
                _netDirById[key] = dir;

            PublishStoreLifecycleChange(
                RuntimeStoreLifecycleChange.Registered(store));

            CompleteStorePublication(key, ensurePair, failures);
            return store;
        }

        private void RetirePublishedStore(RuntimeStore store, ref List<Exception> failures)
        {
            try
            {
                store.Retire();
            }
            catch (Exception failure)
            {
                (failures ??= new List<Exception>()).Add(failure);
            }
        }

        private void NotifyStoreBinding(BindDict<FixedString32Bytes, RuntimeStore> binding, ref List<Exception> failures)
        {
            try
            {
                binding.V = binding.V;
            }
            catch (Exception failure)
            {
                (failures ??= new List<Exception>()).Add(failure);
            }
        }

        private void CompleteStorePublication(FixedString32Bytes id, bool ensurePair, List<Exception> failures)
        {
            if (ensurePair)
            {
                try
                {
                    EnsureOtherRealmExists(id);
                }
                catch (Exception failure) when (failures != null)
                {
                    failures.Add(failure);
                }
            }
            ThrowPublicationFailures(failures);
        }

        private static void ThrowPublicationFailures(List<Exception> failures)
        {
            if (failures == null)
                return;
            if (failures.Count == 1)
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException("Store lifecycle changes completed with notification failures.", failures);
        }

        private void EnsureOtherRealmExists(FixedString32Bytes key)
        {
            if (!_serverStoresById.ContainsKey(key))
                GetOrAddRuntimeStore(key, StoreNetDir.None, StoreRealm.Server, ensurePair: false);

            if (!_clientStoresById.ContainsKey(key))
                GetOrAddRuntimeStore(key, StoreNetDir.None, StoreRealm.Client, ensurePair: false);
        }

        private void PublishStoreLifecycleChange(
            RuntimeStoreLifecycleChange change)
        {
            AdvanceLifecycleRevision();
            _storeLifecycleDispatcher.Invoke(change);
        }

        private void AdvanceLifecycleRevision()
        {
            LifecycleRevision = LifecycleRevision == ulong.MaxValue
                ? 1UL
                : LifecycleRevision + 1UL;
        }

        internal StorePublication TrackStoreOperation() => new(this);

        internal readonly struct StorePublication : IDisposable
        {
            private readonly RuntimeStoreRegistry _owner;

            public StorePublication(RuntimeStoreRegistry owner)
            {
                _owner = owner;
                _owner._publicationDepth++;
            }

            public void Dispose()
            {
                _owner._publicationDepth--;
                if (_owner._publicationDepth == 0)
                    _owner.Context?.OnLifecycleBarrierExited();
            }
        }
    }
}
