using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    public class RuntimeDeclaredStateCheckpointParticipant : IRuntimeReplayCheckpointParticipant, IRuntimeReplayCheckpointPrevalidator, IRuntimeReplayCheckpointSchemaFingerprintContributor
    {
        public const uint SECTION_ID = 0x00030000;
        public const uint SECTION_VERSION = 2;
        private const int MAX_KEY_BYTES = 512;
        private const int MAX_HASH_BYTES = 128;

        private readonly RuntimeSessionContext _context;
        private readonly StoreRealm _realm;
        private readonly GameAssetLibraryLock _assetLock;
        private readonly GameAssetTemplateCache _templates;
        private readonly RuntimeReplayStoreScope _scope;
        private readonly RuntimeStateComponentCodec[] _codecs;
        private readonly Dictionary<RuntimeStateAddress, RuntimeCheckpointRole> _roles;
        private readonly Dictionary<string, RuntimeStateComponentCodec> _byKey;
        private readonly Func<RuntimeStore, IEnumerable<RuntimeDeclaredStateObject>> _select;
        private readonly Action<RuntimeDeclaredStateCheckpointStage> _validate;

        public uint SectionId => SECTION_ID;
        public uint CurrentVersion => SECTION_VERSION;
        public string ProfileId { get; }
        public string ContentFingerprint { get; }
        public string LayoutFingerprint { get; }

        public RuntimeDeclaredStateCheckpointParticipant(RuntimeSessionContext context, StoreRealm realm, GameAssetLibraryLock assetLock, GameAssetTemplateCache templates, RuntimeReplayStoreScope storeScope, string profileId, string contentFingerprint, IEnumerable<RuntimeStateComponentCodec> codecs, IEnumerable<RuntimeCheckpointRole> roles, Func<RuntimeStore, IEnumerable<RuntimeDeclaredStateObject>> select, Action<RuntimeDeclaredStateCheckpointStage> validate = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _realm = realm;
            _assetLock = assetLock ?? throw new ArgumentNullException(nameof(assetLock));
            _templates = templates ?? throw new ArgumentNullException(nameof(templates));
            _scope = storeScope ?? throw new ArgumentNullException(nameof(storeScope));
            _select = select ?? throw new ArgumentNullException(nameof(select));
            _validate = validate;
            if (string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(contentFingerprint))
                throw new ArgumentException("A declared checkpoint requires profile and content identities.");
            if (!_assetLock.IsReadOnly)
                throw new ArgumentException("A declared checkpoint requires a sealed asset lock.", nameof(assetLock));
            if (_scope.Count > RuntimeStoresReplayCheckpointParticipant.MAX_STORES)
                throw new ArgumentException("The declared checkpoint Store scope is too large.", nameof(storeScope));

            ProfileId = profileId;
            ContentFingerprint = contentFingerprint;
            _codecs = codecs?.ToArray() ?? throw new ArgumentNullException(nameof(codecs));
            _roles = (roles ?? throw new ArgumentNullException(nameof(roles))).ToDictionary(role => role.Address);
            _byKey = new Dictionary<string, RuntimeStateComponentCodec>(_codecs.Length, StringComparer.Ordinal);
            foreach (var codec in _codecs)
            {
                if (codec == null || string.IsNullOrWhiteSpace(codec.SchemaKey) || string.IsNullOrWhiteSpace(codec.LayoutFingerprint) || !_roles.ContainsKey(codec.Address))
                    throw new ArgumentException("The declared checkpoint has an invalid component codec.", nameof(codecs));
                if (!_byKey.TryAdd(codec.SchemaKey, codec))
                    throw new ArgumentException($"Declared checkpoint schema '{codec.SchemaKey}' is registered twice.", nameof(codecs));
            }

            using var writer = new RuntimeReplayCheckpointWriter();
            writer.WriteInt32(_codecs.Length);
            foreach (var codec in _codecs.OrderBy(codec => codec.SchemaKey, StringComparer.Ordinal))
            {
                writer.WriteString(codec.SchemaKey);
                writer.WriteByte((byte)codec.Address);
                writer.WriteString(codec.LayoutFingerprint);
            }

            LayoutFingerprint = RuntimeReplayHash.ToHex(writer.CalculateSha256());
        }

        public void AppendCheckpointSchemaFingerprint(RuntimeReplayCheckpointWriter writer)
        {
            writer.WriteString(ProfileId);
            writer.WriteString(LayoutFingerprint);
        }

        public void Capture(RuntimeReplayCheckpointWriter writer) => WriteSnapshot(writer, CaptureSnapshot(), includeStoreProgress: true);

        public void AppendFingerprint(RuntimeReplayCheckpointWriter writer) => WriteSnapshot(writer, CaptureSnapshot(), includeStoreProgress: false);

        public void Prevalidate(RuntimeReplayCheckpointReader reader)
        {
            ReadSnapshot(reader);
        }

        public void Restore(RuntimeReplayCheckpointReader reader)
        {
            using var stage = PrepareRestoreStage(reader);
            stage.Publish();
        }

        public RuntimeDeclaredStateCheckpointStage PrepareRestoreStage(RuntimeReplayCheckpointRestorePlan plan)
        {
            if (plan == null)
                throw new ArgumentNullException(nameof(plan));
            if (!plan.Registry.TryTakeParticipant<RuntimeDeclaredStateCheckpointParticipant>(out var owner) || !ReferenceEquals(owner, this) || !string.Equals(plan.TargetSchemaHash, plan.Registry.SchemaHash, StringComparison.Ordinal))
                throw new InvalidOperationException("The restore plan belongs to a different declared checkpoint participant.");

            var section = plan.Sections.FirstOrDefault(candidate => candidate.SectionId == SectionId);
            if (section == null || section.SectionVersion != CurrentVersion)
                throw new InvalidOperationException($"The prepared declared checkpoint section {SectionId} does not match version {CurrentVersion}.");

            using var reader = new RuntimeReplayCheckpointReader(section.Pages, section.PayloadLength, RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES);
            return PrepareRestoreStage(reader);
        }

        public RuntimeDeclaredStateCheckpointStage PrepareRestoreStage(RuntimeReplayCheckpointReader reader)
        {
            var life = RequireLife();
            var snapshots = ReadSnapshot(reader);
            reader.RequireEnd();
            if (!life.IsCurrent)
                throw new OperationCanceledException("The runtime life ended before declared checkpoint preparation.");

            var stores = new RuntimeStore[snapshots.Length];
            var objects = new Dictionary<FixedString32Bytes, Dictionary<Hash128, GameRuntimeObject>>();
            var directions = snapshots.ToDictionary(snapshot => snapshot.Id, snapshot => snapshot.Direction);
            try
            {
                for (var i = 0; i < snapshots.Length; i++)
                {
                    var snapshot = snapshots[i];
                    var store = _context.Stores.PrepareRestoreStore(snapshot.Id, _realm);
                    stores[i] = store;
                    if (snapshot.HasRoot)
                        store.TakeRootRW();

                    var byGuid = new Dictionary<Hash128, GameRuntimeObject>(snapshot.Objects.Length);
                    objects.Add(store.Id, byGuid);
                    foreach (var row in snapshot.Objects.OrderBy(row => _roles[row.Address].RestoreOrder).ThenBy(row => row.Guid.ToString(), StringComparer.Ordinal))
                    {
                        var instance = new GameAssetInstance(row.Guid, new GameAssetReference(row.Asset.ExactKey), patch: null);
                        byGuid.Add(row.Guid, store.Spawn(instance, _assetLock, _templates));
                    }
                }

                var stage = new RuntimeDeclaredStateCheckpointStage(life, stores, directions);
                foreach (var snapshot in snapshots)
                {
                    var store = stage.TakeStore(snapshot.Id);
                    var byGuid = objects[store.Id];
                    foreach (var row in snapshot.Objects.Where(row => row.Parent != RuntimeDeclaredStateParent.None).OrderBy(row => row.SiblingIndex))
                    {
                        var parentId = row.Parent == RuntimeDeclaredStateParent.StoreRoot ? RuntimeStore.STORE_ROOT_OBJECT_ID : byGuid[row.ParentGuid].InstanceId;
                        if (!store.AttachChild(parentId, byGuid[row.Guid].InstanceId, row.SiblingIndex))
                            throw new InvalidOperationException($"Declared checkpoint object '{store.Id}/{row.Guid}' has an invalid or cyclic parent.");
                    }

                    foreach (var row in snapshot.Objects)
                    {
                        EstablishPresence(store, byGuid[row.Guid], row);
                    }
                }

                RuntimeStore FindStore(FixedString32Bytes id) => stage.TryTakeStore(id, out var store) ? store : null;
                bool Includes(RuntimeStore store, GameRuntimeObject value) => objects.TryGetValue(store.Id, out var byGuid) && byGuid.TryGetValue(value.GUID, out var selected) && ReferenceEquals(value, selected);

                foreach (var snapshot in snapshots)
                {
                    var store = stage.TakeStore(snapshot.Id);
                    foreach (var row in snapshot.Objects)
                    {
                        var target = objects[store.Id][row.Guid];
                        var references = new RuntimeStateReferences(store, target, FindStore, Includes);
                        foreach (var entry in row.Components)
                        {
                            var codec = _byKey[entry.Key];
                            try
                            {
                                codec.Restore(store.TakeRW(target.InstanceId), entry.Value, references);
                            }
                            catch (Exception exception)
                            {
                                throw StateFailure("fact restore", store, row.Guid, codec.SchemaKey, exception);
                            }
                        }
                    }
                }

                Complete(snapshots, stage, objects);
                try
                {
                    _validate?.Invoke(stage);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Declared checkpoint domain validation failed for profile '{ProfileId}': {exception.Message}", exception);
                }

                if (!life.IsCurrent)
                    throw new OperationCanceledException("The runtime life ended while preparing a declared checkpoint.");

                foreach (var snapshot in snapshots)
                {
                    var store = stage.TakeStore(snapshot.Id);
                    store.RestoreObjectIdAllocator(snapshot.NextObjectId);
                    _context.Stores.FinalizeRestoredSnapshot(store, snapshot.Revision);
                }

                stage.MarkReady();
                return stage;
            }
            catch (Exception failure)
            {
                try
                {
                    RuntimeDeclaredStateCheckpointStage.Abort(stores);
                }
                catch (Exception abortFailure)
                {
                    throw new AggregateException("Declared checkpoint preparation and cleanup failed.", failure, abortFailure);
                }
                throw;
            }
        }

        private void EstablishPresence(RuntimeStore store, GameRuntimeObject target, RuntimeDeclaredStateObjectSnapshot row)
        {
            foreach (var codec in _codecs)
            {
                var present = codec.IsPresent(target);
                if (codec.Address != row.Address)
                {
                    if (present)
                        throw new InvalidOperationException($"Declared checkpoint object '{store.Id}/{row.Guid}' contains schema '{codec.SchemaKey}' outside its address '{row.Address}'.");
                    continue;
                }

                var required = row.Components.ContainsKey(codec.SchemaKey);
                if (required == present)
                    continue;

                try
                {
                    var writable = store.TakeRW(target.InstanceId);
                    if (required)
                        codec.EnsurePresent(writable);
                    else
                        codec.Remove(writable);
                }
                catch (Exception exception)
                {
                    throw StateFailure("component presence", store, row.Guid, codec.SchemaKey, exception);
                }
            }
        }

        private void Complete(RuntimeDeclaredStateStoreSnapshot[] snapshots, RuntimeDeclaredStateCheckpointStage stage, Dictionary<FixedString32Bytes, Dictionary<Hash128, GameRuntimeObject>> objects)
        {
            // The generator supplies the order of domain dependencies. Every fact and reference is installed first.
            foreach (var codec in _codecs)
            {
                foreach (var snapshot in snapshots)
                {
                    var store = stage.TakeStore(snapshot.Id);
                    foreach (var row in snapshot.Objects)
                    {
                        if (!row.Components.ContainsKey(codec.SchemaKey))
                            continue;
                        try
                        {
                            codec.Complete(store.TakeRW(objects[store.Id][row.Guid].InstanceId));
                        }
                        catch (Exception exception)
                        {
                            throw StateFailure("restore handler", store, row.Guid, codec.SchemaKey, exception);
                        }
                    }
                }
            }
        }

        private RuntimeDeclaredStateStoreSnapshot[] CaptureSnapshot()
        {
            var life = RequireLife();
            var registry = _context.Stores;
            var stores = new Dictionary<FixedString32Bytes, RuntimeStore>();
            for (var i = 0; i < _scope.Count; i++)
            {
                var id = _scope.TakeStoreId(i);
                if (!registry.TryGetRuntimeStore(id, _realm, out var store) || store.Retired || store.IsFlushInProgress)
                    throw new InvalidOperationException($"Declared checkpoint requires a live, idle Store '{id}'.");

                stores.Add(id, store);
            }

            FlushCohort(stores.Values);
            var versions = stores.ToDictionary(entry => entry.Key, entry => entry.Value.DirtyPublishVersion);
            var selections = stores.ToDictionary(entry => entry.Key, entry => CaptureSelection(entry.Value));
            RuntimeStore FindStore(FixedString32Bytes id) => stores.TryGetValue(id, out var store) ? store : null;
            bool Includes(RuntimeStore store, GameRuntimeObject value) => selections.TryGetValue(store.Id, out var selected) && selected.TryGetValue(value.InstanceId, out var row) && ReferenceEquals(row.Value, value);

            var result = new RuntimeDeclaredStateStoreSnapshot[_scope.Count];
            for (var i = 0; i < result.Length; i++)
            {
                var id = _scope.TakeStoreId(i);
                var store = stores[id];
                var selected = selections[id];
                var siblingIndices = new Dictionary<long, int>();
                var indexedParents = new HashSet<long>();
                var rows = new RuntimeDeclaredStateObjectSnapshot[selected.Count];
                var next = 0;
                foreach (var choice in selected.Values)
                {
                    var target = choice.Value;
                    var references = new RuntimeStateReferences(store, target, FindStore, Includes);
                    var components = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    foreach (var codec in _codecs)
                    {
                        if (!codec.IsPresent(target))
                            continue;
                        if (codec.Address != choice.Address)
                            throw new InvalidOperationException($"Selected object '{store.Id}/{target.GUID}' contains schema '{codec.SchemaKey}' outside its address '{choice.Address}'.");
                        try
                        {
                            components.Add(codec.SchemaKey, codec.Capture(target, references));
                        }
                        catch (Exception exception)
                        {
                            throw StateFailure("fact capture", store, target.GUID, codec.SchemaKey, exception);
                        }
                    }

                    var parentKind = RuntimeDeclaredStateParent.None;
                    var parentGuid = default(Hash128);
                    var siblingIndex = -1;
                    if (store.TryTakeParentRO(target.InstanceId, out var parent))
                    {
                        if (parent.InstanceId == RuntimeStore.STORE_ROOT_OBJECT_ID)
                            parentKind = RuntimeDeclaredStateParent.StoreRoot;
                        else
                        {
                            if (!Includes(store, parent))
                                throw new InvalidOperationException($"Selected object '{store.Id}/{target.GUID}' has an out-of-scope parent '{parent.GUID}'.");
                            parentKind = RuntimeDeclaredStateParent.Object;
                            parentGuid = parent.GUID;
                        }

                        if (indexedParents.Add(parent.InstanceId))
                        {
                            store.TryTakeChildren(parent.InstanceId, out var children);
                            var index = 0;
                            foreach (var child in children)
                            {
                                if (selected.ContainsKey(child))
                                    siblingIndices.Add(child, index++);
                            }
                        }

                        siblingIndex = siblingIndices[target.InstanceId];
                    }

                    rows[next++] = new RuntimeDeclaredStateObjectSnapshot(target.GUID, choice.Address, parentKind, parentGuid, siblingIndex, target.Origin.Asset, components);
                }

                result[i] = new RuntimeDeclaredStateStoreSnapshot(id, registry.GetNetDir(id), store.StoreRevision, store.NextObjectId, store.TryTakeRO(RuntimeStore.STORE_ROOT_OBJECT_ID, out _), rows);
                ValidateStore(result[i]);
            }

            if (!life.IsCurrent || stores.Any(entry => entry.Value.Retired || entry.Value.DirtyPublishVersion != versions[entry.Key] || !ReferenceEquals(registry.GetRuntimeStore(entry.Key, _realm), entry.Value) || entry.Value.FlushToQuiescence() != 0))
                throw new InvalidOperationException("The declared checkpoint Store cohort changed during capture.");

            return result;
        }

        private static void FlushCohort(IEnumerable<RuntimeStore> stores)
        {
            // A Store observer can schedule a different Store after its pass.
            const int maxPasses = 64;
            for (var pass = 0; pass < maxPasses; pass++)
            {
                var flushes = 0;
                foreach (var store in stores)
                {
                    flushes += store.FlushToQuiescence();
                }

                if (flushes == 0)
                    return;
            }

            throw new InvalidOperationException("The declared checkpoint Store cohort did not reach quiescence.");
        }

        private Dictionary<long, RuntimeDeclaredStateObject> CaptureSelection(RuntimeStore store)
        {
            var selected = new Dictionary<long, RuntimeDeclaredStateObject>();
            foreach (var choice in _select(store))
            {
                var value = choice.Value;
                if (value == null || value.InstanceId < RuntimeStore.FIRST_USER_OBJECT_ID || !store.TryTakeRO(value.InstanceId, out var live) || !ReferenceEquals(live, value) || !value.GUID.isValid || value.Origin.InstanceGuid != value.GUID || !_roles.ContainsKey(choice.Address))
                    throw new InvalidOperationException($"Declared checkpoint selection contains an invalid or foreign object in Store '{store.Id}'.");
                if (!selected.TryAdd(value.InstanceId, choice))
                    throw new InvalidOperationException($"Declared checkpoint selected object '{store.Id}/{value.GUID}' twice.");
            }

            return selected;
        }

        private RuntimeSessionLife RequireLife()
        {
            var life = _context.CurrentLife;
            if (life?.IsCurrent != true)
                throw new InvalidOperationException("A declared checkpoint requires a current runtime life.");

            return life;
        }

        private static InvalidOperationException StateFailure(string operation, RuntimeStore store, Hash128 guid, string schemaKey, Exception exception) =>
            new($"Declared checkpoint {operation} failed for '{store.Id}/{guid}' schema '{schemaKey}': {exception.Message}", exception);

        private void WriteSnapshot(RuntimeReplayCheckpointWriter writer, RuntimeDeclaredStateStoreSnapshot[] snapshots, bool includeStoreProgress)
        {
            writer.WriteString(ProfileId);
            writer.WriteString(LayoutFingerprint);
            writer.WriteString(ContentFingerprint);
            writer.WriteByte((byte)_realm);
            writer.WriteInt32(snapshots.Length);
            foreach (var snapshot in snapshots)
            {
                writer.WriteFixedString32Bytes(snapshot.Id);
                writer.WriteByte((byte)snapshot.Direction);
                if (includeStoreProgress)
                {
                    writer.WriteUInt64(snapshot.Revision);
                    writer.WriteInt64(snapshot.NextObjectId);
                }

                writer.WriteBoolean(snapshot.HasRoot);
                writer.WriteInt32(snapshot.Objects.Length);
                foreach (var row in snapshot.Objects.OrderBy(row => row.Guid.ToString(), StringComparer.Ordinal))
                {
                    writer.WriteString(row.Guid.ToString());
                    writer.WriteByte((byte)row.Address);
                    writer.WriteByte((byte)row.Parent);
                    if (row.Parent == RuntimeDeclaredStateParent.Object)
                        writer.WriteString(row.ParentGuid.ToString());

                    writer.WriteInt32(row.SiblingIndex);
                    writer.WriteString(row.Asset.ExactKey.Mod);
                    writer.WriteString(row.Asset.ExactKey.Type);
                    writer.WriteString(row.Asset.ExactKey.Key);
                    writer.WriteString(row.Asset.ExactKey.Version);
                    writer.WriteString(row.Asset.AssetGuid.ToString());
                    writer.WriteString(row.Asset.MaterializedContentHash);
                    writer.WriteInt32(row.Components.Count);
                    foreach (var entry in row.Components.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        writer.WriteString(entry.Key);
                        writer.WriteBytes(entry.Value);
                    }
                }
            }
        }

        private RuntimeDeclaredStateStoreSnapshot[] ReadSnapshot(RuntimeReplayCheckpointReader reader)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            var profile = reader.ReadString(MAX_KEY_BYTES);
            if (!string.Equals(profile, ProfileId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Declared checkpoint profile '{profile}' does not match '{ProfileId}'.");

            var layout = reader.ReadString(MAX_HASH_BYTES);
            if (!string.Equals(layout, LayoutFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException($"Declared checkpoint schema '{layout}' does not match '{LayoutFingerprint}'.");

            var content = reader.ReadString(MAX_KEY_BYTES);
            if (!string.Equals(content, ContentFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException($"Declared checkpoint content '{content}' does not match '{ContentFingerprint}'.");

            var realm = (StoreRealm)reader.ReadByte();
            if (realm != _realm)
                throw new InvalidOperationException($"Declared checkpoint realm '{realm}' does not match '{_realm}'.");

            var count = reader.ReadInt32();
            if (count != _scope.Count)
                throw new FormatException($"Declared checkpoint contains {count} Stores instead of {_scope.Count} required by the profile.");

            var snapshots = new RuntimeDeclaredStateStoreSnapshot[count];
            var seen = new HashSet<FixedString32Bytes>();
            for (var i = 0; i < snapshots.Length; i++)
            {
                var id = reader.ReadFixedString32Bytes();
                if (!_scope.Contains(id) || !seen.Add(id))
                    throw new FormatException($"Declared checkpoint Store '{id}' is repeated or outside the profile.");

                var direction = (StoreNetDir)reader.ReadByte();
                var revision = reader.ReadUInt64();
                var nextObjectId = reader.ReadInt64();
                var hasRoot = reader.ReadBoolean();
                var objectCount = ReadCount(reader, RuntimeStoresReplayCheckpointParticipant.MAX_OBJECTS_PER_STORE, "object");
                var rows = new RuntimeDeclaredStateObjectSnapshot[objectCount];
                for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
                {
                    rows[rowIndex] = ReadObject(reader);
                }

                var ordered = rows.OrderBy(row => row.Guid.ToString(), StringComparer.Ordinal).ToArray();
                snapshots[i] = new RuntimeDeclaredStateStoreSnapshot(id, direction, revision, nextObjectId, hasRoot, ordered);
                ValidateStore(snapshots[i]);
            }

            Array.Sort(snapshots, (left, right) => left.Id.CompareTo(right.Id));
            return snapshots;
        }

        private RuntimeDeclaredStateObjectSnapshot ReadObject(RuntimeReplayCheckpointReader reader)
        {
            var guid = ReadGuid(reader, "object");
            var address = (RuntimeStateAddress)reader.ReadByte();
            if (!_roles.ContainsKey(address))
                throw new FormatException($"Declared checkpoint object '{guid}' has unknown address '{address}'.");

            var parent = (RuntimeDeclaredStateParent)reader.ReadByte();
            if (parent is not (RuntimeDeclaredStateParent.None or RuntimeDeclaredStateParent.StoreRoot or RuntimeDeclaredStateParent.Object))
                throw new FormatException($"Declared checkpoint object '{guid}' has unknown parent kind '{parent}'.");

            var parentGuid = parent == RuntimeDeclaredStateParent.Object ? ReadGuid(reader, "parent") : default;
            var siblingIndex = reader.ReadInt32();
            var assetKey = new GameAssetKey
            {
                Mod = reader.ReadString(MAX_KEY_BYTES),
                Type = reader.ReadString(MAX_KEY_BYTES),
                Key = reader.ReadString(MAX_KEY_BYTES),
                Version = reader.ReadString(MAX_KEY_BYTES),
            };
            var asset = new ResolvedGameAssetReference(assetKey, ReadGuid(reader, "asset"), reader.ReadString(MAX_HASH_BYTES));
            var componentCount = ReadCount(reader, _codecs.Length, "component");
            var components = new Dictionary<string, byte[]>(componentCount, StringComparer.Ordinal);
            for (var i = 0; i < componentCount; i++)
            {
                var key = reader.ReadString(MAX_KEY_BYTES);
                if (key == null || !_byKey.TryGetValue(key, out var codec) || codec.Address != address)
                    throw new FormatException($"Declared checkpoint object '{guid}' contains unknown or misplaced schema '{key}'.");

                var payload = reader.ReadBytes(RuntimeStoresReplayCheckpointParticipant.MAX_PATCH_BYTES);
                if (payload == null || !components.TryAdd(key, payload))
                    throw new FormatException($"Declared checkpoint object '{guid}' contains a null or repeated schema '{key}'.");
            }

            return new RuntimeDeclaredStateObjectSnapshot(guid, address, parent, parentGuid, siblingIndex, asset, components);
        }

        private void ValidateStore(RuntimeDeclaredStateStoreSnapshot snapshot)
        {
            if (snapshot.Direction is not (StoreNetDir.None or StoreNetDir.C2S or StoreNetDir.S2C))
                throw new FormatException($"Declared checkpoint Store '{snapshot.Id}' has unknown network direction '{snapshot.Direction}'.");
            if (snapshot.Objects.Length > RuntimeStoresReplayCheckpointParticipant.MAX_OBJECTS_PER_STORE || snapshot.NextObjectId < RuntimeStore.FIRST_USER_OBJECT_ID + snapshot.Objects.Length)
                throw new FormatException($"Declared checkpoint Store '{snapshot.Id}' has an invalid object count or allocator.");

            var guids = new HashSet<Hash128>();
            var singletons = new HashSet<RuntimeStateAddress>();
            foreach (var row in snapshot.Objects)
            {
                if (!row.Guid.isValid || !guids.Add(row.Guid))
                    throw new FormatException($"Declared checkpoint Store '{snapshot.Id}' contains invalid or duplicate object GUID '{row.Guid}'.");
                if (_roles[row.Address].SinglePerStore && !singletons.Add(row.Address))
                    throw new FormatException($"Declared checkpoint Store '{snapshot.Id}' contains multiple objects for singleton role '{row.Address}'.");

                ValidateAsset(snapshot.Id, row);
                if (row.Components.Values.Any(payload => payload == null || payload.Length > RuntimeStoresReplayCheckpointParticipant.MAX_PATCH_BYTES))
                    throw new FormatException($"Declared checkpoint object '{snapshot.Id}/{row.Guid}' has an invalid component payload.");
            }

            foreach (var row in snapshot.Objects)
            {
                if (row.Parent == RuntimeDeclaredStateParent.None)
                {
                    if (row.SiblingIndex != -1)
                        throw new FormatException($"Declared checkpoint object '{snapshot.Id}/{row.Guid}' has no parent but declares sibling index {row.SiblingIndex}.");
                }
                else if ((row.Parent == RuntimeDeclaredStateParent.StoreRoot && !snapshot.HasRoot) || (row.Parent == RuntimeDeclaredStateParent.Object && (row.ParentGuid == row.Guid || !guids.Contains(row.ParentGuid))))
                {
                    throw new FormatException($"Declared checkpoint object '{snapshot.Id}/{row.Guid}' has a missing or invalid parent.");
                }
            }

            var siblingGroups = snapshot.Objects.Where(row => row.Parent != RuntimeDeclaredStateParent.None).GroupBy(row => (row.Parent, row.ParentGuid));
            foreach (var group in siblingGroups)
            {
                var index = 0;
                foreach (var row in group.OrderBy(row => row.SiblingIndex))
                {
                    if (row.SiblingIndex != index++)
                        throw new FormatException($"Declared checkpoint object '{snapshot.Id}/{row.Guid}' has invalid sibling index {row.SiblingIndex}.");
                }
            }
        }

        private void ValidateAsset(FixedString32Bytes storeId, RuntimeDeclaredStateObjectSnapshot row)
        {
            var asset = row.Asset;
            try
            {
                var exact = _templates.ResolveStrict(new GameAssetReference(asset.ExactKey), _assetLock).Asset;
                if (exact.ExactKey == asset.ExactKey && exact.AssetGuid == asset.AssetGuid && string.Equals(exact.MaterializedContentHash, asset.MaterializedContentHash, StringComparison.Ordinal))
                    return;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Declared checkpoint content '{asset.ExactKey}' for object '{storeId}/{row.Guid}' cannot be resolved: {exception.Message}", exception);
            }

            throw new InvalidOperationException($"Declared checkpoint content '{asset.ExactKey}' for object '{storeId}/{row.Guid}' does not match the exact installed asset.");
        }

        private static int ReadCount(RuntimeReplayCheckpointReader reader, int limit, string kind)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > limit)
                throw new FormatException($"Declared checkpoint {kind} count {count} is outside 0..{limit}.");

            return count;
        }

        private static Hash128 ReadGuid(RuntimeReplayCheckpointReader reader, string kind)
        {
            var text = reader.ReadString(32);
            if (text?.Length == 32)
            {
                try
                {
                    var value = Hash128.Parse(text);
                    if (value.isValid)
                        return value;
                }
                catch (Exception exception)
                {
                    throw new FormatException($"Declared checkpoint {kind} GUID '{text}' is invalid.", exception);
                }
            }

            throw new FormatException($"Declared checkpoint {kind} GUID '{text}' is invalid.");
        }

    }
}
