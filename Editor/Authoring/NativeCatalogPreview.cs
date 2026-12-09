using System;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public static class NativeCatalogPreview
    {
        private static Func<PrefabGameAssetIndex, string, string, GameAssetRuntimeEnvironment> _openProfile;
        private static string _profileName;

        public static void Configure(string name, Func<PrefabGameAssetIndex, string, string, GameAssetRuntimeEnvironment> openProfile)
        {
            _profileName = name;
            _openProfile = openProfile;
        }

        public static JObject Read(JObject query)
        {
            if (!TryOpen(out var index, out var opened, out var roots, out var error))
                return Failure(error);

            using var environment = opened;
            var profile = new JObject
            {
                ["name"] = _profileName,
                ["index"] = PrefabGameAssetIndexConfiguration.IndexAssetPath,
                ["nativeContentHash"] = environment.PrefabDefinitions.NativeContentHash,
                ["fingerprint"] = environment.ContentProfileFingerprint,
                ["runtimeSchemaHash"] = environment.RuntimeSchemaHash,
                ["policy"] = environment.PrefabOverridePolicy.ToString(),
                ["modules"] = new JArray(environment.LibraryLock.Mods.Values.OrderBy(module => module.Mod, StringComparer.Ordinal).Select(module => new JObject
                {
                    ["moduleId"] = module.Mod,
                    ["version"] = module.ManifestVersion,
                    ["contentHash"] = module.ContentHash,
                    ["sourceRoot"] = module.Mod == GameAssetLibraryManifest.BASE_MOD ? roots.BasePackageRoot : Path.Combine(roots.AssetsRoot, module.Mod)
                }))
            };
            var result = Read(index, environment, query ?? new JObject());
            result["profile"] = profile;
            return result;
        }

        internal static bool TryOpen(out PrefabGameAssetIndex index, out GameAssetRuntimeEnvironment environment, out (string BasePackageRoot, string AssetsRoot) roots, out string error)
        {
            index = null;
            environment = null;
            roots = default;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                error = "Native authoring preview requires Edit mode.";
                return false;
            }
            if (_openProfile == null || !PrefabGameAssetIndexConfiguration.IsConfigured)
            {
                error = "This project has no configured native preview profile.";
                return false;
            }

            index = GameAssetEditorCatalog.LoadPrefabIndex();
            if (index == null)
            {
                error = $"The prepared prefab index is unavailable at {PrefabGameAssetIndexConfiguration.IndexAssetPath}.";
                return false;
            }

            try
            {
                roots = GameAssetEditorCatalog.ResolveRoots();
                environment = _openProfile(index, roots.BasePackageRoot, roots.AssetsRoot);
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        public static JObject Read(PrefabGameAssetIndex index, GameAssetRuntimeEnvironment environment, JObject query)
        {
            var sourceGuid = query.Value<string>("guid");
            var key = query["key"] as JObject;
            var placementId = query.Value<string>("placementId");
            if (sourceGuid == null && key == null && placementId == null)
                return new JObject { ["ok"] = true, ["rows"] = new JArray(index.Entries.Select(Describe)) };
            if (key != null && sourceGuid != null)
                return Failure("Choose either key or guid.");
            if (key != null)
            {
                var requested = key.ToObject<GameAssetKey>();
                if (!environment.PrefabDefinitions.TryResolveRootKey(requested, out var canonical))
                    return Failure($"Unknown or ambiguous native key '{requested}'.");
                sourceGuid = canonical.Key;
            }
            var source = index.Entries.FirstOrDefault(entry => string.Equals(entry.GUID, sourceGuid, StringComparison.OrdinalIgnoreCase));
            if (source == null)
                return Failure($"Unknown source prefab '{sourceGuid}'.");
            var response = Describe(source);
            response["overrideIds"] = new JArray(index.Overrides.Where(record => record.Source == source.Authoring).Select(record => record.Id));
            if (placementId != null)
                return ReadPlacement(placementId, source, index, environment, response);
            return ReadPrepared(source, null, null, environment, response);
        }

        private static JObject ReadPlacement(string placementId, PrefabGameAssetIndexEntry source, PrefabGameAssetIndex index, GameAssetRuntimeEnvironment environment, JObject response)
        {
            var parts = placementId.Split(':');
            if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out _) || !ulong.TryParse(parts[1], out _) || !ulong.TryParse(parts[2], out _))
                return Failure("A saved CMS placement ID is required.");
            var path = AssetDatabase.GUIDToAssetPath(parts[0]);
            if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                var preview = EditorSceneManager.OpenPreviewScene(path);
                try
                {
                    return Resolve(preview.GetRootGameObjects());
                }
                finally
                {
                    EditorSceneManager.ClosePreviewScene(preview);
                }
            }
            if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (root != null)
                    return Resolve(new[] { root });
            }
            return Failure("The placement's saved scene or prefab is unavailable.");

            JObject Resolve(GameObject[] roots)
            {
                var matches = roots.SelectMany(root => root.GetComponentsInChildren<GameAssetAuthoring>(true)).Where(authoring => PrefabGameAssetOverrideEditorUtility.GetPlacementId(authoring, path) == placementId).Take(2).ToArray();
                if (matches.Length != 1 || !GameAssetAuthoringEditorUtility.TryGetDefinition(matches[0], out var definition, out _, out _) || definition != source.Authoring)
                    return Failure("The saved placement is missing, ambiguous, or belongs to another prefab definition.");
                var record = index.Overrides.FirstOrDefault(entry => entry.Id == placementId && entry.Source == source.Authoring);
                response["composition"] = path;
                if (record?.OverridesJson != null)
                {
                    try
                    {
                        response["localOverride"] = JObject.Parse(record.OverridesJson);
                    }
                    catch (JsonReaderException error)
                    {
                        response["localOverrideDiagnostic"] = error.Message;
                    }
                }
                return ReadPrepared(source, placementId, record?.Id, environment, response);
            }
        }

        private static JObject ReadPrepared(PrefabGameAssetIndexEntry source, string placementId, string overrideId, GameAssetRuntimeEnvironment environment, JObject response)
        {
            if (!PrefabGameAssetDefinitions.TryGetAuthoredReference(source.Authoring, out var reference))
                return Failure($"Prefab '{source.GUID}' has no valid GameAsset key.");
            environment.TryReadPreparedNativePrefab(reference.RequestedKey, placementId, overrideId, out var content);
            response.Merge(PreparedNativePrefabInspection.Describe(content, environment));
            return response;
        }

        private static JObject Describe(PrefabGameAssetIndexEntry entry) => new()
        {
            ["guid"] = entry.GUID,
            ["sourcePrefab"] = AssetDatabase.GetAssetPath(entry.Authoring),
            ["readableKey"] = entry.ReadablePrefabKey,
            ["canonicalKey"] = PrefabGameAssetDefinitions.TryGetAuthoredReference(entry.Authoring, out var reference) ? JObject.FromObject(reference.RequestedKey) : null
        };

        private static JObject Failure(string reason) => new() { ["ok"] = false, ["reason"] = reason };
    }
}
