using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.RuntimeObjects.Replay
{
    public class RuntimeStoresReplayObjectSnapshot
    {
        public long ObjectId;
        public Hash128 InstanceGuid;
        public long ParentObjectId;
        public int SiblingIndex;
        public GameAssetKey ExactAssetKey;
        public Hash128 AssetGuid;
        public string MaterializedContentHash;
        public byte[] PatchPayload;
    }

    public class RuntimeStoresReplayStoreSnapshot
    {
        public FixedString32Bytes StoreId;
        public StoreRealm Realm;
        public StoreNetDir NetDirection;
        public ulong CapturedRevision;
        public long NextObjectId = RuntimeStore.FIRST_USER_OBJECT_ID;
        public bool HasRoot;
        public byte[] RootPatchPayload;
        public readonly List<RuntimeStoresReplayObjectSnapshot> Objects = new();
    }

    public class RuntimeStoresReplaySnapshot
    {
        public readonly List<RuntimeStoresReplayStoreSnapshot> Stores = new();
    }

    public readonly struct RuntimeReplayStableObjectKey :
        IEquatable<RuntimeReplayStableObjectKey>
    {
        public readonly FixedString32Bytes StoreId;
        public readonly Hash128 InstanceGuid;

        public RuntimeReplayStableObjectKey(
            FixedString32Bytes storeId,
            Hash128 instanceGuid)
        {
            StoreId = storeId;
            InstanceGuid = instanceGuid;
        }

        public bool Equals(RuntimeReplayStableObjectKey other)
        {
            return StoreId.Equals(other.StoreId)
                   && InstanceGuid == other.InstanceGuid;
        }

        public override bool Equals(object obj)
        {
            return obj is RuntimeReplayStableObjectKey other
                   && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(StoreId, InstanceGuid);
        }
    }

    public class RuntimeStoresReplayCheckpointStage : IDisposable
    {
        private readonly IReadOnlyList<RuntimeStore> _stores;
        private readonly IReadOnlyDictionary<FixedString32Bytes, RuntimeStore>
            _storesById;
        private readonly Action<RuntimeStoresReplayCheckpointStage> _publish;
        private readonly Action _abort;
        private bool _published;
        private bool _disposed;

        public readonly RuntimeStoresReplayCheckpointParticipant Participant;
        public readonly RuntimePersistentPatchCodecContext PersistentContext;

        public bool IsPublished => _published;
        public bool IsDisposed => _disposed;
        public IReadOnlyList<RuntimeStore> Stores => _stores;

        public RuntimeStoresReplayCheckpointStage(
            RuntimeStoresReplayCheckpointParticipant participant,
            IReadOnlyList<RuntimeStore> stores,
            IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> storesById,
            RuntimePersistentPatchCodecContext persistentContext,
            Action<RuntimeStoresReplayCheckpointStage> publish,
            Action abort)
        {
            Participant = participant
                          ?? throw new ArgumentNullException(nameof(participant));
            if (stores == null)
                throw new ArgumentNullException(nameof(stores));
            if (storesById == null)
                throw new ArgumentNullException(nameof(storesById));
            _stores = Array.AsReadOnly(stores.ToArray());
            _storesById = storesById.ToDictionary(pair => pair.Key, pair => pair.Value);
            var registry = Participant.StoreRegistry;
            if (_stores.Any(store => store == null || !ReferenceEquals(store.Registry, registry))
                || _storesById.Values.Any(store => store == null || !ReferenceEquals(store.Registry, registry)))
                throw new ArgumentException("Checkpoint stage contains a Store from a different runtime session.");
            PersistentContext = persistentContext
                                ?? throw new ArgumentNullException(
                                    nameof(persistentContext));
            _publish = publish
                       ?? throw new ArgumentNullException(nameof(publish));
            _abort = abort
                     ?? throw new ArgumentNullException(nameof(abort));
        }

        public bool TryTakeStore(
            FixedString32Bytes storeId,
            out RuntimeStore store)
        {
            ThrowIfDisposed();
            return _storesById.TryGetValue(storeId, out store);
        }

        public RuntimeStore TakeStore(FixedString32Bytes storeId)
        {
            if (!TryTakeStore(storeId, out var store))
            {
                throw new InvalidOperationException(
                    $"Checkpoint stage does not contain RuntimeStore '{storeId}'.");
            }

            return store;
        }

        public void FlushToQuiescence()
        {
            ThrowIfDisposed();
            for (var i = 0; i < _stores.Count; i++)
            {
                _stores[i].FlushToQuiescence();
            }
        }

        public void Publish()
        {
            ThrowIfDisposed();
            if (_published)
            {
                throw new InvalidOperationException(
                    "Checkpoint RuntimeStore stage is already published.");
            }

            _publish(this);
            if (!_published)
            {
                throw new InvalidOperationException(
                    "Checkpoint RuntimeStore stage publication did not mark the stage as published.");
            }
        }

        public void MarkPublished()
        {
            ThrowIfDisposed();
            _published = true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_published)
            {
                _abort();
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(
                    nameof(RuntimeStoresReplayCheckpointStage));
            }
        }
    }

    public class RuntimeStoresReplayCheckpointParticipant :
        IRuntimeReplayCheckpointParticipant,
        IRuntimeReplayCheckpointPrevalidator,
        IRuntimeReplayCheckpointValidationContextContributor,
        IRuntimeReplayCheckpointSchemaFingerprintContributor
    {
        public const uint SECTION_ID = 0x00010000u;
        public const uint SECTION_VERSION = 3u;
        public const int MAX_STORES = 1024;
        public const int MAX_OBJECTS_PER_STORE = 1_000_000;
        public const int MAX_PATCH_BYTES = 64 * 1024 * 1024;

        private readonly World _world;
        private readonly RuntimeStoreRegistry _stores;
        private readonly StoreRealm _realm;
        private readonly StoreRealm _snapshotRealm;
        private readonly GameAssetLibraryLock _assetLock;
        private readonly GameAssetTemplateCache _templates;
        private readonly RuntimeReplayStoreScope _storeScope;
        private readonly RuntimeObjectPatchBinaryCodec _patchCodec = new();
        private readonly RuntimeReplayReferenceClosureBinding
            _referenceClosureBinding;
        private RuntimeStoresReplayCheckpointStage _captureStage;

        public uint SectionId => SECTION_ID;
        public uint CurrentVersion => SECTION_VERSION;
        public StoreRealm Realm => _realm;
        public RuntimeReplayStoreScope StoreScope => _storeScope;
        internal RuntimeStoreRegistry StoreRegistry => _stores;

        public void AppendCheckpointSchemaFingerprint(
            RuntimeReplayCheckpointWriter writer)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }

            writer.WriteString("cms.runtime-store.patch-codecs");
            writer.WriteString(_templates.CodecRegistry.SchemaHash);
        }

        public static RuntimeStoresReplayCheckpointParticipant ForSession(RuntimeSessionContext context, StoreRealm realm, GameAssetLibraryLock assetLock, GameAssetTemplateCache templates, RuntimeReplayStoreScope storeScope, RuntimeReplayReferenceClosureBinding referenceClosureBinding = null, StoreRealm? snapshotRealm = null)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (context.IsDisposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));

            return new RuntimeStoresReplayCheckpointParticipant(context.Stores, context.World, realm, assetLock, templates, storeScope, referenceClosureBinding, snapshotRealm);
        }

        private RuntimeStoresReplayCheckpointParticipant(RuntimeStoreRegistry stores, World world, StoreRealm realm, GameAssetLibraryLock assetLock, GameAssetTemplateCache templates, RuntimeReplayStoreScope storeScope, RuntimeReplayReferenceClosureBinding referenceClosureBinding, StoreRealm? snapshotRealm)
        {
            _stores = stores;
            _world = world != null && world.IsCreated
                ? world
                : throw new ArgumentException(
                    "Runtime-store replay checkpoints require a created ECS world.",
                    nameof(world));
            _realm = realm;
            _snapshotRealm = snapshotRealm ?? realm;
            _assetLock = assetLock
                         ?? throw new ArgumentNullException(nameof(assetLock));
            _templates = templates
                         ?? throw new ArgumentNullException(nameof(templates));
            _storeScope = storeScope
                           ?? throw new ArgumentNullException(
                               nameof(storeScope));
            _referenceClosureBinding = referenceClosureBinding;
        }

        public RuntimeStoresReplayCheckpointStage PrepareCheckpointStage(
            RuntimeReplayStoreScope requestedScope)
        {
            ValidateCheckpointScope(requestedScope);
            FlushScopedStoresToQuiescence();
            var snapshot = CaptureSnapshot();
            ValidateSnapshot(snapshot);
            ValidateScope(snapshot);
            return PrepareStage(snapshot);
        }

        public RuntimeStoresReplayCheckpointStage PrepareRestoreStage(
            RuntimeReplayCheckpointReader reader)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var snapshot = ReadSnapshot(reader);
            reader.RequireEnd();
            ValidateSnapshot(snapshot);
            ValidateScope(snapshot);
            return PrepareStage(snapshot);
        }

        public void BeginCaptureFromStage(
            RuntimeStoresReplayCheckpointStage stage)
        {
            if (stage == null)
            {
                throw new ArgumentNullException(nameof(stage));
            }
            if (!ReferenceEquals(stage.Participant, this))
            {
                throw new InvalidOperationException(
                    "Checkpoint RuntimeStore stage belongs to another replay participant.");
            }
            if (stage.IsDisposed || stage.IsPublished)
            {
                throw new InvalidOperationException(
                    "Checkpoint capture requires an unpublished live RuntimeStore stage.");
            }
            if (_captureStage != null)
            {
                throw new InvalidOperationException(
                    "Checkpoint RuntimeStore staged capture cannot be re-entered.");
            }

            _captureStage = stage;
        }

        public void EndCaptureFromStage(
            RuntimeStoresReplayCheckpointStage stage)
        {
            if (!ReferenceEquals(_captureStage, stage))
            {
                throw new InvalidOperationException(
                    "Checkpoint RuntimeStore staged capture scope is not active.");
            }

            _captureStage = null;
        }

        public void Capture(RuntimeReplayCheckpointWriter writer)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }

            FlushScopedStoresToQuiescence();
            WriteSnapshot(writer, CaptureSnapshot(), includeRevision: true);
        }

        public void Prevalidate(RuntimeReplayCheckpointReader reader)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var snapshot = ReadSnapshot(reader);
            ValidateSnapshot(snapshot);
            ValidateScope(snapshot);
        }

        public void ContributeValidationContext(
            RuntimeReplayCheckpointReader reader,
            RuntimeReplayCheckpointValidationContext context)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            var snapshot = ReadSnapshot(reader);
            ValidateScope(snapshot);
            if (_referenceClosureBinding == null)
            {
                return;
            }
            _referenceClosureBinding.Publish(
                context,
                BuildReferenceClosure(snapshot));
        }

        public void Restore(RuntimeReplayCheckpointReader reader)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            var snapshot = ReadSnapshot(reader);
            ValidateSnapshot(snapshot);
            ValidateScope(snapshot);
            RestoreSnapshot(snapshot);
        }

        public void AppendFingerprint(RuntimeReplayCheckpointWriter writer)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }

            FlushScopedStoresToQuiescence();
            WriteSnapshot(writer, CaptureSnapshot(), includeRevision: false);
        }

        private void FlushScopedStoresToQuiescence()
        {
            if (_captureStage != null)
            {
                _captureStage.FlushToQuiescence();
                return;
            }

            for (var i = 0; i < _storeScope.Count; i++)
            {
                var storeId = _storeScope.TakeStoreId(i);
                if (!_stores.TryGetRuntimeStore(
                        storeId,
                        _realm,
                        out var store)
                    || store == null
                    || store.Retired)
                {
                    throw new InvalidOperationException(
                        $"Replay RuntimeStore scope requires active store "
                        + $"'{storeId}' in realm {_realm}.");
                }
                store.FlushToQuiescence();
            }
        }

        private void ValidateCheckpointScope(
            RuntimeReplayStoreScope requestedScope)
        {
            if (requestedScope != null)
            {
                if (requestedScope.Count != _storeScope.Count)
                {
                    throw new InvalidOperationException(
                        "DOTS checkpoint RuntimeStore scope must exactly match its replay RuntimeStore participant.");
                }
                for (var i = 0; i < requestedScope.Count; i++)
                {
                    if (_storeScope.Contains(
                            requestedScope.TakeStoreId(i)))
                    {
                        continue;
                    }

                    throw new InvalidOperationException(
                        "DOTS checkpoint RuntimeStore scope must exactly match its replay RuntimeStore participant.");
                }

                return;
            }

            var activeStoreCount = 0;
            foreach (var store in _stores.EnumerateStores(_realm))
            {
                activeStoreCount++;
                if (_storeScope.Contains(store.Id))
                {
                    continue;
                }

                throw new InvalidOperationException(
                    "A session-wide DOTS checkpoint requires its replay RuntimeStore participant to include every active store in the realm.");
            }
            if (activeStoreCount != _storeScope.Count)
            {
                throw new InvalidOperationException(
                    "A session-wide DOTS checkpoint requires its replay RuntimeStore participant to include every active store in the realm.");
            }
        }

        private void ValidateScope(RuntimeStoresReplaySnapshot snapshot)
        {
            if (snapshot.Stores.Count != _storeScope.Count)
            {
                throw new InvalidOperationException(
                    $"Replay checkpoint contains {snapshot.Stores.Count} "
                    + $"RuntimeStores, but the selected scope requires "
                    + $"{_storeScope.Count}.");
            }

            for (var i = 0; i < snapshot.Stores.Count; i++)
            {
                var storeId = snapshot.Stores[i].StoreId;
                if (!_storeScope.Contains(storeId))
                {
                    throw new InvalidOperationException(
                        $"Replay checkpoint store '{storeId}' is outside "
                        + "the selected RuntimeStore scope.");
                }
            }
        }

        private RuntimeStoresReplaySnapshot CaptureSnapshot()
        {
            var snapshot = new RuntimeStoresReplaySnapshot();
            var stores = new RuntimeStore[_storeScope.Count];
            for (var i = 0; i < stores.Length; i++)
            {
                var storeId = _storeScope.TakeStoreId(i);
                RuntimeStore store;
                var hasStore = _captureStage != null
                    ? _captureStage.TryTakeStore(storeId, out store)
                    : _stores.TryGetRuntimeStore(
                        storeId,
                        _realm,
                        out store);
                if (!hasStore
                    || store == null
                    || store.Retired)
                {
                    throw new InvalidOperationException(
                        $"Replay RuntimeStore scope requires active store "
                        + $"'{storeId}' in realm {_realm}.");
                }
                stores[i] = store;
            }
            if (stores.Length > MAX_STORES)
            {
                throw new InvalidOperationException(
                    $"Replay checkpoint has {stores.Length} stores; maximum is {MAX_STORES}.");
            }

            var authorities = new Dictionary<RuntimeStore, RuntimeStoreAuthoritativeReadView>();
            foreach (var store in stores)
            {
                authorities.Add(store, store.TakeAuthoritativeReadView());
            }
            var persistentContext = _captureStage != null ? _captureStage.PersistentContext : CreateAuthoritativeCaptureContext(authorities);
            for (var i = 0; i < stores.Length; i++)
            {
                var store = stores[i];
                var authority = authorities[store];
                var storeSnapshot = new RuntimeStoresReplayStoreSnapshot
                {
                    StoreId = store.Id,
                    Realm = store.Realm,
                    NetDirection = _stores.GetNetDir(store.Id),
                    CapturedRevision = store.StoreRevision,
                    NextObjectId = store.NextObjectId,
                    HasRoot = authority.TryTakeRO(RuntimeStore.STORE_ROOT_OBJECT_ID, out _),
                    RootPatchPayload = CaptureRootPatch(store, authority, persistentContext),
                };
                CaptureStoreObjects(
                    store,
                    authority,
                    storeSnapshot,
                    persistentContext);
                snapshot.Stores.Add(storeSnapshot);
            }

            return snapshot;
        }

        private void CaptureStoreObjects(
            RuntimeStore store,
            RuntimeStoreAuthoritativeReadView authority,
            RuntimeStoresReplayStoreSnapshot target,
            RuntimePersistentPatchCodecContext persistentContext)
        {
            var roots = authority.RootIds.Where(objectId => objectId != RuntimeStore.STORE_ROOT_OBJECT_ID).ToArray();
            for (var i = 0; i < roots.Length; i++)
            {
                if (!authority.TryTakeRO(roots[i], out var root))
                    throw new InvalidOperationException($"RuntimeStore '{store.Id}' authoritative hierarchy references missing object {roots[i]}.");
                CaptureObjectSubtree(
                    store,
                    authority,
                    root,
                    RuntimeStoreStructureChange.NO_PARENT_ID,
                    i,
                    target,
                    persistentContext);
            }

            if (authority.TryTakeChildren(RuntimeStore.STORE_ROOT_OBJECT_ID, out var rootChildren))
            {
                for (var i = 0; i < rootChildren.Count; i++)
                {
                    if (!authority.TryTakeRO(rootChildren[i], out var child) || child == null)
                    {
                        throw new InvalidOperationException($"RuntimeStore '{store.Id}' root references missing child {rootChildren[i]}.");
                    }
                    CaptureObjectSubtree(store, authority, child, RuntimeStore.STORE_ROOT_OBJECT_ID, i, target, persistentContext);
                }
            }

            var expectedCount = authority.Count - (authority.TryTakeRO(RuntimeStore.STORE_ROOT_OBJECT_ID, out _) ? 1 : 0);
            if (target.Objects.Count != expectedCount)
            {
                throw new InvalidOperationException(
                    $"RuntimeStore '{store.Id}' checkpoint traversed {target.Objects.Count} objects, "
                    + $"but the store exposes {expectedCount} user objects.");
            }
        }

        private byte[] CaptureRootPatch(RuntimeStore store, RuntimeStoreAuthoritativeReadView authority, RuntimePersistentPatchCodecContext persistentContext)
        {
            var components = new Dictionary<uint, GameRuntimeComponent>();
            if (authority.TryTakeRO(RuntimeStore.STORE_ROOT_OBJECT_ID, out var root))
            {
                foreach (var component in root.Components)
                {
                    if (component == null || !RuntimeComponentTypeRegistry.TryGetId(component.GetType(), out var typeId) || !components.TryAdd(typeId, component))
                    {
                        throw new InvalidOperationException($"RuntimeStore '{store.Id}' root contains a null, unregistered, or duplicate runtime component.");
                    }
                }
            }

            var patch = new RuntimeObjectPatchEngine(_templates.CodecRegistry, persistentContext).BuildPatch(null, components);
            var payload = _patchCodec.Encode(patch);
            if (payload.Length > MAX_PATCH_BYTES)
            {
                throw new InvalidOperationException($"RuntimeStore '{store.Id}' root patch exceeds {MAX_PATCH_BYTES} bytes.");
            }
            return payload;
        }

        private void CaptureObjectSubtree(
            RuntimeStore store,
            RuntimeStoreAuthoritativeReadView authority,
            GameRuntimeObject runtimeObject,
            long parentObjectId,
            int siblingIndex,
            RuntimeStoresReplayStoreSnapshot target,
            RuntimePersistentPatchCodecContext persistentContext)
        {
            if (target.Objects.Count >= MAX_OBJECTS_PER_STORE)
            {
                throw new InvalidOperationException(
                    $"RuntimeStore '{store.Id}' exceeds the replay limit of "
                    + $"{MAX_OBJECTS_PER_STORE} objects.");
            }

            var origin = runtimeObject.Origin;
            var patch = _templates.BuildOverrides(
                runtimeObject,
                _assetLock,
                persistentContext);
            target.Objects.Add(new RuntimeStoresReplayObjectSnapshot
            {
                ObjectId = runtimeObject.InstanceId,
                InstanceGuid = origin.InstanceGuid,
                ParentObjectId = parentObjectId,
                SiblingIndex = siblingIndex,
                ExactAssetKey = origin.Asset.ExactKey,
                AssetGuid = origin.Asset.AssetGuid,
                MaterializedContentHash =
                    origin.Asset.MaterializedContentHash,
                PatchPayload = _patchCodec.Encode(patch),
            });

            if (!authority.TryTakeChildren(
                    runtimeObject.InstanceId,
                    out var children))
            {
                return;
            }

            for (var i = 0; i < children.Count; i++)
            {
                var childId = children[i];
                if (!authority.TryTakeRO(childId, out var child)
                    || child == null)
                {
                    throw new InvalidOperationException(
                        $"RuntimeStore '{store.Id}' hierarchy references missing child {childId}.");
                }

                CaptureObjectSubtree(
                    store,
                    authority,
                    child,
                    runtimeObject.InstanceId,
                    i,
                    target,
                    persistentContext);
            }
        }

        private RuntimePersistentPatchCodecContext CreateAuthoritativeCaptureContext(Dictionary<RuntimeStore, RuntimeStoreAuthoritativeReadView> authorities)
        {
            RuntimeStoreAuthoritativeReadView Read(RuntimeStore store)
            {
                if (!authorities.TryGetValue(store, out var authority))
                    authorities.Add(store, authority = store.TakeAuthoritativeReadView());
                return authority;
            }
            return new RuntimePersistentPatchCodecContext(value =>
            {
                if (!_stores.TryGetRuntimeStore(value.StoreId, _realm, out var store) || !store.IsRuntimeInstanceActive(value) || !Read(store).TryTakeObjectGuid(value.Id, out var objectGuid) || !objectGuid.isValid)
                    throw new InvalidOperationException($"Runtime reference '{value.StoreId}/{value.Id}' epoch {value.Epoch} is absent from authoritative checkpoint membership.");
                return new RuntimePatchObjectReference(value.StoreId, objectGuid);
            }, reference =>
            {
                if (!_stores.TryGetRuntimeStore(reference.StoreId, _realm, out var store) || !Read(store).TryGetObjectId(reference.ObjectGuid, out var objectId))
                    throw new InvalidOperationException($"Persistent runtime reference '{reference.StoreId}/{reference.ObjectGuid}' is absent from authoritative checkpoint membership.");
                return new RuntimeInstance { StoreId = store.Id, Id = objectId, Epoch = store.Epoch };
            });
        }

        private void ValidateSnapshot(RuntimeStoresReplaySnapshot snapshot)
        {
            if (snapshot == null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }
            if (snapshot.Stores.Count > MAX_STORES)
            {
                throw new InvalidOperationException(
                    $"Replay checkpoint has {snapshot.Stores.Count} stores; maximum is {MAX_STORES}.");
            }

            var storeIds = new HashSet<FixedString32Bytes>();
            var globalGuids = new HashSet<Hash128>();
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var store = snapshot.Stores[storeIndex]
                            ?? throw new InvalidOperationException(
                                $"Replay checkpoint store {storeIndex} is null.");
                if (store.StoreId.Length == 0
                    || !storeIds.Add(store.StoreId))
                {
                    throw new InvalidOperationException(
                        $"Replay checkpoint contains invalid or duplicate store '{store.StoreId}'.");
                }
                if (store.Realm != _snapshotRealm)
                {
                    throw new InvalidOperationException(
                        $"Replay store '{store.StoreId}' belongs to realm {store.Realm}, expected {_snapshotRealm}.");
                }
                if (store.NetDirection != StoreNetDir.None
                    && store.NetDirection != StoreNetDir.S2C
                    && store.NetDirection != StoreNetDir.C2S)
                {
                    throw new InvalidOperationException(
                        $"Replay store '{store.StoreId}' has invalid network direction {store.NetDirection}.");
                }
                if (store.Objects.Count > MAX_OBJECTS_PER_STORE)
                {
                    throw new InvalidOperationException(
                        $"Replay store '{store.StoreId}' has {store.Objects.Count} objects; "
                        + $"maximum is {MAX_OBJECTS_PER_STORE}.");
                }
                if (store.NextObjectId < RuntimeStore.FIRST_USER_OBJECT_ID)
                    throw new InvalidOperationException($"Replay store '{store.StoreId}' has an invalid object allocator.");

                ValidateRootPatch(store);
                ValidateStoreObjects(store, globalGuids);
            }
        }

        private void ValidateRootPatch(RuntimeStoresReplayStoreSnapshot store)
        {
            if (store.RootPatchPayload == null || store.RootPatchPayload.Length > MAX_PATCH_BYTES)
            {
                throw new InvalidOperationException($"Replay store '{store.StoreId}' has an invalid root patch payload.");
            }

            var patch = _patchCodec.Decode(store.RootPatchPayload);
            if (!string.Equals(patch.SchemaHash, _templates.CodecRegistry.SchemaHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Replay store '{store.StoreId}' root patch schema '{patch.SchemaHash}' does not match runtime schema '{_templates.CodecRegistry.SchemaHash}'.");
            }
            if (!store.HasRoot && !patch.IsEmpty)
            {
                throw new InvalidOperationException($"Replay store '{store.StoreId}' cannot have root components without a root object.");
            }
            foreach (var componentPatch in patch.Components)
            {
                if (componentPatch.Kind != ComponentPatchKind.Add || !_templates.CodecRegistry.TryGet(componentPatch.ComponentTypeId, out var codec) || !RuntimeComponentTypeRegistry.TryGetType(componentPatch.ComponentTypeId, out var type) || codec.ComponentRuntimeType != type)
                {
                    throw new InvalidOperationException($"Replay store '{store.StoreId}' root patch contains an unsupported component {componentPatch.ComponentTypeId}.");
                }
            }
        }

        private void ValidateStoreObjects(
            RuntimeStoresReplayStoreSnapshot store,
            HashSet<Hash128> globalGuids)
        {
            var objectIds = new HashSet<long>();
            var siblingCounts = new Dictionary<long, int>();
            for (var i = 0; i < store.Objects.Count; i++)
            {
                var runtimeObject = store.Objects[i]
                                    ?? throw new InvalidOperationException(
                                        $"Replay store '{store.StoreId}' object {i} is null.");
                if (runtimeObject.ObjectId < RuntimeStore.FIRST_USER_OBJECT_ID
                    || runtimeObject.ObjectId >= store.NextObjectId
                    || !objectIds.Add(runtimeObject.ObjectId))
                {
                    throw new InvalidOperationException(
                        $"Replay store '{store.StoreId}' contains invalid or duplicate object id {runtimeObject.ObjectId}.");
                }
                if (!runtimeObject.InstanceGuid.isValid
                    || !globalGuids.Add(runtimeObject.InstanceGuid))
                {
                    throw new InvalidOperationException(
                        $"Replay checkpoint contains invalid or duplicate instance GUID '{runtimeObject.InstanceGuid}'.");
                }
                if (runtimeObject.ParentObjectId
                    != RuntimeStore.STORE_ROOT_OBJECT_ID
                    && runtimeObject.ParentObjectId != RuntimeStoreStructureChange.NO_PARENT_ID
                    && !objectIds.Contains(runtimeObject.ParentObjectId))
                {
                    throw new InvalidOperationException(
                        $"Replay object '{store.StoreId}/{runtimeObject.ObjectId}' "
                        + $"references parent {runtimeObject.ParentObjectId} that was not declared first.");
                }
                if (runtimeObject.ParentObjectId == RuntimeStore.STORE_ROOT_OBJECT_ID && !store.HasRoot)
                {
                    throw new InvalidOperationException($"Replay object '{store.StoreId}/{runtimeObject.ObjectId}' requires the missing store root.");
                }

                var expectedSiblingIndex =
                    siblingCounts.GetValueOrDefault(
                        runtimeObject.ParentObjectId);
                if (runtimeObject.SiblingIndex != expectedSiblingIndex)
                {
                    throw new InvalidOperationException(
                        $"Replay object '{store.StoreId}/{runtimeObject.ObjectId}' has sibling index "
                        + $"{runtimeObject.SiblingIndex}; expected {expectedSiblingIndex}.");
                }
                siblingCounts[runtimeObject.ParentObjectId] =
                    expectedSiblingIndex + 1;
                ValidateObjectAsset(runtimeObject);
            }
        }

        private void ValidateObjectAsset(
            RuntimeStoresReplayObjectSnapshot runtimeObject)
        {
            if (!runtimeObject.AssetGuid.isValid
                || string.IsNullOrWhiteSpace(
                    runtimeObject.MaterializedContentHash)
                || runtimeObject.PatchPayload == null
                || runtimeObject.PatchPayload.Length > MAX_PATCH_BYTES)
            {
                throw new InvalidOperationException(
                    $"Replay object {runtimeObject.ObjectId} has an invalid exact GA identity or patch.");
            }

            var blueprint = _templates.ResolveStrict(
                new GameAssetReference(runtimeObject.ExactAssetKey),
                _assetLock);
            if (blueprint.Asset.AssetGuid != runtimeObject.AssetGuid
                || blueprint.Asset.ExactKey
                != runtimeObject.ExactAssetKey
                || !string.Equals(
                    blueprint.Asset.MaterializedContentHash,
                    runtimeObject.MaterializedContentHash,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Replay object {runtimeObject.ObjectId} exact GameAsset "
                    + $"'{runtimeObject.ExactAssetKey}' no longer matches the installed dependency.");
            }

            var patch = _patchCodec.Decode(runtimeObject.PatchPayload);
            if (!string.Equals(
                    patch.SchemaHash,
                    _templates.CodecRegistry.SchemaHash,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Replay object {runtimeObject.ObjectId} patch schema '{patch.SchemaHash}' "
                    + $"does not match runtime schema '{_templates.CodecRegistry.SchemaHash}'.");
            }
        }

        private RuntimeReplayObjectReferenceClosure BuildReferenceClosure(
            RuntimeStoresReplaySnapshot snapshot)
        {
            var stableInstances =
                new Dictionary<
                    RuntimeReplayStableObjectKey,
                    RuntimeInstance>();
            var referencesByRuntimeId =
                new Dictionary<
                    (FixedString32Bytes StoreId, long ObjectId),
                    RuntimePatchObjectReference>();

            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var store = snapshot.Stores[storeIndex];
                for (var objectIndex = 0;
                     objectIndex < store.Objects.Count;
                     objectIndex++)
                {
                    var runtimeObject = store.Objects[objectIndex];
                    var key = new RuntimeReplayStableObjectKey(
                        store.StoreId,
                        runtimeObject.InstanceGuid);
                    var runtimeInstance = new RuntimeInstance
                    {
                        StoreId = store.StoreId,
                        Id = runtimeObject.ObjectId,
                        Epoch = 1u,
                    };
                    stableInstances.Add(key, runtimeInstance);
                    referencesByRuntimeId.Add(
                        (store.StoreId, runtimeObject.ObjectId),
                        new RuntimePatchObjectReference(
                            store.StoreId,
                            runtimeObject.InstanceGuid));
                }
            }

            var patchContext = new RuntimePersistentPatchCodecContext(
                value =>
                {
                    if (!referencesByRuntimeId.TryGetValue(
                            (value.StoreId, value.Id),
                            out var reference))
                    {
                        throw new InvalidOperationException(
                            $"Replay materialization reference "
                            + $"'{value.StoreId}/{value.Id}' is outside the "
                            + "validated RuntimeStore closure.");
                    }

                    return reference;
                },
                reference =>
                {
                    var key = new RuntimeReplayStableObjectKey(
                        reference.StoreId,
                        reference.ObjectGuid);
                    if (!stableInstances.TryGetValue(
                            key,
                            out var runtimeInstance))
                    {
                        throw new InvalidOperationException(
                            $"Replay persistent reference "
                            + $"'{reference.StoreId}/{reference.ObjectGuid}' "
                            + "is outside the validated RuntimeStore closure.");
                    }

                    return runtimeInstance;
                });

            var entries =
                new List<RuntimeReplayObjectReferenceClosureEntry>(
                    stableInstances.Count);
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var store = snapshot.Stores[storeIndex];
                for (var objectIndex = 0;
                     objectIndex < store.Objects.Count;
                     objectIndex++)
                {
                    var source = store.Objects[objectIndex];
                    var materialized = _templates.Materialize(
                        new GameAssetInstance(
                            source.InstanceGuid,
                            new GameAssetReference(
                                source.ExactAssetKey),
                            _patchCodec.Decode(source.PatchPayload)),
                        _assetLock,
                        patchContext);
                    var componentTypeIds = new uint[
                        materialized.Components.Count];
                    for (var componentIndex = 0;
                         componentIndex < materialized.Components.Count;
                         componentIndex++)
                    {
                        var component =
                            materialized.Components[componentIndex]
                            ?? throw new InvalidOperationException(
                                $"Replay object "
                                + $"'{store.StoreId}/{source.InstanceGuid}' "
                                + "materialized a null runtime component.");
                        if (!RuntimeComponentTypeRegistry.TryGetId(
                                component.GetType(),
                                out componentTypeIds[componentIndex]))
                        {
                            throw new InvalidOperationException(
                                $"Replay object "
                                + $"'{store.StoreId}/{source.InstanceGuid}' "
                                + $"materialized unregistered runtime component "
                                + $"'{component.GetType().FullName}'.");
                        }
                    }

                    entries.Add(
                        new RuntimeReplayObjectReferenceClosureEntry(
                            new RuntimeReplayObjectRef(
                                store.StoreId,
                                source.InstanceGuid),
                            componentTypeIds));
                }
            }

            return new RuntimeReplayObjectReferenceClosure(entries);
        }

        private void RestoreSnapshot(RuntimeStoresReplaySnapshot snapshot)
        {
            if (snapshot.Stores.Count == 0)
            {
                throw new InvalidOperationException(
                    "Runtime-store replay checkpoint cannot publish an empty authoritative store group.");
            }

            using var stage = PrepareStage(snapshot);
            stage.Publish();
            PlaybackProjectionCommands();
        }

        private RuntimeStoresReplayCheckpointStage PrepareStage(
            RuntimeStoresReplaySnapshot snapshot)
        {
            var stagedStores = new List<RuntimeStore>(
                snapshot.Stores.Count);
            var stagedById =
                new Dictionary<FixedString32Bytes, RuntimeStore>();
            var stableInstances =
                new Dictionary<RuntimeReplayStableObjectKey, RuntimeInstance>();
            var directions =
                new Dictionary<FixedString32Bytes, StoreNetDir>();
            try
            {
                PrepareStagedStores(
                    snapshot,
                    stagedStores,
                    stagedById,
                    stableInstances,
                    directions);
                var patchContext = CreateStagedPatchContext(
                    stagedById,
                    stableInstances);
                MaterializeStagedStores(
                    snapshot,
                    stagedById,
                    patchContext);
                MaterializeStagedRoots(snapshot, stagedById, patchContext);
                ProjectStagedStores(snapshot, stagedById);
                for (var i = 0; i < snapshot.Stores.Count; i++)
                {
                    var source = snapshot.Stores[i];
                    var staged = stagedById[source.StoreId];
                    staged.FlushToQuiescence();
                }
                PlaybackProjectionCommands();
                for (var i = 0; i < snapshot.Stores.Count; i++)
                {
                    var source = snapshot.Stores[i];
                    var staged = stagedById[source.StoreId];
                    staged.RestoreObjectIdAllocator(source.NextObjectId);
                    _stores.FinalizeRestoredSnapshot(
                        staged,
                        source.CapturedRevision);
                }

                return new RuntimeStoresReplayCheckpointStage(
                    this,
                    stagedStores,
                    stagedById,
                    patchContext,
                    stage =>
                    {
                        try
                        {
                            _stores.PublishPreparedRestoreStores(
                                stagedStores,
                                directions,
                                replaceRealm: false);
                        }
                        finally
                        {
                            // Publication can commit before a binding observer throws.
                            // The registry, rather than callback completion, owns this boundary.
                            if (stagedStores.All(store =>
                                    _stores.TryGetRuntimeStore(store.Id, store.Realm, out var published)
                                    && ReferenceEquals(published, store)))
                            {
                                stage.MarkPublished();
                            }
                        }
                    },
                    () => RetireStagedStores(stagedStores));
            }
            catch
            {
                RetireStagedStores(stagedStores);
                throw;
            }
        }

        private void PrepareStagedStores(
            RuntimeStoresReplaySnapshot snapshot,
            List<RuntimeStore> stagedStores,
            Dictionary<FixedString32Bytes, RuntimeStore> stagedById,
            Dictionary<RuntimeReplayStableObjectKey, RuntimeInstance>
                stableInstances,
            Dictionary<FixedString32Bytes, StoreNetDir> directions)
        {
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var source = snapshot.Stores[storeIndex];
                var staged = _stores.PrepareRestoreStore(
                    source.StoreId,
                    _realm);
                stagedStores.Add(staged);
                stagedById.Add(source.StoreId, staged);
                directions.Add(source.StoreId, source.NetDirection);
                for (var objectIndex = 0;
                     objectIndex < source.Objects.Count;
                     objectIndex++)
                {
                    var sourceObject = source.Objects[objectIndex];
                    stableInstances.Add(
                        new RuntimeReplayStableObjectKey(
                            source.StoreId,
                            sourceObject.InstanceGuid),
                        new RuntimeInstance
                        {
                            StoreId = source.StoreId,
                            Id = sourceObject.ObjectId,
                            Epoch = staged.Epoch,
                        });
                }
            }
        }

        private RuntimePersistentPatchCodecContext CreateStagedPatchContext(
            IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stagedById,
            IReadOnlyDictionary<
                RuntimeReplayStableObjectKey,
                RuntimeInstance> stableInstances)
        {
            return new RuntimePersistentPatchCodecContext(
                value =>
                {
                    if (!stagedById.TryGetValue(
                            value.StoreId,
                            out var store)
                        || value.Epoch != store.Epoch
                        || !store.TryTakeRO(
                            value.Id,
                            out var runtimeObject)
                        || runtimeObject == null)
                    {
                        throw new InvalidOperationException(
                            $"Staged runtime reference '{value.StoreId}/{value.Id}' epoch {value.Epoch} is not materialized.");
                    }

                    return new RuntimePatchObjectReference(
                        value.StoreId,
                        runtimeObject.GUID);
                },
                reference =>
                {
                    var key = new RuntimeReplayStableObjectKey(
                        reference.StoreId,
                        reference.ObjectGuid);
                    if (!stableInstances.TryGetValue(
                            key,
                            out var runtimeInstance))
                    {
                        throw new InvalidOperationException(
                            $"Replay persistent reference '{reference.StoreId}/{reference.ObjectGuid}' is outside the restored store closure.");
                    }

                    return runtimeInstance;
                });
        }

        private void MaterializeStagedStores(
            RuntimeStoresReplaySnapshot snapshot,
            IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stagedById,
            RuntimePersistentPatchCodecContext patchContext)
        {
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var source = snapshot.Stores[storeIndex];
                var staged = stagedById[source.StoreId];
                if (source.HasRoot)
                {
                    staged.TakeRootRW();
                }
                for (var objectIndex = 0;
                     objectIndex < source.Objects.Count;
                     objectIndex++)
                {
                    var sourceObject = source.Objects[objectIndex];
                    staged.Spawn(
                        sourceObject.ObjectId,
                        new GameAssetInstance(
                            sourceObject.InstanceGuid,
                            new GameAssetReference(
                                sourceObject.ExactAssetKey),
                            _patchCodec.Decode(
                                sourceObject.PatchPayload)),
                        _assetLock,
                        _templates,
                        patchContext,
                        sourceObject.ParentObjectId
                        == RuntimeStoreStructureChange.NO_PARENT_ID
                            ? null
                            : sourceObject.ParentObjectId,
                        sourceObject.SiblingIndex);
                }
            }
        }

        private void MaterializeStagedRoots(RuntimeStoresReplaySnapshot snapshot, IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stagedById, RuntimePersistentPatchCodecContext patchContext)
        {
            var patchEngine = new RuntimeObjectPatchEngine(_templates.CodecRegistry, patchContext);
            for (var storeIndex = 0; storeIndex < snapshot.Stores.Count; storeIndex++)
            {
                var source = snapshot.Stores[storeIndex];
                var patch = _patchCodec.Decode(source.RootPatchPayload);
                if (patch.IsEmpty)
                {
                    continue;
                }

                var components = patchEngine.ApplyPatch(null, patch);
                if (components.Count != patch.Components.Count)
                {
                    throw new InvalidOperationException($"Replay store '{source.StoreId}' root patch did not materialize every component.");
                }
                var root = stagedById[source.StoreId].TakeRootRW();
                foreach (var pair in components.OrderBy(pair => pair.Key))
                {
                    if (pair.Value == null || pair.Value.GetType() != _templates.CodecRegistry.Get(pair.Key).ComponentRuntimeType)
                    {
                        throw new InvalidOperationException($"Replay store '{source.StoreId}' root patch materialized an invalid component {pair.Key}.");
                    }
                    root.AddOrReplaceById(pair.Key, pair.Value);
                }
            }
        }

        private static void ProjectStagedStores(
            RuntimeStoresReplaySnapshot snapshot,
            IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> stagedById)
        {
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var source = snapshot.Stores[storeIndex];
                var staged = stagedById[source.StoreId];
                for (var objectIndex = 0;
                     objectIndex < source.Objects.Count;
                     objectIndex++)
                {
                    var sourceObject = source.Objects[objectIndex];
                    if (sourceObject.ParentObjectId == RuntimeStoreStructureChange.NO_PARENT_ID || sourceObject.ParentObjectId == RuntimeStore.STORE_ROOT_OBJECT_ID)
                    {
                        staged.CreateEntitySubtree(
                            sourceObject.ObjectId,
                            stagedById);
                    }
                }
            }
        }

        private void PlaybackProjectionCommands()
        {
            RuntimeCheckpointProjectionBarrier.Playback(_world);
        }

        private void RetireStagedStores(
            IReadOnlyList<RuntimeStore> stagedStores)
        {
            for (var i = 0; i < stagedStores.Count; i++)
            {
                stagedStores[i]?.Retire();
            }

            if (stagedStores.Count > 0)
            {
                PlaybackProjectionCommands();
            }
        }

        private static void WriteSnapshot(
            RuntimeReplayCheckpointWriter writer,
            RuntimeStoresReplaySnapshot snapshot,
            bool includeRevision)
        {
            writer.WriteInt32(snapshot.Stores.Count);
            for (var storeIndex = 0;
                 storeIndex < snapshot.Stores.Count;
                 storeIndex++)
            {
                var store = snapshot.Stores[storeIndex];
                writer.WriteString(store.StoreId.ToString());
                writer.WriteByte((byte)store.Realm);
                writer.WriteByte((byte)store.NetDirection);
                if (includeRevision)
                {
                    writer.WriteUInt64(store.CapturedRevision);
                }
                writer.WriteInt64(store.NextObjectId);
                writer.WriteBoolean(store.HasRoot);
                writer.WriteBytes(store.RootPatchPayload);
                writer.WriteInt32(store.Objects.Count);
                for (var objectIndex = 0;
                     objectIndex < store.Objects.Count;
                     objectIndex++)
                {
                    var runtimeObject = store.Objects[objectIndex];
                    writer.WriteInt64(runtimeObject.ObjectId);
                    writer.WriteString(runtimeObject.InstanceGuid.ToString());
                    writer.WriteInt64(runtimeObject.ParentObjectId);
                    writer.WriteInt32(runtimeObject.SiblingIndex);
                    WriteGameAssetKey(
                        writer,
                        runtimeObject.ExactAssetKey);
                    writer.WriteString(runtimeObject.AssetGuid.ToString());
                    writer.WriteString(
                        runtimeObject.MaterializedContentHash);
                    writer.WriteBytes(runtimeObject.PatchPayload);
                }
            }
        }

        private static RuntimeStoresReplaySnapshot ReadSnapshot(
            RuntimeReplayCheckpointReader reader)
        {
            var snapshot = new RuntimeStoresReplaySnapshot();
            var storeCount = ReadCount(
                reader,
                MAX_STORES,
                "runtime store");
            for (var storeIndex = 0;
                 storeIndex < storeCount;
                 storeIndex++)
            {
                var storeIdText = reader.ReadString();
                if (string.IsNullOrWhiteSpace(storeIdText))
                {
                    throw new FormatException(
                        $"Replay runtime store {storeIndex} has no StoreId.");
                }

                var store = new RuntimeStoresReplayStoreSnapshot
                {
                    StoreId = new FixedString32Bytes(storeIdText),
                    Realm = (StoreRealm)reader.ReadByte(),
                    NetDirection = (StoreNetDir)reader.ReadByte(),
                    CapturedRevision = reader.ReadUInt64(),
                    NextObjectId = reader.ReadInt64(),
                    HasRoot = reader.ReadBoolean(),
                    RootPatchPayload = reader.ReadBytes(MAX_PATCH_BYTES),
                };
                var objectCount = ReadCount(
                    reader,
                    MAX_OBJECTS_PER_STORE,
                    "runtime object");
                for (var objectIndex = 0;
                     objectIndex < objectCount;
                     objectIndex++)
                {
                    store.Objects.Add(
                        new RuntimeStoresReplayObjectSnapshot
                        {
                            ObjectId = reader.ReadInt64(),
                            InstanceGuid = ReadHash128(
                                reader,
                                "instance GUID"),
                            ParentObjectId = reader.ReadInt64(),
                            SiblingIndex = reader.ReadInt32(),
                            ExactAssetKey = ReadGameAssetKey(reader),
                            AssetGuid = ReadHash128(
                                reader,
                                "asset GUID"),
                            MaterializedContentHash =
                                reader.ReadString(),
                            PatchPayload = reader.ReadBytes(
                                MAX_PATCH_BYTES),
                        });
                }
                snapshot.Stores.Add(store);
            }

            return snapshot;
        }

        private static int ReadCount(
            RuntimeReplayCheckpointReader reader,
            int maximum,
            string label)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > maximum)
            {
                throw new FormatException(
                    $"Replay {label} count {count} is outside 0..{maximum}.");
            }

            return count;
        }

        private static void WriteGameAssetKey(
            RuntimeReplayCheckpointWriter writer,
            in GameAssetKey key)
        {
            writer.WriteString(key.Mod);
            writer.WriteString(key.Type);
            writer.WriteString(key.Key);
            writer.WriteString(key.Version);
        }

        private static GameAssetKey ReadGameAssetKey(
            RuntimeReplayCheckpointReader reader)
        {
            return new GameAssetKey(
                reader.ReadString(),
                reader.ReadString(),
                reader.ReadString(),
                reader.ReadString());
        }

        private static Hash128 ReadHash128(
            RuntimeReplayCheckpointReader reader,
            string label)
        {
            var text = reader.ReadString();
            try
            {
                var value = Hash128.Parse(text);
                if (!value.isValid)
                {
                    throw new FormatException(
                        $"Replay {label} '{text}' is invalid.");
                }

                return value;
            }
            catch (Exception exception)
                when (exception is not FormatException)
            {
                throw new FormatException(
                    $"Replay {label} '{text}' is invalid.",
                    exception);
            }
        }
    }
}
