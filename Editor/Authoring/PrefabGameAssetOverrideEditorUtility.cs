using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public static class PrefabGameAssetOverrideEditorUtility
    {
        private static bool _savingMetadata;

        public static bool IsBakingSavedAssets => _savingMetadata;

        public static IReadOnlyList<PrefabGameAssetOverrideEntry> CollectOverrides(IReadOnlyList<PrefabGameAssetIndexEntry> entries, PrefabGameAssetContentHashCache hashCache = null, GameAssetAuthoringPreparation preparation = null)
        {
            hashCache ??= new PrefabGameAssetContentHashCache();
            preparation ??= new GameAssetAuthoringPreparation();
            var paths = CollectHierarchyAssetPaths(entries);
            BakeSavedAssets(paths.Where(path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)), true, preparation);
            hashCache.Clear();
            var overrides = new List<PrefabGameAssetOverrideEntry>();
            foreach (var path in paths)
            {
                if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (prefab != null)
                        CollectHierarchyOverrides(prefab, path, preparation, hashCache, overrides);
                    continue;
                }
                var scene = default(Scene);
                try
                {
                    scene = EditorSceneManager.OpenPreviewScene(path);
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        CollectHierarchyOverrides(root, path, preparation, hashCache, overrides);
                    }
                }
                finally
                {
                    if (scene.IsValid())
                    {
                        foreach (var root in scene.GetRootGameObjects())
                        {
                            preparation.ReleaseHierarchy(root);
                        }
                        EditorSceneManager.ClosePreviewScene(scene);
                    }
                }
            }
            return overrides;
        }

        private static void CollectHierarchyOverrides(GameObject root, string path, GameAssetAuthoringPreparation preparation, PrefabGameAssetContentHashCache hashCache, ICollection<PrefabGameAssetOverrideEntry> overrides)
        {
            foreach (var authoring in root.GetComponentsInChildren<GameAssetAuthoring>(true))
            {
                if (TryCreatePreparedOverride(authoring, path, out var entry, out _, out _, preparation, hashCache) && entry != null)
                    overrides.Add(entry);
            }
        }

        public static IReadOnlyList<string> CollectHierarchyAssetPaths(IReadOnlyList<PrefabGameAssetIndexEntry> entries)
        {
            var script = entries.Count > 0 ? MonoScript.FromMonoBehaviour(entries[0].Authoring) : MonoImporter.GetAllRuntimeMonoScripts().First(candidate => candidate.GetClass() == typeof(GameAssetAuthoring));
            var scriptPath = AssetDatabase.GetAssetPath(script);
            var candidates = AssetDatabase.FindAssets("t:Prefab t:Scene", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).Where(PrefabGameAssetIndexConfiguration.Includes).Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var relevant = new HashSet<string>(entries.Select(entry => AssetDatabase.GetAssetPath(entry.Authoring)), StringComparer.Ordinal);
            var relevantPending = new Queue<string>(relevant);
            var pending = new Queue<string>(candidates);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            while (pending.Count > 0)
            {
                var path = pending.Dequeue();
                if (!visited.Add(path))
                    continue;
                foreach (var dependency in AssetDatabase.GetDependencies(path, false))
                {
                    if (string.Equals(dependency, scriptPath, StringComparison.Ordinal) && relevant.Add(path))
                        relevantPending.Enqueue(path);
                    if (string.Equals(dependency, path, StringComparison.Ordinal) || !dependency.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!parents.TryGetValue(dependency, out var dependencyParents))
                    {
                        dependencyParents = new HashSet<string>(StringComparer.Ordinal);
                        parents.Add(dependency, dependencyParents);
                    }
                    dependencyParents.Add(path);
                    if (!visited.Contains(dependency))
                        pending.Enqueue(dependency);
                }
            }
            while (relevantPending.Count > 0)
            {
                var path = relevantPending.Dequeue();
                if (!parents.TryGetValue(path, out var dependencyParents))
                    continue;
                foreach (var parent in dependencyParents)
                {
                    if (relevant.Add(parent))
                        relevantPending.Enqueue(parent);
                }
            }
            return candidates.Where(relevant.Contains).ToArray();
        }

        public static bool ApplyIndexedSceneMetadata(Scene scene, PrefabGameAssetIndex index)
        {
            if (index == null)
                throw new ArgumentNullException(nameof(index));
            var records = index.Overrides.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
            var sceneGuid = string.IsNullOrEmpty(scene.path) ? null : AssetDatabase.AssetPathToGUID(scene.path);
            var scenePrefix = string.IsNullOrEmpty(sceneGuid) ? null : sceneGuid + ":";
            var placements = new Dictionary<GameAssetAuthoring, string>();
            var changed = false;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var authoring in root.GetComponentsInChildren<GameAssetAuthoring>(true))
                {
                    var bakedPlacement = authoring.PlacementId;
                    var scenePlacement = scenePrefix != null && bakedPlacement?.StartsWith(scenePrefix, StringComparison.Ordinal) == true ? bakedPlacement : null;
                    if (!GameAssetAuthoringEditorUtility.TryGetDefinition(authoring, out var source, out var sourceGuid, out _))
                    {
                        // Processed scene copies can lose their prefab connections after authoring validation.
                        // Preserve only baked identities whose source and optional override exist in this index.
                        var bakedSource = string.IsNullOrEmpty(authoring.SourceDefinitionGuid) ? null : index.Entries.FirstOrDefault(entry => entry.GUID == authoring.SourceDefinitionGuid && entry.Authoring != null)?.Authoring;
                        var bakedOverride = authoring.RuntimeOverrideId;
                        if (PrefabUtility.GetCorrespondingObjectFromSource(authoring) == null && bakedSource != null && (string.IsNullOrEmpty(bakedOverride) || records.TryGetValue(bakedOverride, out var bakedRecord) && bakedRecord.Source == bakedSource))
                        {
                            placements.Add(authoring, scenePrefix == null ? bakedPlacement : scenePlacement);
                            continue;
                        }
                        changed |= authoring.SetRuntimeDefinitionSource(null);
                        placements.Add(authoring, null);
                        continue;
                    }
                    // Unity may keep the prefab connection while omitting the processed copy's object ID.
                    if (!TryGetRecordId(authoring, scene.path, out var recordId))
                        recordId = scenePlacement;
                    var hasOverride = recordId != null && records.TryGetValue(recordId, out var record) && record.Source == source;
                    changed |= authoring.SetRuntimeDefinitionSource(sourceGuid, hasOverride ? recordId : null);
                    placements.Add(authoring, recordId);
                }
            }
            var duplicates = FindDuplicatePlacementIds(placements.Values);
            foreach (var id in duplicates)
            {
                Debug.LogError(DuplicatePlacementError(scene.path, id));
            }
            foreach (var pair in placements)
            {
                changed |= pair.Key.SetRuntimePlacementId(duplicates.Contains(pair.Value) ? null : pair.Value);
            }
            return changed;
        }

        public static bool TryCreateOverride(GameAssetAuthoring authoring, string assetPath, out PrefabGameAssetOverrideEntry entry, out string sourceGuid, out string error, PrefabGameAssetContentHashCache hashCache = null)
        {
            return TryCreatePreparedOverride(authoring, assetPath, out entry, out sourceGuid, out error, new GameAssetAuthoringPreparation(), hashCache);
        }

        public static bool TryCreatePreparedOverride(GameAssetAuthoring authoring, string assetPath, out PrefabGameAssetOverrideEntry entry, out string sourceGuid, out string error, GameAssetAuthoringPreparation preparation, PrefabGameAssetContentHashCache hashCache = null, bool collectHash = true)
        {
            entry = null;
            sourceGuid = null;
            if (!GameAssetAuthoringEditorUtility.TryGetDefinition(authoring, out var source, out sourceGuid, out var isDefinition, out error))
                return false;
            if (isDefinition)
                return true;
            if (!GameAssetAuthoringEditorUtility.TryCollect(authoring, out var effective, out error, preparation))
                return false;
            if (!GameAssetAuthoringEditorUtility.TryCollect(source, out var original, out error, preparation))
                return false;
            try
            {
                var serializer = CreateComponentSerializer(includeNulls: false);
                JsonSerializer sparseSerializer = null;
                var originalByType = original.Components.ToDictionary(component => component.GetType());
                var changed = new List<JObject>();
                var sparse = new GameAssetOverrides();
                foreach (var component in effective.Components)
                {
                    var sourceComponent = originalByType[component.GetType()];
                    var value = SerializeComponent(component, serializer);
                    if (JToken.DeepEquals(value, SerializeComponent(sourceComponent, serializer)))
                        continue;

                    changed.Add(value);
                    sparseSerializer ??= CreateComponentSerializer(includeNulls: true);
                    PrefabGameAssetSparseOverrides.Collect(SerializeComponent(sourceComponent, sparseSerializer), SerializeComponent(component, sparseSerializer), sparse);
                }
                if (changed.Count == 0)
                    return true;
                if (!TryGetRecordId(authoring, assetPath, out var recordId))
                {
                    error = "Save the prefab or scene before preparing its instance override identity.";
                    return false;
                }
                var overridesJson = GameAssetDocumentComposer.CanonicalizeOverrides(new GameAssetOverrides { OverrideComponents = changed });
                var sparseOverridesJson = sparse.HasAny ? GameAssetDocumentComposer.CanonicalizeOverrides(sparse) : null;
                entry = new PrefabGameAssetOverrideEntry(recordId, source, CloneComponents(effective.Components), overridesJson, collectHash ? PrefabGameAssetContentHashUtility.Compute(assetPath, effective.Components, hashCache) : null, sparseOverridesJson);
                return true;
            }
            catch (Exception exception)
            {
                error = "Prefab instance values could not be frozen: " + exception.Message;
                return false;
            }
        }

        public static bool BakeHierarchy(GameObject root, string path)
        {
            return BakeHierarchy(root, path, new GameAssetAuthoringPreparation());
        }

        public static bool BakeScene(Scene scene)
        {
            return BakeHierarchies(scene.GetRootGameObjects(), scene.path, new GameAssetAuthoringPreparation());
        }

        public static void BakeSavedAssets(IEnumerable<string> paths, bool savePrefabs = true, GameAssetAuthoringPreparation preparation = null)
        {
            if (_savingMetadata)
                return;
            _savingMetadata = true;
            try
            {
                preparation ??= new GameAssetAuthoringPreparation();
                var sourcePaths = paths.Where(PrefabGameAssetIndexConfiguration.Includes).Distinct(StringComparer.Ordinal).ToArray();
                foreach (var path in sourcePaths.Where(path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (prefab != null && prefab.TryGetComponent<GameAssetAuthoring>(out var authoring))
                    {
                        GameAssetAuthoringEditorUtility.TryPrepareConverters(authoring, out var changed, out _, preparation);
                        changed |= authoring.SetRuntimeDefinitionSource(AssetDatabase.AssetPathToGUID(path));
                        changed |= EditorUtility.IsDirty(authoring);
                        if (changed)
                        {
                            EditorUtility.SetDirty(authoring);
                            if (savePrefabs)
                            {
                                PrefabUtility.SavePrefabAsset(prefab);
                                preparation.Invalidate();
                            }
                        }
                    }
                }
                foreach (var path in sourcePaths)
                {
                    if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        if (prefab != null && BakeHierarchy(prefab, path, preparation) && savePrefabs)
                        {
                            PrefabUtility.SavePrefabAsset(prefab);
                            preparation.Invalidate();
                        }
                    }
                    else if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    {
                        var scene = SceneManager.GetSceneByPath(path);
                        if (!scene.IsValid() || !scene.isLoaded)
                            continue;
                        BakeHierarchies(scene.GetRootGameObjects(), path, preparation);
                    }
                }
            }
            finally
            {
                _savingMetadata = false;
            }
        }

        private static bool BakeHierarchy(GameObject root, string path, GameAssetAuthoringPreparation preparation)
        {
            return BakeHierarchies(new[] { root }, path, preparation);
        }

        private static bool BakeHierarchies(IEnumerable<GameObject> roots, string path, GameAssetAuthoringPreparation preparation)
        {
            var placements = roots.SelectMany(root => root.GetComponentsInChildren<GameAssetAuthoring>(true)).ToDictionary(authoring => authoring, authoring => GetPlacementId(authoring, path));
            var duplicates = FindDuplicatePlacementIds(placements.Values);
            var changed = false;
            foreach (var pair in placements)
            {
                var authoring = pair.Key;
                GameAssetAuthoringEditorUtility.TryPrepareConverters(authoring, out var prepared, out _, preparation);
                changed |= prepared || EditorUtility.IsDirty(authoring);
                if (!TryCreatePreparedOverride(authoring, path, out var entry, out var sourceGuid, out _, preparation, null, false))
                {
                    // Validation reports the rejected content once. Do not retain an older valid override's identity.
                    if (!GameAssetAuthoringEditorUtility.TryGetDefinition(authoring, out _, out sourceGuid, out _))
                        sourceGuid = null;
                    entry = null;
                }
                var placementId = string.IsNullOrEmpty(sourceGuid) || duplicates.Contains(pair.Value) ? null : pair.Value;
                var definitionChanged = authoring.SetRuntimeDefinitionSource(sourceGuid, entry?.Id);
                var placementChanged = authoring.SetRuntimePlacementId(placementId);
                if (definitionChanged || placementChanged)
                {
                    EditorUtility.SetDirty(authoring);
                    if (PrefabUtility.IsPartOfPrefabInstance(authoring))
                        PrefabUtility.RecordPrefabInstancePropertyModifications(authoring);
                    changed = true;
                }
            }
            return changed;
        }

        private static JsonSerializer CreateComponentSerializer(bool includeNulls)
        {
            var serializer = JsonSerializer.Create(GameAssetJson.Settings);
            if (includeNulls)
                serializer.NullValueHandling = NullValueHandling.Include;
            serializer.Converters.Insert(0, new PrefabGameAssetUnityIdentityJsonConverter());
            return serializer;
        }

        private static JObject SerializeComponent(GameAssetComponent component, JsonSerializer serializer)
        {
            var result = JObject.FromObject(component, serializer);
            serializer.SerializationBinder.BindToName(component.GetType(), out _, out var typeName);
            result[GameAssetDocumentComposer.TYPE_PROPERTY] = typeName;
            return GameAssetDocumentComposer.NormalizeTypeNames(result);
        }

        private static bool TryGetRecordId(GameAssetAuthoring authoring, string path, out string recordId)
        {
            recordId = null;
            var id = GlobalObjectId.GetGlobalObjectIdSlow(authoring);
            var assetGuid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(assetGuid) || id.targetObjectId == 0)
                return false;
            recordId = assetGuid + ":" + id.targetObjectId + ":" + id.targetPrefabId;
            return true;
        }

        internal static string GetPlacementId(GameAssetAuthoring authoring, string path) => TryGetRecordId(authoring, path, out var id) ? id : null;

        internal static HashSet<string> FindDuplicatePlacementIds(IEnumerable<string> ids) => ids.Where(id => !string.IsNullOrEmpty(id)).GroupBy(id => id, StringComparer.Ordinal).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        internal static string DuplicatePlacementError(string path, string id) => $"[Prefab GameAsset content] {path}: duplicate placement identity '{id}'. Fallback: the affected placements have no runtime placement address.";

        private static IReadOnlyList<GameAssetComponent> CloneComponents(IEnumerable<GameAssetComponent> components)
        {
            var source = ScriptableObject.CreateInstance<GameAsset>();
            GameAsset clone = null;
            try
            {
                source.SetComponents(components);
                clone = UnityEngine.Object.Instantiate(source);
                return clone.Components.ToArray();
            }
            finally
            {
                if (clone != null)
                    UnityEngine.Object.DestroyImmediate(clone);
                UnityEngine.Object.DestroyImmediate(source);
            }
        }
    }

    public class PrefabGameAssetUnityIdentityJsonConverter : JsonConverter
    {
        public const string ASSET_GUID_PROPERTY = "UnityAssetGuid";
        public const string FILE_ID_PROPERTY = "LocalFileId";

        public override bool CanConvert(Type objectType) => typeof(UnityEngine.Object).IsAssignableFrom(objectType);

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            if (value is not UnityEngine.Object asset || asset == null)
            {
                writer.WriteNull();
                return;
            }
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long fileId) || string.IsNullOrEmpty(guid))
                throw new InvalidOperationException("Definition resources must be persistent Unity assets: " + asset.name);
            writer.WriteStartObject();
            writer.WritePropertyName(ASSET_GUID_PROPERTY);
            writer.WriteValue(guid);
            writer.WritePropertyName(FILE_ID_PROPERTY);
            writer.WriteValue(fileId);
            writer.WriteEndObject();
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            throw new NotSupportedException("Native Unity identities are used only to fingerprint frozen prefab overrides.");
        }
    }

    [InitializeOnLoad]
    public static class PrefabGameAssetSceneSaveHook
    {
        private static bool _saving;

        static PrefabGameAssetSceneSaveHook()
        {
            EditorSceneManager.sceneSaved += OnSceneSaved;
        }

        private static void OnSceneSaved(Scene scene)
        {
            if (_saving || EditorSceneManager.IsPreviewScene(scene) || !PrefabGameAssetIndexConfiguration.Includes(scene.path))
                return;
            _saving = true;
            try
            {
                if (PrefabGameAssetOverrideEditorUtility.BakeScene(scene))
                    EditorSceneManager.SaveScene(scene);
                PrefabGameAssetIndexEditorUtility.RequestReconcile();
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            finally
            {
                _saving = false;
            }
        }
    }

    public class PrefabGameAssetSceneBuildProcessor : IProcessSceneWithReport
    {
        public int callbackOrder => -1;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (!PrefabGameAssetIndexConfiguration.IsConfigured || !PrefabGameAssetIndexConfiguration.Includes(scene.path))
                return;
            var index = AssetDatabase.LoadAssetAtPath<PrefabGameAssetIndex>(PrefabGameAssetIndexConfiguration.IndexAssetPath);
            PrefabGameAssetOverrideEditorUtility.ApplyIndexedSceneMetadata(scene, index);
        }
    }
}
