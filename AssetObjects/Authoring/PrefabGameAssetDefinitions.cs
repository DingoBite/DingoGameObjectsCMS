using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    public class PrefabGameAssetDefinitions : IDisposable
    {
        public const string MOD = "_p_unity";
        public const string VERSION = "0.0.0";

        private readonly Dictionary<GameAssetAuthoring, GameAsset> _assets = new();
        private readonly Dictionary<string, GameAssetAuthoring> _sourcesByGuid = new(StringComparer.Ordinal);
        private readonly Dictionary<GameAssetKey, GameAssetKey> _aliases = new();
        private readonly Dictionary<GameAssetKey, GameAssetKey> _readableKeysByCanonical = new();
        private readonly List<PrefabPreparedGameAssetOverride> _overrides = new();
        private readonly Dictionary<string, GameAsset> _overrideAssets = new(StringComparer.Ordinal);
        private readonly List<GameAsset> _mountedClones = new();
        private readonly Dictionary<GameAssetKey, string> _inertRoots = new();
        private readonly Dictionary<string, GameAssetKey> _overrideSourceKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _overrideFallbacks = new(StringComparer.Ordinal);
        private readonly Dictionary<GameAssetKey, GameAsset> _mountedRoots = new();
        private readonly Dictionary<GameAssetKey, NativePrefabContentResolution> _rootResolutions = new();
        private readonly Dictionary<string, NativePrefabContentResolution> _overrideResolutions = new(StringComparer.Ordinal);
        private NativePrefabContentOverrides _mountedOverrides;
        private GameAssetContentVariants _contentVariants;
        private IReadOnlyList<GameAsset> _assetView = Array.Empty<GameAsset>();
        private IReadOnlyList<GameAsset> _resourceAssetView = Array.Empty<GameAsset>();
        private bool _disposed;

        public bool IsDisposed => _disposed;
        public IReadOnlyList<GameAsset> Assets => _assetView;
        public IReadOnlyList<GameAsset> ResourceAssets => _resourceAssetView;
        public string NativeContentHash { get; private set; }

        private PrefabGameAssetDefinitions() {}

        public static bool TryGetAuthoredReference(GameAssetAuthoring authoring, out GameAssetReference reference)
        {
            reference = default;
            if (authoring == null || !IsValidAssetType(authoring.AssetType) || !TryParseGuid(authoring.SourceDefinitionGuid, out _))
                return false;
            reference = new GameAssetReference(new GameAssetKey(MOD, authoring.AssetType, authoring.SourceDefinitionGuid, VERSION));
            return true;
        }

        public static bool IsValidAssetType(string type)
        {
            if (string.IsNullOrEmpty(type) || type == "prefab" || type[0] is < 'a' or > 'z' || type[^1] == '-' || type.Contains("--", StringComparison.Ordinal))
                return false;
            foreach (var character in type)
            {
                if (character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                    return false;
            }
            return true;
        }

        public static bool TryPrepare(PrefabGameAssetIndex index, out PrefabGameAssetDefinitions definitions, out string error)
        {
            definitions = null;
            error = null;
            if (index == null || index.Entries == null)
            {
                error = "A prefab GameAsset index with an entry list is required.";
                return false;
            }

            var prepared = new PrefabGameAssetDefinitions();
            var guids = new HashSet<string>(StringComparer.Ordinal);
            var authorings = new HashSet<GameAssetAuthoring>();
            try
            {
                for (var entryIndex = 0; entryIndex < index.Entries.Count; entryIndex++)
                {
                    var entry = index.Entries[entryIndex];
                    if (entry == null || entry.Authoring == null)
                    {
                        error = $"Prefab GameAsset index entry #{entryIndex + 1} has no authoring reference.";
                        return false;
                    }
                    if (!TryParseGuid(entry.GUID, out var guid))
                    {
                        error = $"Prefab GameAsset index entry '{entry.Authoring.name}' has an invalid prefab GUID '{entry.GUID}'.";
                        return false;
                    }
                    if (!guids.Add(entry.GUID) || !authorings.Add(entry.Authoring))
                    {
                        error = $"Prefab GameAsset index entry '{entry.Authoring.name}' repeats GUID '{entry.GUID}' or its authoring reference.";
                        return false;
                    }
                    if (!IsValidAssetType(entry.Authoring.AssetType))
                    {
                        Debug.LogError($"Prefab '{entry.Authoring.name}' ({entry.GUID}) needs a semantic GameAsset Type. Its definition was skipped.", entry.Authoring);
                        continue;
                    }
                    var key = new GameAssetKey(MOD, entry.Authoring.AssetType, entry.GUID, VERSION);
                    if (!GameAssetAuthoringCollector.TryCollect(entry.Authoring, out var collection, out var collectionError))
                    {
                        Debug.LogError($"Prefab '{entry.Authoring.name}' ({entry.GUID}): {collectionError} Using an empty GameAsset definition.", entry.Authoring);
                        prepared._inertRoots.Add(key, collectionError);
                    }
                    var asset = CloneDefinition(entry.Authoring, collection?.Components ?? Array.Empty<GameAssetComponent>(), key, guid);
                    prepared._assets.Add(entry.Authoring, asset);
                    prepared._sourcesByGuid.Add(entry.GUID, entry.Authoring);
                }
                prepared.PrepareAliases(index.Entries);
                var overrideIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in index.Overrides ?? Array.Empty<PrefabGameAssetOverrideEntry>())
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || !overrideIds.Add(entry.Id) || entry.Source == null || !authorings.Contains(entry.Source))
                    {
                        error = "A prefab GameAsset override requires a unique instance id and an indexed source prefab.";
                        return false;
                    }
                    if (!prepared._assets.TryGetValue(entry.Source, out var source))
                        continue;
                    prepared._overrideSourceKeys.Add(entry.Id, source.Key);
                    if (!TryReadOverride(entry, source, out var overrides, out var overrideError) || !TryReadSparseOverrides(entry, source, out var sparse, out overrideError))
                    {
                        Debug.LogError($"Prefab instance override '{entry.Id}' of '{entry.Source.name}': {overrideError} Using base GameAsset definition '{source.Key}'.", entry.Source);
                        prepared._overrideAssets.Add(entry.Id, source);
                        prepared._overrideFallbacks.Add(entry.Id, overrideError);
                        continue;
                    }
                    var asset = CloneDefinition(entry.Source, entry.Components, source.Key, source.GUID);
                    asset.SourceAssetKey = source.Key;
                    prepared._overrides.Add(new PrefabPreparedGameAssetOverride(entry.Id, new GameAssetReference(source.Key), overrides, asset, sparse));
                }
                prepared._assetView = Array.AsReadOnly(prepared._assets.Values.OrderBy(asset => asset.Key.Key, StringComparer.Ordinal).ToArray());
                prepared._resourceAssetView = Array.AsReadOnly(prepared._assetView.Concat(prepared._overrides.Select(entry => entry.Asset)).ToArray());
                prepared.NativeContentHash = CalculateNativeContentHash(index.Entries, index.Overrides, prepared._aliases);
                definitions = prepared;
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception, index);
                error = $"Prefab GameAsset definitions could not be prepared: {exception.Message}";
                return false;
            }
            finally
            {
                if (definitions == null)
                    prepared.Dispose();
            }
        }

        public bool TryResolveReference(PrefabGameAssetReference reference, out GameAssetReference resolved)
        {
            return TryResolveReference(reference.Authoring, out resolved);
        }

        public bool TryGetAsset(PrefabGameAssetReference reference, out GameAsset asset)
        {
            return TryGetAsset(reference.Authoring, out asset);
        }

        public bool TryResolveReference(GameAssetAuthoring authoring, out GameAssetReference resolved)
        {
            resolved = default;
            if (!TryGetAsset(authoring, out var asset))
                return false;
            resolved = new GameAssetReference(asset.Key);
            return true;
        }

        public bool TryGetAsset(GameAssetAuthoring authoring, out GameAsset asset)
        {
            asset = null;
            if (_disposed || authoring == null)
                return false;
            if (!_assets.TryGetValue(authoring, out asset))
            {
                var overrideId = authoring.RuntimeOverrideId;
                if (!string.IsNullOrEmpty(overrideId))
                {
                    if (!_overrideAssets.TryGetValue(overrideId, out asset))
                        return false;
                }
                else if (string.IsNullOrEmpty(authoring.SourceDefinitionGuid) || !_sourcesByGuid.TryGetValue(authoring.SourceDefinitionGuid, out var source) || !_assets.TryGetValue(source, out asset))
                    return false;
            }
            if (_mountedRoots.TryGetValue(asset.Key, out var mountedRoot))
                asset = mountedRoot;
            return true;
        }

        public bool TryResolveRootKey(GameAssetKey request, out GameAssetKey canonical)
        {
            canonical = default;
            if (_disposed || !string.Equals(request.Mod?.Trim(), MOD, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(request.Type) || !string.IsNullOrWhiteSpace(request.Version) && request.Version.Trim() != VERSION || string.IsNullOrWhiteSpace(request.Key))
                return false;

            var name = request.Key.Trim().ToLowerInvariant();
            var type = request.Type.Trim().ToLowerInvariant();
            if (_sourcesByGuid.TryGetValue(name, out var source) && _assets[source].Key.Type == type)
            {
                canonical = _assets[source].Key;
                return true;
            }
            return _aliases.TryGetValue(new GameAssetKey(MOD, type, name, VERSION), out canonical);
        }

        internal bool TryGetReadableRootKey(GameAssetKey key, out GameAssetKey readable) => _readableKeysByCanonical.TryGetValue(key, out readable);

        public void RegisterAliases(GameAssetLibraryLock assetLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PrefabGameAssetDefinitions));

            foreach (var alias in _aliases)
            {
                assetLock.RegisterAlias(alias.Key, alias.Value);
                assetLock.RegisterAlias(new GameAssetKey(MOD, alias.Key.Type, alias.Key.Key, string.Empty), alias.Value);
            }
        }

        private void PrepareAliases(IReadOnlyList<PrefabGameAssetIndexEntry> entries)
        {
            var aliases = entries.Where(entry => _assets.ContainsKey(entry.Authoring) && !string.IsNullOrWhiteSpace(entry.ReadablePrefabKey)).GroupBy(entry => new GameAssetKey(MOD, entry.Authoring.AssetType, entry.ReadablePrefabKey, VERSION)).OrderBy(group => group.Key.Type, StringComparer.Ordinal).ThenBy(group => group.Key.Key, StringComparer.Ordinal);
            foreach (var group in aliases)
            {
                var members = group.OrderBy(entry => entry.GUID, StringComparer.Ordinal).ToArray();
                var alias = group.Key;
                var sources = string.Join(", ", members.Select(entry => entry.GUID));
                if (_sourcesByGuid.ContainsKey(alias.Key) || GameAssetDerivedIdentity.IsDerived(alias) || alias.Key == GameAssetKey.NONE)
                {
                    Debug.LogError($"Readable prefab key '{alias}' from prefab GUID(s) {sources} conflicts with a reserved GameAsset address. The readable key was not registered.", members[0].Authoring);
                    continue;
                }
                if (members.Length != 1)
                {
                    Debug.LogError($"Readable prefab key '{alias}' is declared by multiple prefab GUIDs: {sources}. The readable key was not registered.", members[0].Authoring);
                    continue;
                }
                var canonical = _assets[members[0].Authoring].Key;
                _aliases.Add(alias, canonical);
                _readableKeysByCanonical.Add(canonical, alias);
            }
        }

        public bool TryGetOriginalRoot(GameAssetKey request, out GameAsset source)
        {
            source = null;
            return !_disposed && TryResolveRootKey(request, out var key) && _sourcesByGuid.TryGetValue(key.Key, out var authoring) && _assets.TryGetValue(authoring, out source);
        }

        public bool TryGetContentResolution(GameAssetKey request, out NativePrefabContentResolution resolution)
        {
            resolution = null;
            return !_disposed && TryResolveRootKey(request, out var canonical) && _rootResolutions.TryGetValue(canonical, out resolution);
        }

        public bool TryGetContentResolution(GameAssetAuthoring authoring, out NativePrefabContentResolution resolution)
        {
            resolution = null;
            if (_disposed || authoring == null)
                return false;
            if (!string.IsNullOrEmpty(authoring.RuntimeOverrideId) && _overrideResolutions.TryGetValue(authoring.RuntimeOverrideId, out resolution))
                return true;
            if (_assets.TryGetValue(authoring, out var root))
                return _rootResolutions.TryGetValue(root.Key, out resolution);
            return TryGetAuthoredReference(authoring, out var reference) && TryGetContentResolution(reference.RequestedKey, out resolution);
        }

        public bool TryReadPreparedNativePrefab(GameAssetKey sourceKey, string placementId, string overrideId, string profileFingerprint, out PreparedNativePrefabContent result)
        {
            result = null;
            if (!TryGetOriginalRoot(sourceKey, out var source))
            {
                result = new PreparedNativePrefabContent(sourceKey, placementId, overrideId, null, null, null, "The source key does not resolve to a prepared native prefab root.", profileFingerprint);
                return false;
            }

            var effective = _mountedRoots.GetValueOrDefault(source.Key, source);
            _inertRoots.TryGetValue(source.Key, out var reason);
            _rootResolutions.TryGetValue(source.Key, out var provenance);
            var requestedOverride = overrideId ?? placementId;
            if (overrideId != null && !string.IsNullOrEmpty(overrideId) && !string.IsNullOrEmpty(placementId) && overrideId != placementId)
            {
                result = new PreparedNativePrefabContent(source.Key, placementId, overrideId, source, null, null, "The placement and override addresses do not match.", profileFingerprint);
                return false;
            }
            if (!string.IsNullOrEmpty(requestedOverride) && _overrideSourceKeys.TryGetValue(requestedOverride, out var overrideSource))
            {
                if (!overrideSource.Equals(source.Key) || !_overrideAssets.TryGetValue(requestedOverride, out effective))
                {
                    result = new PreparedNativePrefabContent(source.Key, placementId, requestedOverride, source, null, null, "The prepared override does not belong to the requested source.", profileFingerprint);
                    return false;
                }
                if (_overrideFallbacks.TryGetValue(requestedOverride, out var overrideReason))
                {
                    effective = _mountedRoots.GetValueOrDefault(source.Key, source);
                    reason = overrideReason;
                }
                if (_overrideResolutions.TryGetValue(requestedOverride, out var overrideProvenance))
                    provenance = overrideProvenance;
            }
            else if (!string.IsNullOrEmpty(overrideId))
            {
                result = new PreparedNativePrefabContent(source.Key, placementId, overrideId, source, null, null, "The supplied override address is absent from the prepared index.", profileFingerprint);
                return false;
            }
            GameAssetKey? readableKey = _readableKeysByCanonical.TryGetValue(source.Key, out var alias) ? alias : null;
            result = new PreparedNativePrefabContent(source.Key, placementId, _overrideSourceKeys.ContainsKey(requestedOverride ?? string.Empty) ? requestedOverride : null, source, effective, provenance, reason, profileFingerprint, readableKey);
            return true;
        }

        public IReadOnlyList<GameAsset> PrepareNativeMount(NativePrefabContentOverrides overrides) => PrepareNativeMount(overrides, null);

        internal IReadOnlyList<GameAsset> PrepareNativeMount(NativePrefabContentOverrides overrides, GameAssetContentVariants variants)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PrefabGameAssetDefinitions));
            _mountedOverrides = overrides;
            _contentVariants = variants;
            _mountedRoots.Clear();
            _rootResolutions.Clear();
            _overrideResolutions.Clear();
            foreach (var original in _assetView)
            {
                IReadOnlyList<GameAssetComponent> components = null;
                var edits = overrides.For(original.Key);
                var resolution = new NativePrefabContentResolution(original.Key, overrides.Policy, Array.Empty<NativePrefabFieldDecision>());
                if (edits.Count != 0)
                {
                    if (_inertRoots.ContainsKey(original.Key))
                    {
                        Debug.LogError($"Native mod overrides for invalid prefab '{original.Key}' were discarded. Using the inert definition.", original);
                        resolution = new NativePrefabContentResolution(original.Key, overrides.Policy, edits.Select(edit => new NativePrefabFieldDecision(edit.Path, NativePrefabFieldOrigin.Mod, edit.Document, edit.Value?.ToString(Formatting.None), false, Array.Empty<string>())).ToArray());
                    }
                    else
                    {
                        components = overrides.Resolve(original, null, null, out _, out resolution);
                    }
                }
                if (variants != null && variants.AppliesTo(original.Key) && !_inertRoots.ContainsKey(original.Key))
                {
                    var document = new NativePrefabValueDocument();
                    components = document.Read(variants.Apply(original.Key, document.Capture(components ?? original.Components)));
                }
                var asset = original;
                if (components != null)
                {
                    asset = CloneDefinition(_sourcesByGuid[original.Key.Key], components, original.Key, original.GUID);
                    _mountedClones.Add(asset);
                }
                _mountedRoots.Add(original.Key, asset);
                _rootResolutions.Add(original.Key, resolution);
            }
            return Array.AsReadOnly(_assetView.Select(asset => _mountedRoots[asset.Key]).ToArray());
        }

        public IReadOnlyList<GameAsset> RegisterOverrides(GameAssetLibraryLock assetLock, GameAssetTemplateCache templateCache)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PrefabGameAssetDefinitions));
            var registered = new List<GameAsset>();
            var byGuid = new Dictionary<Hash128, GameAsset>();
            foreach (var entry in _overrides)
            {
                var source = _assets[_sourcesByGuid[entry.Source.RequestedKey.Key]];
                var localOverrides = entry.Overrides;
                IReadOnlyList<GameAssetComponent> components = entry.Asset.Components;
                var hasVariants = _contentVariants?.AppliesTo(source.Key) == true && !_inertRoots.ContainsKey(source.Key);
                if (_mountedOverrides != null && (hasVariants || _mountedOverrides.For(source.Key).Count != 0))
                {
                    components = _mountedOverrides.Resolve(source, entry.Asset, entry.SparseOverrides ?? entry.Overrides, out localOverrides, out var resolution);
                    _overrideResolutions[entry.Id] = resolution;
                    if (!localOverrides.HasAny)
                    {
                        _overrideAssets[entry.Id] = _mountedRoots[source.Key];
                        continue;
                    }
                    if (hasVariants)
                        components = ComposeVariantPlacement(source, entry.Asset, localOverrides, resolution);
                }
                else if (_mountedOverrides != null)
                {
                    _overrideResolutions[entry.Id] = _mountedOverrides.DescribeLocal(source, entry.Asset, entry.SparseOverrides ?? entry.Overrides);
                }
                var blueprint = templateCache.ResolveStrict(entry.Source, assetLock);
                var key = GameAssetDerivedIdentity.CreateKey(blueprint.Asset, localOverrides, templateCache.CodecRegistry.SchemaHash);
                var guid = GameAssetDerivedIdentity.CreateGuid(blueprint.Asset, localOverrides, templateCache.CodecRegistry.SchemaHash);
                if (!byGuid.TryGetValue(guid, out var asset))
                {
                    if (assetLock.TryGet(key, out _))
                        throw new InvalidOperationException($"Prefab instance override '{entry.Id}' conflicts with existing GameAsset '{key}'.");
                    asset = CloneDefinition(_sourcesByGuid[source.Key.Key], components, key, guid);
                    asset.SourceAssetKey = source.Key;
                    _mountedClones.Add(asset);
                    var derived = templateCache.RegisterDerived(blueprint.Asset, localOverrides, asset);
                    assetLock.Set(key, new GameAssetLibraryLockEntry(key, guid, derived.Asset.MaterializedContentHash, asset));
                    byGuid.Add(guid, asset);
                    registered.Add(asset);
                }
                _overrideAssets[entry.Id] = asset;
            }
            return Array.AsReadOnly(registered.ToArray());
        }

        private IReadOnlyList<GameAssetComponent> ComposeVariantPlacement(GameAsset source, GameAsset local, GameAssetOverrides acceptedLocal, NativePrefabContentResolution resolution)
        {
            var document = new NativePrefabValueDocument();
            var effective = CapturePlacementVariantBase(source, resolution, document);
            var capturedLocal = document.Capture(local.Components);
            var annotatedLocal = new GameAssetOverrides
            {
                RemovedFields = acceptedLocal.RemovedFields,
                OverrideFields = acceptedLocal.OverrideFields?.Keys.ToDictionary(path => path, path => GameAssetDocumentComposer.ReadOverrideField(source.Key, capturedLocal, path), StringComparer.Ordinal),
            };
            return document.Read(GameAssetDocumentComposer.ApplyOverrides(source.Key, effective, annotatedLocal));
        }

        private JObject CapturePlacementVariantBase(GameAsset source, NativePrefabContentResolution resolution, NativePrefabValueDocument document)
        {
            if (!resolution.Fields.Any(field => field.Origin == NativePrefabFieldOrigin.Mod && !field.Applied))
                return document.Capture(_mountedRoots[source.Key].Components);

            // InstanceWins may discard a mod's whole field or subtree for this placement.
            var original = document.Capture(source.Components);
            var accepted = resolution.Fields.Where(field => field.Origin == NativePrefabFieldOrigin.Mod && field.Applied).Select(field => field.Path).ToHashSet(StringComparer.Ordinal);
            var overrides = new GameAssetOverrides { RemovedFields = new List<string>(), OverrideFields = new Dictionary<string, JToken>(StringComparer.Ordinal) };
            foreach (var edit in _mountedOverrides.For(source.Key))
            {
                var address = GameAssetDocumentComposer.ResolveOverrideFieldAddress(source.Key, original, edit.Path, NativePrefabValueDocument.IsResourceToken);
                if (!accepted.Contains(address))
                    continue;
                if (edit.Value == null)
                    overrides.RemovedFields.Add(edit.Path);
                else
                    overrides.OverrideFields.Add(edit.Path, edit.Value);
            }
            var mounted = GameAssetDocumentComposer.ApplyOverrides(source.Key, original, overrides);
            return _contentVariants.Apply(source.Key, mounted);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var asset in _assets.Values)
            {
                DestroyDefinition(asset);
            }
            _assets.Clear();
            _sourcesByGuid.Clear();
            _aliases.Clear();
            _readableKeysByCanonical.Clear();
            foreach (var entry in _overrides)
            {
                DestroyDefinition(entry.Asset);
            }
            _overrides.Clear();
            _overrideAssets.Clear();
            foreach (var asset in _mountedClones)
            {
                DestroyDefinition(asset);
            }
            _mountedClones.Clear();
            _inertRoots.Clear();
            _overrideSourceKeys.Clear();
            _overrideFallbacks.Clear();
            _mountedRoots.Clear();
            _rootResolutions.Clear();
            _overrideResolutions.Clear();
            _mountedOverrides = null;
            _contentVariants = null;
            _assetView = Array.Empty<GameAsset>();
            _resourceAssetView = Array.Empty<GameAsset>();
        }

        private static GameAsset CloneDefinition(GameAssetAuthoring authoring, IEnumerable<GameAssetComponent> components, GameAssetKey key, Hash128 guid)
        {
            var source = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                source.hideFlags = HideFlags.HideAndDontSave;
                source.ResetToDefault(key, guid);
                source.SetComponents(components);
                var clone = Object.Instantiate(source);
                clone.hideFlags = HideFlags.HideAndDontSave;
                clone.name = authoring.name;
                return clone;
            }
            finally
            {
                DestroyDefinition(source);
            }
        }

        private static bool TryReadOverride(PrefabGameAssetOverrideEntry entry, GameAsset source, out GameAssetOverrides overrides, out string error)
        {
            overrides = null;
            error = null;
            if (entry.Components == null)
                error = "The effective component snapshot is missing.";
            else
            {
                var types = new HashSet<Type>(source.Components.Select(component => component.GetType()));
                var effectiveTypes = new HashSet<Type>();
                foreach (var component in entry.Components)
                {
                    if (component == null || !effectiveTypes.Add(component.GetType()))
                    {
                        error = "The effective snapshot contains a null or repeated GAC type.";
                        break;
                    }
                }
                if (error == null && !types.SetEquals(effectiveTypes))
                    error = "The effective snapshot changes the source GAC composition.";
                if (error == null && types.Count == 0)
                    error = "The source definition has no components to override.";
            }
            if (error != null)
                return false;
            if (string.IsNullOrWhiteSpace(entry.OverridesJson))
            {
                error = "The value overrides JSON is missing.";
                return false;
            }
            try
            {
                overrides = JsonConvert.DeserializeObject<GameAssetOverrides>(entry.OverridesJson, GameAssetJson.DataSettings);
            }
            catch (JsonException exception)
            {
                Debug.LogException(exception, entry.Source);
                error = "The value overrides JSON is invalid: " + exception.Message;
                return false;
            }
            if (overrides?.HasAny != true)
            {
                error = "The snapshot has no effective value overrides.";
                return false;
            }
            try
            {
                return TryValidateOverrideShape(source, overrides, out error);
            }
            catch (Exception exception) when (exception is JsonException || exception is InvalidDataException)
            {
                Debug.LogException(exception, entry.Source);
                error = "The value overrides structure is invalid: " + exception.Message;
                return false;
            }
        }

        private static bool TryReadSparseOverrides(PrefabGameAssetOverrideEntry entry, GameAsset source, out GameAssetOverrides sparse, out string error)
        {
            sparse = null;
            error = null;
            if (string.IsNullOrWhiteSpace(entry.SparseOverridesJson))
                return true;
            try
            {
                sparse = JsonConvert.DeserializeObject<GameAssetOverrides>(entry.SparseOverridesJson, GameAssetJson.DataSettings);
                if (sparse?.HasAny != true)
                {
                    error = "The sparse snapshot does not contain field intent.";
                    return false;
                }
                if (!TryValidateOverrideShape(source, sparse, out error))
                    return false;
                var captured = new NativePrefabValueDocument().Capture(entry.Components);
                foreach (var path in sparse.OverrideFields?.Keys ?? Enumerable.Empty<string>())
                {
                    GameAssetDocumentComposer.ReadOverrideField(source.Key, captured, path);
                }
                return true;
            }
            catch (Exception exception) when (exception is JsonException || exception is InvalidDataException)
            {
                error = "The sparse snapshot is invalid: " + exception.Message;
                return false;
            }
        }

        private static bool TryValidateOverrideShape(GameAsset source, GameAssetOverrides overrides, out string error)
        {
            error = null;
            var serializer = JsonSerializer.Create(GameAssetJson.Settings);
            serializer.TypeNameHandling = TypeNameHandling.None;
            serializer.NullValueHandling = NullValueHandling.Include;
            var components = new JArray();
            var byAlias = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var component in source.Components)
            {
                serializer.SerializationBinder.BindToName(component.GetType(), out _, out var alias);
                var value = JObject.FromObject(component, serializer);
                value[GameAssetDocumentComposer.TYPE_PROPERTY] = alias;
                byAlias.Add(alias, value);
                components.Add(value);
            }
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var component in overrides.OverrideComponents ?? new List<JObject>())
            {
                var type = component?[GameAssetDocumentComposer.TYPE_PROPERTY];
                var alias = type?.Type == JTokenType.String ? GameAssetDocumentComposer.CanonicalTypeName(type.Value<string>()) : null;
                if (alias == null || !byAlias.TryGetValue(alias, out var original))
                {
                    error = "A component override requires a known source '$type'.";
                    return false;
                }
                if (!assigned.Add(alias))
                {
                    error = "A component is overridden more than once.";
                    return false;
                }
                foreach (var property in component.Properties())
                {
                    if (property.Name != GameAssetDocumentComposer.TYPE_PROPERTY && original.Property(property.Name) == null)
                    {
                        error = "A component override contains an unknown field: " + property.Name;
                        return false;
                    }
                }
            }
            foreach (var path in (overrides.RemovedFields ?? new List<string>()).Concat(overrides.OverrideFields?.Keys ?? Enumerable.Empty<string>()))
            {
                var segments = path?.StartsWith("/", StringComparison.Ordinal) == true
                    ? path[1..].Split('/').Select(segment => segment.Replace("~1", "/").Replace("~0", "~")).ToArray()
                    : null;
                if (segments is { Length: >= 2 } && byAlias.TryGetValue(GameAssetDocumentComposer.CanonicalTypeName(segments[0]), out var original) && original.Property(segments[1]) == null)
                {
                    error = "A field override targets an unknown source field: " + path;
                    return false;
                }
            }
            var document = new JObject { [GameAssetDocumentComposer.COMPONENTS_PROPERTY] = components };
            var effective = GameAssetDocumentComposer.ApplyOverrides(source.Key, document, overrides);
            var effectiveTypes = effective[GameAssetDocumentComposer.COMPONENTS_PROPERTY] is JArray values
                ? values.Select(value => value is JObject component && component[GameAssetDocumentComposer.TYPE_PROPERTY]?.Type == JTokenType.String ? GameAssetDocumentComposer.CanonicalTypeName(component[GameAssetDocumentComposer.TYPE_PROPERTY].Value<string>()) : null).ToArray()
                : Array.Empty<string>();
            if (effectiveTypes.Length != byAlias.Count || !byAlias.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(effectiveTypes))
            {
                error = "The value overrides change the source GAC composition.";
                return false;
            }
            GameAssetDocumentComposer.CanonicalizeOverrides(overrides);
            return true;
        }

        private static bool TryParseGuid(string value, out Hash128 guid)
        {
            guid = default;
            if (value == null || value.Length != 32)
                return false;
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (!(character >= '0' && character <= '9') && !(character >= 'a' && character <= 'f'))
                    return false;
            }
            guid = Hash128.Parse(value);
            return guid.isValid;
        }

        private static string CalculateNativeContentHash(IReadOnlyList<PrefabGameAssetIndexEntry> entries, IReadOnlyList<PrefabGameAssetOverrideEntry> overrides, IReadOnlyDictionary<GameAssetKey, GameAssetKey> aliases)
        {
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteString(MOD);
            writer.WriteInt32(entries.Count);
            foreach (var entry in entries.OrderBy(entry => entry.GUID, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(entry.ContentHash))
                    return null;
                writer.WriteString(entry.GUID);
                writer.WriteString(entry.Authoring.AssetType);
                writer.WriteString(entry.ContentHash);
            }
            writer.WriteInt32(overrides?.Count ?? 0);
            foreach (var entry in (overrides ?? Array.Empty<PrefabGameAssetOverrideEntry>()).OrderBy(entry => entry.Id, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(entry.ContentHash))
                    return null;
                writer.WriteString(entry.Id);
                writer.WriteString(entry.ContentHash);
                writer.WriteString(entry.OverridesJson);
            }
            if (aliases.Count != 0)
            {
                writer.WriteInt32(aliases.Count);
                foreach (var alias in aliases.OrderBy(pair => pair.Key.Type, StringComparer.Ordinal).ThenBy(pair => pair.Key.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(alias.Key.Type);
                    writer.WriteString(alias.Key.Key);
                    writer.WriteString(alias.Value.Key);
                }
            }
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(writer.ToArray())).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static void DestroyDefinition(GameAsset asset)
        {
            if (asset == null)
                return;
            if (Application.isPlaying)
                Object.Destroy(asset);
            else
                Object.DestroyImmediate(asset);
        }
    }

    public class PrefabPreparedGameAssetOverride
    {
        public readonly string Id;
        public readonly GameAssetReference Source;
        public readonly GameAssetOverrides Overrides;
        public readonly GameAsset Asset;
        public readonly GameAssetOverrides SparseOverrides;

        public PrefabPreparedGameAssetOverride(string id, GameAssetReference source, GameAssetOverrides overrides, GameAsset asset, GameAssetOverrides sparseOverrides = null)
        {
            Id = id;
            Source = source;
            Overrides = overrides;
            Asset = asset;
            SparseOverrides = sparseOverrides;
        }
    }
}
