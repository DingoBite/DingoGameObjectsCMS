#if NEWTONSOFT_EXISTS
using System;
using System.Collections.Generic;
using System.IO;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.AssetsEdit;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Modding
{
    public sealed class ModPackage
    {
        public readonly GameAssetModuleContentSnapshot ContentSnapshot;

        private readonly Dictionary<GameAssetKey, ModManifestEntry> _byKey;
        private readonly Dictionary<GameAssetKey, GameAssetScriptableObject> _cache = new();
        private readonly Dictionary<GameAssetKey, JObject> _documents = new(new GameAssetKeyComparer());
        private readonly Dictionary<GameAssetKey, (JObject Document, UnknownContentTypeNameException Error)> _typedDocuments = new(new GameAssetKeyComparer());
        private readonly Dictionary<GameAssetKey, JObject> _composedDocuments = new(new GameAssetKeyComparer());
        private Func<GameAssetKey, JObject> _resolveMountedDocument;
        private Func<GameAssetKey, JObject, JObject> _applyVariants;
        private GameAssetTextCatalog _texts;
        private HashSet<string> _warnedFormerNames = new(StringComparer.Ordinal);

        public string ModuleId => ContentSnapshot.ModuleId;
        public string ContentHash => ContentSnapshot.ContentHash;
        public string RootPath => ContentSnapshot.SourceRootPath;
        public int ManifestVersion => ContentSnapshot.ManifestVersion;
        public string GeneratedUtc => ContentSnapshot.GeneratedUtc;
        public IReadOnlyList<GameAssetModuleAssetEntry> Assets =>
            ContentSnapshot.Assets;
        public IReadOnlyList<ModDependency> DependsOn => ContentSnapshot.DependsOn;
        public string AssetContentHash => ContentSnapshot.AssetContentHash;
        internal bool HasSkippedUnknownTypeDocuments => _composedDocuments.ContainsValue(null);

        public ModPackage(GameAssetModuleContentSnapshot contentSnapshot)
        {
            ContentSnapshot = (contentSnapshot ?? throw new ArgumentNullException(nameof(contentSnapshot))).Retain();

            _byKey = new Dictionary<GameAssetKey, ModManifestEntry>(new GameAssetKeyComparer());
            for (var index = 0; index < Assets.Count; index++)
            {
                var source = Assets[index];
                var entry = new ModManifestEntry
                {
                    Key = source.Key,
                    GUID = source.GUID,
                    RelativeJsonPath = source.RelativeJsonPath,
                };

                try
                {
                    GameAssetVersionUtils.RequireCanonical(
                        entry.Key.Version,
                        nameof(entry.Key.Version));
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidDataException(
                        $"Mod manifest '{RootPath}' contains invalid asset version '{entry.Key.Version}'.",
                        exception);
                }
                if (!ContentSnapshot.Contains(entry.RelativeJsonPath))
                {
                    throw new FileNotFoundException(
                        $"Mod manifest '{RootPath}' references missing asset '{entry.RelativeJsonPath}'.",
                        entry.RelativeJsonPath);
                }
                if (!_byKey.TryAdd(entry.Key, entry))
                {
                    throw new InvalidDataException(
                        $"Mod manifest '{RootPath}' contains duplicate asset key '{entry.Key}'.");
                }
            }
        }

        public bool Contains(string relativePath)
        {
            return ContentSnapshot.Contains(relativePath);
        }

        public ModManifest CreateManifestCopy()
        {
            var manifest = new ModManifest
            {
                Mod = ModuleId,
                ManifestVersion = ManifestVersion,
                ContentTypes = ContentSnapshot.ContentTypes == null ? null : new List<string>(ContentSnapshot.ContentTypes),
                GeneratedUtc = GeneratedUtc,
                Assets = new List<ModManifestEntry>(Assets.Count),
            };
            for (var index = 0; index < Assets.Count; index++)
            {
                var entry = Assets[index];
                manifest.Assets.Add(new ModManifestEntry
                {
                    Key = entry.Key,
                    GUID = entry.GUID,
                    RelativeJsonPath = entry.RelativeJsonPath,
                });
            }
            return manifest;
        }

        public byte[] ReadAllBytes(in GameAssetResourceRef resource)
        {
            _ = RequireFile(resource);
            return ContentSnapshot.ReadAllBytes(resource.RelativePath);
        }

        public string ReadAllText(in GameAssetResourceRef resource)
        {
            _ = RequireFile(resource);
            return ContentSnapshot.ReadAllText(resource.RelativePath);
        }

        public string RequireKind(in GameAssetResourceRef resource)
        {
            return RequireFile(resource).Kind;
        }

        public T LoadJson<T>(in GameAssetResourceRef resource)
        {
            try
            {
                var value = JsonConvert.DeserializeObject<T>(
                    ReadAllText(resource),
                    GameAssetJson.Settings);
                if (value == null)
                {
                    throw new InvalidDataException(
                        $"GameAsset resource '{resource}' produced a null {typeof(T).FullName} value.");
                }
                return value;
            }
            catch (Exception exception) when (
                exception is JsonException
                || exception is ArgumentException)
            {
                throw new InvalidDataException(
                    $"GameAsset resource '{resource}' is not valid {typeof(T).FullName} JSON.",
                    exception);
            }
        }

        public void BindMountedDocumentResolver(Func<GameAssetKey, JObject> resolveMountedDocument)
        {
            BindMountedDocumentResolver(
                resolveMountedDocument == null
                    ? null
                    : key =>
                    {
                        var document = resolveMountedDocument(key);
                        return document == null
                            ? null
                            : NormalizeDocument(document, key.Mod, key, "<mounted resolver>");
                    },
                _warnedFormerNames);
        }

        internal void BindMountedDocumentResolver(
            Func<GameAssetKey, JObject> resolveMountedDocument,
            HashSet<string> warnedFormerNames)
        {
            _resolveMountedDocument = resolveMountedDocument;
            _warnedFormerNames = warnedFormerNames;
            _cache.Clear();
            _typedDocuments.Clear();
            _composedDocuments.Clear();
        }

        internal void BindTextCatalog(GameAssetTextCatalog texts) => _texts = texts;

        internal void BindContentVariants(Func<GameAssetKey, JObject, JObject> applyVariants)
        {
            if (_cache.Count != 0 || _composedDocuments.Count != 0)
                throw new InvalidOperationException($"Module '{ModuleId}' already materialized GameAssets before variant selection.");
            _applyVariants = applyVariants;
        }

        // Only the owner of independently materialized packages calls this after its consumers stop.
        public void ReleaseRuntimeAssets()
        {
            foreach (var asset in _cache.Values)
            {
                if (asset == null)
                    continue;
                if (Application.isPlaying)
                    Object.Destroy(asset);
                else
                    Object.DestroyImmediate(asset);
            }
            _cache.Clear();
            _documents.Clear();
            _typedDocuments.Clear();
            _composedDocuments.Clear();
            _resolveMountedDocument = null;
            _applyVariants = null;
            _texts = null;
            ContentSnapshot.Dispose();
        }

        public bool TryGetDocument(GameAssetKey key, out JObject document)
        {
            if (_documents.TryGetValue(key, out document))
                return true;

            if (!_byKey.TryGetValue(key, out var entry))
            {
                document = null;
                return false;
            }

            document = ReadDocument(entry);
            _documents[key] = document;
            return true;
        }

        public bool TryGetComposedDocument(GameAssetKey key, out JObject document)
        {
            return TryGetComposedDocument(key, out document, out _);
        }

        internal bool TryGetComposedDocument(
            GameAssetKey key,
            out JObject document,
            out bool skippedUnknownType)
        {
            skippedUnknownType = false;
            if (_composedDocuments.TryGetValue(key, out document))
            {
                skippedUnknownType = document == null;
                return !skippedUnknownType;
            }

            try
            {
                if (!TryGetTypedDocument(key, out var authored))
                    return false;

                document = GameAssetDocumentComposer.Compose(key, authored, ResolveBaseDocument, _applyVariants);
                if (_texts != null)
                    document = _texts.Materialize(key, document);
                _composedDocuments[key] = document;
                return true;
            }
            catch (UnknownContentTypeNameException)
            {
                skippedUnknownType = true;
                document = null;
                _composedDocuments[key] = null;
                return false;
            }
        }

        public bool TryGet(GameAssetKey key, out GameAssetScriptableObject asset)
        {
            return TryGet(key, out asset, out _);
        }

        internal bool TryGet(
            GameAssetKey key,
            out GameAssetScriptableObject asset,
            out bool skippedUnknownType)
        {
            skippedUnknownType = false;
            if (_cache.TryGetValue(key, out asset))
            {
                if (asset != null)
                    return true;

                _cache.Remove(key);
            }

            if (!_byKey.TryGetValue(key, out var entry))
            {
                asset = null;
                return false;
            }

            if (!TryReadAsset(entry, out asset, out skippedUnknownType))
                return false;

            _cache[key] = asset;
            return true;
        }

        public GameAssetModuleContentFile RequireFile(
            in GameAssetResourceRef resource)
        {
            if (!string.Equals(
                    resource.ModuleId,
                    ModuleId,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Resource module '{resource.ModuleId}' cannot be resolved from mounted module '{ModuleId}'.");
            }

            return ContentSnapshot.RequireFile(resource.RelativePath);
        }

        private JObject ReadDocument(ModManifestEntry entry)
        {
            if (ContentSnapshot.TryCopyPreparedDocument(entry.RelativeJsonPath, out var prepared))
                return prepared;

            try
            {
                return JObject.Parse(ContentSnapshot.ReadAllText(entry.RelativeJsonPath));
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(
                    $"GameAsset '{ModuleId}:{entry.RelativeJsonPath}' is invalid JSON.",
                    exception);
            }
        }

        private JObject ResolveBaseDocument(GameAssetKey key)
        {
            if (_resolveMountedDocument != null)
                return _resolveMountedDocument(key);

            return TryGetTypedDocument(key, out var document) ? document : null;
        }

        internal bool TryGetTypedDocument(GameAssetKey key, out JObject document)
        {
            if (_typedDocuments.TryGetValue(key, out var typed))
            {
                if (typed.Error != null)
                    throw typed.Error;

                document = typed.Document;
                return true;
            }

            if (!TryGetDocument(key, out var raw))
            {
                document = null;
                return false;
            }

            var entry = _byKey[key];
            try
            {
                document = NormalizeDocument(raw, ModuleId, entry.Key, entry.RelativeJsonPath);
                _typedDocuments[key] = (document, null);
                return true;
            }
            catch (UnknownContentTypeNameException exception)
            {
                _typedDocuments[key] = (null, exception);
                throw;
            }
        }

        private JObject NormalizeDocument(
            JObject document,
            string moduleId,
            GameAssetKey key,
            string relativePath)
        {
            var address = $"GameAsset '{key}' in module '{moduleId}', document '{relativePath}'";
            var warnedFormerNames = _warnedFormerNames;
            try
            {
                var normalized = GameAssetDocumentComposer.NormalizeTypeNames(document, WarnFormerName);
                if (normalized[GameAssetDocumentComposer.PREFAB_PROPERTY] is JObject)
                {
                    // A base document can be reached through several derived assets.
                    HashSet<(string TypeName, string JsonPath)> warnedUnknownSelectors = null;
                    normalized.AddAnnotation(new GameAssetDocumentComposer.MountedTypeDiagnostics(WarnFormerName, exception =>
                    {
                        warnedUnknownSelectors ??= new HashSet<(string, string)>();
                        if (warnedUnknownSelectors.Add((exception.TypeName, exception.JsonPath)))
                            WarnUnknownName(exception);
                    }));
                }
                return normalized;
            }
            catch (UnknownContentTypeNameException exception)
            {
                WarnUnknownName(exception);
                throw;
            }

            void WarnFormerName(string formerName, string jsonPath)
            {
                lock (warnedFormerNames)
                {
                    if (!warnedFormerNames.Add(formerName))
                        return;
                }

                Debug.LogWarning($"{address} uses former content type name '{formerName}' at JSON path '{jsonPath}'.");
            }

            void WarnUnknownName(UnknownContentTypeNameException exception)
            {
                Debug.LogWarning($"{address} uses unknown content type name '{exception.TypeName ?? "<null>"}' at JSON path '{exception.JsonPath}'. Skipping document.");
            }
        }

        private bool TryReadAsset(
            ModManifestEntry entry,
            out GameAssetScriptableObject asset,
            out bool skippedUnknownType)
        {
            try
            {
                if (!TryGetComposedDocument(entry.Key, out var composed, out skippedUnknownType))
                {
                    asset = null;
                    return false;
                }

                asset = GameAssetJson.FromJObject(composed);
            }
            catch (Exception exception) when (
                exception is JsonException
                || exception is ArgumentException)
            {
                throw new InvalidDataException(
                    $"GameAsset '{ModuleId}:{entry.RelativeJsonPath}' is invalid JSON.",
                    exception);
            }
            if (asset == null)
            {
                throw new InvalidDataException(
                    $"GameAsset '{ModuleId}:{entry.RelativeJsonPath}' produced a null asset.");
            }
            if (asset.Key != entry.Key)
            {
                throw new InvalidDataException(
                    $"GameAsset '{ModuleId}:{entry.RelativeJsonPath}' declares key '{asset.Key}', expected '{entry.Key}'.");
            }
            if (asset.GUID != entry.GUID)
            {
                throw new InvalidDataException(
                    $"GameAsset '{ModuleId}:{entry.RelativeJsonPath}' declares GUID '{asset.GUID}', expected '{entry.GUID}'.");
            }
            return true;
        }

        private sealed class GameAssetKeyComparer : IEqualityComparer<GameAssetKey>
        {
            public bool Equals(GameAssetKey a, GameAssetKey b) =>
                string.Equals(a.Mod, b.Mod, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Type, b.Type, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Key, b.Key, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Version, b.Version, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode(GameAssetKey k)
            {
                unchecked
                {
                    int h = 17;
                    h = h * 31 + (k.Mod?.ToLowerInvariant().GetHashCode() ?? 0);
                    h = h * 31 + (k.Type?.ToLowerInvariant().GetHashCode() ?? 0);
                    h = h * 31 + (k.Key?.ToLowerInvariant().GetHashCode() ?? 0);
                    h = h * 31 + (k.Version?.ToLowerInvariant().GetHashCode() ?? 0);
                    return h;
                }
            }
        }
    }
}
#endif
