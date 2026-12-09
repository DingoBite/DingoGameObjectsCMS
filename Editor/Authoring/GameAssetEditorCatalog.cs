using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.AssetsEdit;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public static class GameAssetEditorCatalog
    {
        private static Func<(string BasePackageRoot, string AssetsRoot)> _resolveRoots;

        public static void ConfigureRoots(Func<(string BasePackageRoot, string AssetsRoot)> resolveRoots) => _resolveRoots = resolveRoots;

        internal static (string BasePackageRoot, string AssetsRoot) ResolveRoots() => _resolveRoots?.Invoke() ?? (null, GameAssetModPathPolicy.GetAssetsRootPath());

        internal static PrefabGameAssetIndex LoadPrefabIndex() => PrefabGameAssetIndexConfiguration.IsConfigured ? AssetDatabase.LoadAssetAtPath<PrefabGameAssetIndex>(PrefabGameAssetIndexConfiguration.IndexAssetPath) : null;

        internal static IReadOnlyList<GameAssetBrowserEntry> Read(out string diagnostics)
        {
            var entries = new Dictionary<string, GameAssetBrowserEntry>(StringComparer.Ordinal);
            var errors = new List<string>();
            try
            {
                var (baseRoot, assetsRoot) = ResolveRoots();
                foreach (var (id, root) in GameAssetLibraryDirectoryPolicy.EnumerateModuleRoots(baseRoot, assetsRoot))
                {
                    ReadModule(id, root, entries, errors);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                errors.Add(exception.Message);
            }

            var index = LoadPrefabIndex();
            if (index != null)
            {
                foreach (var entry in index.Entries)
                {
                    if (entry == null || !PrefabGameAssetDefinitions.TryGetAuthoredReference(entry.Authoring, out var reference))
                        continue;
                    var key = reference.RequestedKey;
                    entries[GameAssetRequestKey.Normalize(key)] = new GameAssetBrowserEntry(key, entry.Authoring.gameObject.name, entry.ReadablePrefabKey, entry.Authoring);
                }
            }

            diagnostics = string.Join("\n", errors);
            return entries.Values.ToArray();
        }

        private static void ReadModule(string id, string root, IDictionary<string, GameAssetBrowserEntry> entries, ICollection<string> errors)
        {
            var path = Path.Combine(root, ModManifest.FILE_NAME);
            if (!File.Exists(path))
                return;
            try
            {
                var manifest = JsonConvert.DeserializeObject<ModManifest>(File.ReadAllText(path), GameAssetJson.DataSettings);
                if (manifest == null || manifest.Mod != id)
                {
                    errors.Add($"Invalid GameAsset manifest at {path}.");
                    return;
                }

                foreach (var entry in manifest.Assets ?? new List<ModManifestEntry>())
                {
                    if (entry == null || entry.Key.Mod != id || !HasName(entry.Key) || !GameAssetVersionUtils.TryParse(entry.Key.Version, out _, out _, out _))
                        continue;
                    entries[GameAssetRequestKey.Normalize(entry.Key)] = new GameAssetBrowserEntry(entry.Key, entry.Key.Key, moduleRoot: root, relativeJsonPath: entry.RelativeJsonPath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                errors.Add($"Cannot read {path}\n{exception.Message}");
            }
        }

        internal static bool HasName(GameAssetKey key) => !string.IsNullOrWhiteSpace(key.Key) && key.Key != GameAssetKey.NONE;

        internal static GameAssetBrowserEntry? Resolve(IReadOnlyList<GameAssetBrowserEntry> entries, GameAssetKey requested)
        {
            var versionless = string.IsNullOrWhiteSpace(requested.Version);
            var normalized = GameAssetRequestKey.Normalize(requested);
            var identity = GameAssetIdentityKey.Normalize(requested);
            GameAssetBrowserEntry? latest = null;
            GameAssetBrowserEntry? alias = null;
            var ambiguousAlias = false;
            foreach (var entry in entries)
            {
                if (GameAssetRequestKey.Normalize(entry.Key) == normalized)
                    return entry;
                if (versionless && GameAssetIdentityKey.Normalize(entry.Key) == identity && (!latest.HasValue || GameAssetVersionUtils.Compare(entry.Key.Version, latest.Value.Key.Version) > 0))
                    latest = entry;
                if (string.IsNullOrWhiteSpace(entry.Alias))
                    continue;

                var aliasKey = new GameAssetKey(entry.Key.Mod, entry.Key.Type, entry.Alias, versionless ? string.Empty : entry.Key.Version);
                if (GameAssetRequestKey.Normalize(aliasKey) == normalized)
                {
                    ambiguousAlias |= alias.HasValue;
                    alias = entry;
                }
            }
            return latest ?? (ambiguousAlias ? null : alias);
        }

        internal static GameAsset ReadDocument(GameAssetBrowserEntry entry, out string error)
        {
            try
            {
                var path = GameAssetModuleContentScanner.ResolveInsideRoot(entry.ModuleRoot, entry.RelativeJsonPath);
                var asset = GameAssetJson.FromJson(File.ReadAllText(path));
                if (asset is GameAsset definition && definition.Key == entry.Key)
                {
                    definition.hideFlags = HideFlags.HideAndDontSave;
                    error = null;
                    return definition;
                }
                if (asset != null)
                    Object.DestroyImmediate(asset);
                error = $"The document for {entry.Key} at {path} has a different identity or does not define a Game Asset.";
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                error = $"Cannot read {entry.Key}\n{exception.Message}";
            }
            return null;
        }

        private static string PrefabPath(GameAssetKey key) => key.Mod == PrefabGameAssetDefinitions.MOD && HasName(key) ? AssetDatabase.GUIDToAssetPath(key.Key) : string.Empty;

        internal static string DisplayName(GameAssetKey key)
        {
            if (!HasName(key))
                return "None (Game Asset)";
            var path = PrefabPath(key);
            return string.IsNullOrEmpty(path) ? key.Key : Path.GetFileNameWithoutExtension(path);
        }
    }

    internal readonly struct GameAssetBrowserEntry
    {
        public readonly GameAssetKey Key;
        public readonly string Name;
        public readonly string Alias;
        public readonly GameAssetAuthoring Authoring;
        public readonly string ModuleRoot;
        public readonly string RelativeJsonPath;

        public readonly string SourcePath;

        public GameAssetBrowserEntry(GameAssetKey key, string name, string alias = null, GameAssetAuthoring authoring = null, string moduleRoot = null, string relativeJsonPath = null)
        {
            Key = key;
            Name = name;
            Alias = alias;
            Authoring = authoring;
            ModuleRoot = moduleRoot;
            RelativeJsonPath = relativeJsonPath;
            SourcePath = authoring != null ? AssetDatabase.GetAssetPath(authoring) : Path.Combine(moduleRoot ?? string.Empty, relativeJsonPath ?? string.Empty);
        }
    }
}
