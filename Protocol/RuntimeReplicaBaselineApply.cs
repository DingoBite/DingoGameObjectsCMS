using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Entities;

namespace DingoGameObjectsCMS.Protocol
{
    public class RuntimeReplicaStagingRealms
    {
        private readonly Dictionary<NetStoreRef, PreparedRealm> _preparedByStore = new();

        public int PreparedStoreCount => _preparedByStore.Count;

        internal RuntimeStoreRegistry Registry { get; }
        internal RuntimeSessionLife Life { get; }
        internal bool IsCurrent => Life.IsCurrent;

        public RuntimeReplicaStagingRealms(RuntimeSessionContext context)
        {
            Registry = (context ?? throw new ArgumentNullException(nameof(context))).Stores;
            Life = context.CurrentLife;
            if (Life?.IsCurrent != true)
                throw new ArgumentException("Replica staging requires a current runtime life.", nameof(context));
        }

        public void AddPreparedStore(RuntimeStore store, IReadOnlyList<long> plannedObjectIds)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            if (!ReferenceEquals(store.Registry, Registry))
                throw new ArgumentException("Prepared replica Store belongs to a different runtime session.", nameof(store));
            if (plannedObjectIds == null)
                throw new ArgumentNullException(nameof(plannedObjectIds));
            if (store.Realm != StoreRealm.Client || store.StoreGeneration == 0 || store.Epoch == 0 || store.Retired)
                throw new InvalidOperationException($"RuntimeStore '{store.Id}' is not a prepared client replica realm.");

            var reference = new NetStoreRef(store.Id, store.StoreGeneration);
            EnsureStoreIsNotPrepared(reference);

            var objectIds = new HashSet<long>();
            for (var i = 0; i < plannedObjectIds.Count; i++)
            {
                var objectId = plannedObjectIds[i];
                var value = new NetObjectRef(reference, objectId);
                if (!value.IsValid)
                    throw new InvalidOperationException($"Staging realm '{reference}' contains invalid planned object id {objectId}.");
                if (!objectIds.Add(objectId))
                    throw new InvalidOperationException($"Staging realm '{reference}' contains duplicate planned object id {objectId}.");
            }

            _preparedByStore.Add(reference, new PreparedRealm(store, objectIds));
            store.RetirementStarted += ForgetRetiredStore;
        }

        internal void EnsureStoreIsNotPrepared(in NetStoreRef reference)
        {
            if (_preparedByStore.ContainsKey(reference))
                throw new InvalidOperationException($"A staging realm for store '{reference}' is already prepared.");
        }

        public bool RemovePreparedStore(RuntimeStore store)
        {
            if (store == null || store.StoreGeneration == 0)
                return false;

            var reference = new NetStoreRef(store.Id, store.StoreGeneration);
            if (!_preparedByStore.TryGetValue(reference, out var prepared)
                || !ReferenceEquals(prepared.Store, store))
            {
                return false;
            }

            _preparedByStore.Remove(reference);
            store.RetirementStarted -= ForgetRetiredStore;
            return true;
        }

        private void ForgetRetiredStore(RuntimeStore store) => RemovePreparedStore(store);

        public bool ContainsPreparedStore(RuntimeStore store)
        {
            if (store == null || store.StoreGeneration == 0)
                return false;

            var reference = new NetStoreRef(store.Id, store.StoreGeneration);
            return _preparedByStore.TryGetValue(reference, out var prepared)
                   && ReferenceEquals(prepared.Store, store);
        }

        public bool TryGetPreparedStore(in NetStoreRef reference, out RuntimeStore store)
        {
            if (_preparedByStore.TryGetValue(reference, out var prepared)
                && !prepared.Store.Retired)
            {
                store = prepared.Store;
                return true;
            }

            store = null;
            return false;
        }

        public bool TryGetPreparedStore(
            in RuntimeInstance instance,
            out NetStoreRef reference,
            out RuntimeStore store)
        {
            foreach (var pair in _preparedByStore)
            {
                var prepared = pair.Value;
                if (prepared.Store.Retired
                    || !instance.StoreId.Equals(prepared.Store.Id)
                    || instance.Epoch != prepared.Store.Epoch)
                {
                    continue;
                }

                reference = pair.Key;
                store = prepared.Store;
                return true;
            }

            reference = default;
            store = null;
            return false;
        }

        public RuntimeNetworkPatchCodecContext CreateNetworkPatchContext()
        {
            return new RuntimeNetworkPatchCodecContext(EncodeReference, DecodeReference);
        }

        private NetObjectRef EncodeReference(RuntimeInstance value)
        {
            foreach (var pair in _preparedByStore)
            {
                var prepared = pair.Value;
                if (!value.StoreId.Equals(prepared.Store.Id) || value.Epoch != prepared.Store.Epoch)
                    continue;
                if (prepared.Store.Retired)
                    throw new InvalidOperationException($"Staging realm for runtime reference '{value.StoreId}/{value.Id}' is retired.");
                if (!prepared.ObjectIds.Contains(value.Id))
                    throw new InvalidOperationException($"Runtime reference '{value.StoreId}/{value.Id}' is not planned in staging realm '{pair.Key}'.");
                return new NetObjectRef(pair.Key, value.Id);
            }

            if (!Registry.TryGetRuntimeStore(value.StoreId, StoreRealm.Client, out var active)
                || !active.IsRuntimeInstanceActive(value)
                || !active.TryTakeRO(value.Id, out _))
            {
                throw new InvalidOperationException(
                    $"Runtime reference '{value.StoreId}/{value.Id}' epoch {value.Epoch} is neither staged nor active in the client realm.");
            }

            return NetObjectRef.FromRuntimeInstance(value, active.StoreGeneration);
        }

        private RuntimeInstance DecodeReference(NetObjectRef value)
        {
            if (_preparedByStore.TryGetValue(value.Store, out var prepared))
            {
                if (prepared.Store.Retired)
                    throw new InvalidOperationException($"Staging realm for network reference '{value}' is retired.");
                if (!prepared.ObjectIds.Contains(value.ObjectId))
                    throw new InvalidOperationException($"Network reference '{value}' is not present in the prepared staging plan.");
                return value.ToRuntimeInstance(prepared.Store.Epoch);
            }

            if (!Registry.TryGetRuntimeStore(
                    value.Store.StoreId,
                    value.Store.StoreGeneration,
                    StoreRealm.Client,
                    out var active)
                || !active.TryTakeRO(value.ObjectId, out _))
            {
                throw new InvalidOperationException($"Network reference '{value}' is neither staged nor active in the client realm.");
            }

            return value.ToRuntimeInstance(active.Epoch);
        }

        private class PreparedRealm
        {
            public readonly RuntimeStore Store;
            public readonly HashSet<long> ObjectIds;

            public PreparedRealm(RuntimeStore store, HashSet<long> objectIds)
            {
                Store = store;
                ObjectIds = objectIds;
            }
        }
    }

    public class RuntimeReplicaBaselineSpawnFactory
    {
        private readonly RuntimeSessionAssetCatalog _assetCatalog;
        private readonly GameAssetLibraryLock _assetLock;
        private readonly GameAssetTemplateCache _templateCache;
        private readonly RuntimeReplicationPolicyRegistry _replicationPolicies;
        private readonly RuntimeInboundNetworkPatchPolicyValidator _inboundPatchValidator;

        protected RuntimeReplicaBaselineSpawnFactory() { }

        public RuntimeReplicaBaselineSpawnFactory(
            RuntimeSessionAssetCatalog assetCatalog,
            GameAssetLibraryLock assetLock,
            GameAssetTemplateCache templateCache,
            RuntimeReplicationPolicyRegistry replicationPolicies)
        {
            _assetCatalog = assetCatalog ?? throw new ArgumentNullException(nameof(assetCatalog));
            _assetLock = assetLock ?? throw new ArgumentNullException(nameof(assetLock));
            _templateCache = templateCache ?? throw new ArgumentNullException(nameof(templateCache));
            _replicationPolicies = replicationPolicies ?? throw new ArgumentNullException(nameof(replicationPolicies));
            _inboundPatchValidator = new RuntimeInboundNetworkPatchPolicyValidator(replicationPolicies);
        }

        public virtual ResolvedGameAssetReference ResolveRequiredAsset(uint assetNetId)
        {
            if (_assetCatalog == null)
                throw new InvalidOperationException("Replica baseline spawn factory has no session asset catalog.");
            return _assetCatalog.GetRequired(assetNetId);
        }

        public virtual void ValidateInboundSpawn(
            long objectId,
            RuntimeObjectPatch patch,
            in ResolvedGameAssetReference resolvedAsset)
        {
            if (objectId <= RuntimeStore.STORE_ROOT_OBJECT_ID)
                throw new ArgumentOutOfRangeException(nameof(objectId));
            if (_assetLock == null || _templateCache == null || _inboundPatchValidator == null)
                throw new InvalidOperationException("Replica baseline spawn factory has no inbound patch validation dependencies.");

            var blueprint = _templateCache.ResolveStrict(
                new GameAssetReference(resolvedAsset.ExactKey),
                _assetLock);
            _inboundPatchValidator.ValidateSpawn(patch, blueprint.ComponentTypeIds);
        }

        public virtual void ValidateInboundRootPatch(RuntimeObjectPatch patch)
        {
            if (_inboundPatchValidator == null)
                throw new InvalidOperationException("Replica baseline spawn factory has no inbound patch validator.");
            _inboundPatchValidator.ValidateSpawn(patch, Array.Empty<uint>());
            foreach (var component in patch.Components)
            {
                if (component.Kind != ComponentPatchKind.Add)
                    throw new InvalidOperationException($"Baseline root component {component.ComponentTypeId} cannot use {component.Kind} without a GA baseline.");
            }
        }

        public virtual void ApplyRootPatch(RuntimeStore store, RuntimeObjectPatch patch, RuntimePatchCodecContext networkPatchContext)
        {
            if (store == null || patch == null || networkPatchContext == null)
                throw new ArgumentException("Replica root patch requires a store, patch, and network context.");
            if (_templateCache == null || _replicationPolicies == null)
                throw new InvalidOperationException("Replica baseline spawn factory has no root patch dependencies.");

            var patchEngine = new RuntimeObjectPatchEngine(_templateCache.CodecRegistry, networkPatchContext);
            var components = patchEngine.ApplyProjectedPatch(null, patch, componentTypeId => RuntimeComponentVisibilityProjection.GetPatchProjectionMode(_replicationPolicies, componentTypeId));
            var root = store.TakeRootRW();
            var orderedTypeIds = new List<uint>(components.Keys);
            orderedTypeIds.Sort();
            for (var i = 0; i < orderedTypeIds.Count; i++)
                root.AddOrReplaceById(orderedTypeIds[i], components[orderedTypeIds[i]]);
        }

        public virtual GameRuntimeObject Spawn(
            RuntimeStore store,
            RuntimeStoreBaselineSpawn spawn,
            in ResolvedGameAssetReference resolvedAsset,
            RuntimePatchCodecContext networkPatchContext)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            if (spawn == null)
                throw new ArgumentNullException(nameof(spawn));
            if (_assetLock == null || _templateCache == null || _replicationPolicies == null)
                throw new InvalidOperationException("Replica baseline spawn factory has no GameAsset materialization dependencies.");

            var instance = new GameAssetInstance(
                spawn.InstanceGuid,
                new GameAssetReference(resolvedAsset.ExactKey),
                spawn.Overrides);
            var runtimeObject = store.SpawnProjected(
                spawn.ObjectId,
                instance,
                _assetLock,
                _templateCache,
                networkPatchContext,
                componentTypeId => RuntimeComponentVisibilityProjection.GetPatchProjectionMode(
                    _replicationPolicies,
                    componentTypeId));
            ValidateMaterializedOrigin(runtimeObject, resolvedAsset);
            return runtimeObject;
        }

        private static void ValidateMaterializedOrigin(
            GameRuntimeObject runtimeObject,
            in ResolvedGameAssetReference expected)
        {
            if (runtimeObject == null)
                throw new InvalidOperationException("RuntimeStore.Spawn returned a null runtime object.");

            var actual = runtimeObject.Origin.Asset;
            if (!KeysEqual(actual.ExactKey, expected.ExactKey)
                || actual.AssetGuid != expected.AssetGuid
                || !string.Equals(actual.MaterializedContentHash, expected.MaterializedContentHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Materialized GameAsset origin for object {runtimeObject.InstanceId} does not match the session asset catalog.");
            }
        }

        private static bool KeysEqual(GameAssetKey left, GameAssetKey right)
        {
            return string.Equals(left.Mod, right.Mod, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(left.Type, right.Type, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(left.Key, right.Key, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(left.Version, right.Version, StringComparison.OrdinalIgnoreCase);
        }
    }

    public enum RuntimeReplicaBaselineStageState : byte
    {
        Prepared = 1,
        Built = 2,
        Published = 3,
        Failed = 4,
        Aborted = 5,
    }

    public class RuntimeReplicaBaselineStage
    {
        private readonly RuntimeStoreBaselinePayload _payload;
        private readonly ResolvedGameAssetReference[] _resolvedAssets;
        private readonly RuntimeReplicaBaselineSpawnFactory _spawnFactory;
        private readonly RuntimeReplicaStagingRealms _stagingRealms;

        public readonly RuntimeStore Store;

        public NetStoreRef StoreReference => _payload.Store;
        public ulong BaselineId => _payload.BaselineId;
        public ulong StoreRevision => _payload.StoreRevision;
        public int SpawnCount => _payload.Spawns.Count;
        public RuntimeReplicaBaselineStageState State { get; private set; }
        public bool HasPreparedRealm => _stagingRealms.ContainsPreparedStore(Store);

        public RuntimeReplicaBaselineStage(
            RuntimeStoreBaselinePayload payload,
            ResolvedGameAssetReference[] resolvedAssets,
            RuntimeStore store,
            RuntimeReplicaBaselineSpawnFactory spawnFactory,
            RuntimeReplicaStagingRealms stagingRealms)
        {
            _payload = payload ?? throw new ArgumentNullException(nameof(payload));
            _resolvedAssets = resolvedAssets ?? throw new ArgumentNullException(nameof(resolvedAssets));
            Store = store ?? throw new ArgumentNullException(nameof(store));
            _spawnFactory = spawnFactory ?? throw new ArgumentNullException(nameof(spawnFactory));
            _stagingRealms = stagingRealms ?? throw new ArgumentNullException(nameof(stagingRealms));
            if (!ReferenceEquals(Store.Registry, _stagingRealms.Registry))
                throw new ArgumentException("Replica baseline Store belongs to a different runtime session.", nameof(store));
            if (_resolvedAssets.Length != _payload.Spawns.Count)
                throw new InvalidOperationException("Replica baseline asset plan does not match its spawn plan.");
            State = RuntimeReplicaBaselineStageState.Prepared;
        }

        public void Build()
        {
            if (State == RuntimeReplicaBaselineStageState.Built)
                return;
            if (State != RuntimeReplicaBaselineStageState.Prepared)
                throw new InvalidOperationException($"Replica baseline stage '{StoreReference}' cannot build from state {State}.");

            try
            {
                var patchContext = _stagingRealms.CreateNetworkPatchContext();
                for (var i = 0; i < _payload.Spawns.Count; i++)
                {
                    var spawn = _payload.Spawns[i];
                    var runtimeObject = _spawnFactory.Spawn(Store, spawn, _resolvedAssets[i], patchContext);
                    if (runtimeObject == null || runtimeObject.InstanceId != spawn.ObjectId)
                        throw new InvalidOperationException($"Replica baseline spawn factory returned the wrong object for id {spawn.ObjectId}.");
                    if (!Store.TryTakeRO(spawn.ObjectId, out var registered) || !ReferenceEquals(registered, runtimeObject))
                        throw new InvalidOperationException($"Replica baseline object {spawn.ObjectId} was not registered in staging store '{Store.Id}'.");
                }

                _spawnFactory.ApplyRootPatch(Store, _payload.RootPatch, patchContext);

                for (var i = 0; i < _payload.Spawns.Count; i++)
                {
                    var spawn = _payload.Spawns[i];
                    if (spawn.ParentObjectId == RuntimeStoreStructureChange.NO_PARENT_ID)
                        continue;
                    if (!Store.AttachChild(spawn.ParentObjectId, spawn.ObjectId, spawn.SiblingIndex))
                    {
                        throw new InvalidOperationException(
                            $"Replica baseline could not attach object {spawn.ObjectId} to parent {spawn.ParentObjectId} at index {spawn.SiblingIndex}.");
                    }
                }

                for (var i = 0; i < _payload.Spawns.Count; i++)
                {
                    var spawn = _payload.Spawns[i];
                    if (spawn.ParentObjectId == RuntimeStoreStructureChange.NO_PARENT_ID || spawn.ParentObjectId == RuntimeStore.STORE_ROOT_OBJECT_ID)
                        Store.CreateEntitySubtree(spawn.ObjectId);
                }

                Store.Registry.FinalizeReplicaBaseline(Store, _payload.StoreRevision);
                State = RuntimeReplicaBaselineStageState.Built;
            }
            catch
            {
                Fail();
                throw;
            }
        }

        public RuntimeStore Publish(StoreNetDir direction = StoreNetDir.S2C)
        {
            if (State != RuntimeReplicaBaselineStageState.Built)
                throw new InvalidOperationException($"Replica baseline stage '{StoreReference}' cannot publish from state {State}.");

            try
            {
                var published = Store.Registry.PublishPreparedReplicaStore(Store, direction);
                _stagingRealms.RemovePreparedStore(Store);
                State = RuntimeReplicaBaselineStageState.Published;
                return published;
            }
            catch
            {
                if (!CompletePublishedStore())
                    Fail();
                throw;
            }
        }

        public void CompleteGroupedPublish()
        {
            if (State != RuntimeReplicaBaselineStageState.Built)
                throw new InvalidOperationException($"Replica baseline stage '{StoreReference}' cannot complete grouped publication from state {State}.");
            if (!CompletePublishedStore())
                throw new InvalidOperationException($"Replica baseline stage '{StoreReference}' has not been committed to the client registry.");
        }

        private bool CompletePublishedStore()
        {
            if (!ReferenceEquals(Store.Registry.GetRuntimeStore(Store.Id, Store.Realm), Store))
                return false;
            _stagingRealms.RemovePreparedStore(Store);
            State = RuntimeReplicaBaselineStageState.Published;
            return true;
        }

        public void Abort()
        {
            if (State == RuntimeReplicaBaselineStageState.Published || CompletePublishedStore())
                throw new InvalidOperationException($"Published replica baseline '{StoreReference}' cannot be aborted.");
            if (State == RuntimeReplicaBaselineStageState.Aborted || State == RuntimeReplicaBaselineStageState.Failed)
                return;

            _stagingRealms.RemovePreparedStore(Store);
            Store.Retire();
            State = RuntimeReplicaBaselineStageState.Aborted;
        }

        private void Fail()
        {
            _stagingRealms.RemovePreparedStore(Store);
            Store.Retire();
            State = RuntimeReplicaBaselineStageState.Failed;
        }
    }

    public class RuntimeReplicaBaselineStager
    {
        private readonly RuntimeStoreBaselineCodec _codec;
        private readonly RuntimeReplicaBaselineSpawnFactory _spawnFactory;
        private readonly RuntimeReplicaStagingRealms _stagingRealms;

        internal RuntimeStoreRegistry Registry => _stagingRealms.Registry;

        public static RuntimeReplicaBaselineStager ForSession(RuntimeSessionContext context, RuntimeStoreBaselineCodec codec, RuntimeReplicaBaselineSpawnFactory spawnFactory, RuntimeReplicaStagingRealms stagingRealms)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (context.IsDisposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));

            var stager = new RuntimeReplicaBaselineStager(codec, spawnFactory, stagingRealms);
            if (!ReferenceEquals(stager.Registry, context.Stores))
                throw new ArgumentException("Replica baseline staging realms belong to a different runtime session.", nameof(stagingRealms));
            return stager;
        }

        private RuntimeReplicaBaselineStager(RuntimeStoreBaselineCodec codec, RuntimeReplicaBaselineSpawnFactory spawnFactory, RuntimeReplicaStagingRealms stagingRealms)
        {
            _codec = codec ?? throw new ArgumentNullException(nameof(codec));
            _spawnFactory = spawnFactory ?? throw new ArgumentNullException(nameof(spawnFactory));
            _stagingRealms = stagingRealms ?? throw new ArgumentNullException(nameof(stagingRealms));
        }

        public RuntimeReplicaBaselineStage Prepare(byte[] payload)
        {
            if (!_stagingRealms.IsCurrent)
                throw new InvalidOperationException("Replica baseline belongs to an inactive runtime life.");
            var decoded = _codec.Decode(payload);
            _spawnFactory.ValidateInboundRootPatch(decoded.RootPatch);
            var resolvedAssets = new ResolvedGameAssetReference[decoded.Spawns.Count];
            var objectIds = new long[decoded.Spawns.Count];
            for (var i = 0; i < decoded.Spawns.Count; i++)
            {
                var spawn = decoded.Spawns[i];
                resolvedAssets[i] = _spawnFactory.ResolveRequiredAsset(spawn.AssetNetId);
                _spawnFactory.ValidateInboundSpawn(
                    spawn.ObjectId,
                    spawn.Overrides,
                    resolvedAssets[i]);
                objectIds[i] = spawn.ObjectId;
            }

            RuntimeStore stagingStore = null;
            try
            {
                _stagingRealms.EnsureStoreIsNotPrepared(decoded.Store);
                stagingStore = Registry.CreateDetachedStore(decoded.Store.StoreId, StoreRealm.Client);
                if (!_stagingRealms.IsCurrent)
                    throw new InvalidOperationException("Replica baseline belongs to an inactive runtime life.");
                Registry.PrepareReplicaStore(stagingStore, decoded.Store.StoreGeneration);
                _stagingRealms.AddPreparedStore(stagingStore, objectIds);
                return new RuntimeReplicaBaselineStage(
                    decoded,
                    resolvedAssets,
                    stagingStore,
                    _spawnFactory,
                    _stagingRealms);
            }
            catch
            {
                if (stagingStore != null)
                {
                    _stagingRealms.RemovePreparedStore(stagingStore);
                    stagingStore.Retire();
                }
                throw;
            }
        }
    }

    public class RuntimeReplicaBaselineApplier
    {
        public void Build(RuntimeReplicaBaselineStage stage)
        {
            if (stage == null)
                throw new ArgumentNullException(nameof(stage));
            stage.Build();
        }

        public RuntimeStore Publish(RuntimeReplicaBaselineStage stage, StoreNetDir direction = StoreNetDir.S2C)
        {
            if (stage == null)
                throw new ArgumentNullException(nameof(stage));
            return stage.Publish(direction);
        }

        public RuntimeStore Apply(RuntimeReplicaBaselineStage stage, StoreNetDir direction = StoreNetDir.S2C)
        {
            Build(stage);
            return Publish(stage, direction);
        }

        public void PublishGroup(
            IReadOnlyList<RuntimeReplicaBaselineStage> stages,
            StoreNetDir direction = StoreNetDir.S2C)
        {
            if (stages == null)
                throw new ArgumentNullException(nameof(stages));
            if (stages.Count == 0)
                throw new ArgumentException("Replica baseline publication group cannot be empty.", nameof(stages));

            var stores = new RuntimeStore[stages.Count];
            RuntimeStoreRegistry registry = null;
            for (var i = 0; i < stages.Count; i++)
            {
                var stage = stages[i] ?? throw new InvalidOperationException($"Replica baseline publication group contains a null stage at index {i}.");
                if (stage.State != RuntimeReplicaBaselineStageState.Built)
                    throw new InvalidOperationException($"Replica baseline stage '{stage.StoreReference}' is not fully built.");
                if (!stage.HasPreparedRealm)
                    throw new InvalidOperationException($"Replica baseline stage '{stage.StoreReference}' lost its prepared staging realm before grouped publication.");
                registry ??= stage.Store.Registry;
                if (!ReferenceEquals(stage.Store.Registry, registry))
                    throw new ArgumentException("Replica baseline publication cannot span runtime sessions.", nameof(stages));
                stores[i] = stage.Store;
            }

            try
            {
                registry.PublishPreparedReplicaStores(stores, direction);
            }
            finally
            {
                for (var i = 0; i < stages.Count; i++)
                {
                    if (ReferenceEquals(registry.GetRuntimeStore(stores[i].Id, StoreRealm.Client), stores[i]))
                        stages[i].CompleteGroupedPublish();
                }
            }
        }
    }
}
