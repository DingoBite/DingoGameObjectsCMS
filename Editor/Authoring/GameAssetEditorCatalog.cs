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

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public static class GameAssetEditorCatalog
    {
        private static string _packagedRoot;

        public static void ConfigurePackagedRoot(string root) => _packagedRoot = root;

        internal static IReadOnlyList<GameAssetBrowserEntry> Read(out string diagnostics)
        {
            var entries = new Dictionary<string, GameAssetBrowserEntry>(StringComparer.Ordinal);
            var errors = new List<string>();
            ReadModules(GameAssetModPathPolicy.GetAssetsRootPath());
            ReadModules(_packagedRoot);

            var index = PrefabGameAssetIndexConfiguration.IsConfigured ? AssetDatabase.LoadAssetAtPath<PrefabGameAssetIndex>(PrefabGameAssetIndexConfiguration.IndexAssetPath) : null;
            if (index != null)
            {
                foreach (var entry in index.Entries)
                {
                    if (entry == null || !PrefabGameAssetDefinitions.TryGetAuthoredReference(entry.Authoring, out var reference))
                        continue;
                    var key = reference.RequestedKey;
                    entries[GameAssetRequestKey.Normalize(key)] = new GameAssetBrowserEntry(key, entry.Authoring.gameObject.name, entry.ReadablePrefabKey);
                }
            }

            diagnostics = string.Join("\n", errors);
            return entries.Values.ToArray();

            void ReadModules(string root)
            {
                if (!Directory.Exists(root))
                    return;
                try
                {
                    foreach (var directory in GameAssetLibraryDirectoryPolicy.EnumerateModuleDirectories(root))
                    {
                        var path = Path.Combine(directory, ModManifest.FILE_NAME);
                        if (!File.Exists(path))
                            continue;
                        try
                        {
                            var manifest = JsonConvert.DeserializeObject<ModManifest>(File.ReadAllText(path), GameAssetJson.DataSettings);
                            if (manifest == null || manifest.Mod != Path.GetFileName(directory))
                            {
                                errors.Add($"Invalid GameAsset manifest at {path}.");
                                continue;
                            }
                            foreach (var entry in manifest.Assets ?? new List<ModManifestEntry>())
                            {
                                if (entry == null || entry.Key.Mod != manifest.Mod || !HasName(entry.Key) || !GameAssetVersionUtils.TryParse(entry.Key.Version, out _, out _, out _))
                                    continue;
                                entries[GameAssetRequestKey.Normalize(entry.Key)] = new GameAssetBrowserEntry(entry.Key, entry.Key.Key, moduleRoot: directory, relativeJsonPath: entry.RelativeJsonPath);
                            }
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                        {
                            errors.Add($"Cannot read {path}\n{exception.Message}");
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"Cannot read {root}\n{exception.Message}");
                }
            }
        }

        internal static bool HasName(GameAssetKey key) => !string.IsNullOrWhiteSpace(key.Key) && key.Key != GameAssetKey.NONE;

        internal static GameAsset ReadPackagedAsset(GameAssetKey key, out string error)
        {
            var entry = Read(out _).FirstOrDefault(candidate => candidate.Key == key);
            error = $"No packaged Game Asset document was found for {key}.";
            if (string.IsNullOrEmpty(entry.ModuleRoot))
                return null;

            try
            {
                var path = GameAssetModuleContentScanner.ResolveInsideRoot(entry.ModuleRoot, entry.RelativeJsonPath);
                var asset = GameAssetJson.FromJson(File.ReadAllText(path));
                if (asset is GameAsset definition && definition.Key == key)
                {
                    definition.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
                    error = null;
                    return definition;
                }
                if (asset != null)
                    UnityEngine.Object.DestroyImmediate(asset);
                error = $"The document for {key} has a different identity or does not define a Game Asset.";
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                error = $"Cannot read {key}\n{exception.Message}";
            }
            return null;
        }

        internal static string PrefabPath(GameAssetKey key) =>
            key.Mod == PrefabGameAssetDefinitions.MOD && HasName(key) ? AssetDatabase.GUIDToAssetPath(key.Key) : string.Empty;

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
        public readonly string ModuleRoot;
        public readonly string RelativeJsonPath;

        public GameAssetBrowserEntry(GameAssetKey key, string name, string alias = null, string moduleRoot = null, string relativeJsonPath = null)
        {
            Key = key;
            Name = name;
            Alias = alias;
            ModuleRoot = moduleRoot;
            RelativeJsonPath = relativeJsonPath;
        }
    }
}
