using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    public static class EntitySceneOverride
    {
        private const string PENDING = "DingoCMS.EntityInspector.SceneOverrides";

        [InitializeOnLoadMethod]
        private static void Register() => EditorApplication.playModeStateChanged += ApplyWhenEditing;

        public static bool TryStage(Component source, string path, bool value)
        {
            if (!EditorApplication.isPlaying || !TryGetSceneAddress(source, out var address))
                return false;
            using var serialized = new SerializedObject(source);
            var field = serialized.FindProperty(path);
            if (field == null || field.propertyType != SerializedPropertyType.Boolean)
                return false;
            var updates = JObject.Parse(SessionState.GetString(PENDING, "{}"));
            if (updates[address] is not JObject fields)
            {
                fields = new JObject();
                updates[address] = fields;
            }
            fields[path] = new JObject { ["type"] = source.GetType().AssemblyQualifiedName, ["value"] = value };
            SessionState.SetString(PENDING, updates.ToString(Formatting.None));
            return true;
        }

        private static bool TryGetSceneAddress(Component source, out string address)
        {
            address = null;
            if (source == null || EditorUtility.IsPersistent(source) || !PrefabUtility.IsPartOfPrefabInstance(source))
                return false;
            var scenePath = source.gameObject.scene.path;
            if (string.IsNullOrEmpty(scenePath))
                return false;
            var id = GlobalObjectId.GetGlobalObjectIdSlow(source);
            if (id.targetObjectId == 0 || id.assetGUID.ToString() != AssetDatabase.AssetPathToGUID(scenePath))
                return false;
            address = id.ToString();
            return true;
        }

        private static void ApplyWhenEditing(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.EnteredEditMode)
                return;
            var updates = JObject.Parse(SessionState.GetString(PENDING, "{}"));
            SessionState.EraseString(PENDING);
            foreach (var target in updates.Properties())
            {
                foreach (var field in ((JObject)target.Value).Properties())
                {
                    if (!Apply(target.Name, field.Name, field.Value.Value<string>("type"), field.Value.Value<bool>("value")))
                        Debug.LogWarning($"CMS could not apply the staged scene override '{field.Name}' to '{target.Name}'.");
                }
            }
        }

        public static bool Apply(string address, string path, string componentType, bool value)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || !GlobalObjectId.TryParse(address, out var id) ||
                GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) is not Component source ||
                source.GetType().AssemblyQualifiedName != componentType || !PrefabUtility.IsPartOfPrefabInstance(source))
                return false;
            using var serialized = new SerializedObject(source);
            var field = serialized.FindProperty(path);
            if (field == null || field.propertyType != SerializedPropertyType.Boolean)
                return false;
            field.boolValue = value;
            if (serialized.ApplyModifiedProperties())
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(source);
                EditorSceneManager.MarkSceneDirty(source.gameObject.scene);
            }
            return true;
        }
    }
}
