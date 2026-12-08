using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using MackySoft.SerializeReferenceExtensions.Editor;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    [CustomEditor(typeof(GameAssetAuthoring))]
    public class GameAssetAuthoringInspector : UnityEditor.Editor
    {
        private readonly EntityInspectorGUI _entity = new();
        private GameAsset _preview;
        private bool _showPreview;
        private bool _compactPreview;
        private bool _needsRefresh = true;
        private GameAssetAuthoringCollection _collection;
        private GameAssetAuthoring _definition;
        private string _guid;
        private string _ownershipError;
        private string _collectionError;
        private bool _hasDefinition;
        private bool _isDefinition;

        private void OnEnable()
        {
            Undo.undoRedoPerformed += InvalidatePreview;
            EditorApplication.projectChanged += InvalidatePreview;
            ObjectChangeEvents.changesPublished += OnObjectChanges;
            _needsRefresh = true;
        }

        public override void OnInspectorGUI()
        {
            var authoring = (GameAssetAuthoring)target;
            if (Application.IsPlaying(authoring.gameObject))
            {
                _entity.DrawForScene(authoring.gameObject, authoringRoot: true);
                return;
            }
            _entity.DrawAuthoringToolbar(authoring, _compactPreview ? null : () => DrawBindingActions(authoring), showGizmos: !_compactPreview);
            DrawAuthoring(authoring);
        }

        internal void ConfigureForPreview()
        {
            _compactPreview = true;
            _showPreview = true;
        }

        public override bool RequiresConstantRepaint() => target is GameAssetAuthoring authoring && Application.IsPlaying(authoring.gameObject);

        private void DrawBindingActions(GameAssetAuthoring authoring)
        {
            using (new EditorGUI.DisabledScope(!GameAssetAuthoringEditorUtility.IsDefinitionAuthoring(authoring)))
            {
                if (GUILayout.Button(new GUIContent("S", "Find sources with a single matching component in this prefab"), EditorStyles.toolbarButton, GUILayout.Width(23f)) &&
                    GameAssetAuthoringEditorUtility.FillSources(authoring))
                    InvalidatePreview();
                if (GUILayout.Button(new GUIContent("C", "Assign the first compatible converter to each selected source with an empty converter"), EditorStyles.toolbarButton, GUILayout.Width(23f)) &&
                    GameAssetAuthoringEditorUtility.FillConverters(authoring))
                    InvalidatePreview();
            }
        }

        private void DrawAuthoring(GameAssetAuthoring authoring)
        {
            RefreshPreview(authoring);
            serializedObject.Update();
            if (InspectorHiddenFields.Show)
            {
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUILayout.ObjectField("Script", MonoScript.FromMonoBehaviour(authoring), typeof(MonoScript), false);
                    if (_hasDefinition)
                    {
                        EditorGUILayout.TextField("Prefab GUID", _guid);
                        EditorGUILayout.ObjectField("Source definition", _definition.gameObject, typeof(GameObject), false);
                    }
                }
            }
            if (!_hasDefinition)
                EditorGUILayout.HelpBox(_ownershipError, MessageType.Error);
            else if (!_isDefinition)
                EditorGUILayout.HelpBox("This instance may override values. Component types, converter sources and binding composition belong to its prefab. Saved instance values become generated derived definitions during runtime preparation.", MessageType.Info);

            if (!_compactPreview)
                DrawAuthoringSetup(authoring);
            DrawConverterSourceFields(authoring);

            if (_collection == null)
            {
                if (_hasDefinition)
                    EditorGUILayout.HelpBox(_collectionError, MessageType.Error);
                return;
            }
            if (!_compactPreview && !InspectorHiddenFields.Show)
                return;
            if (InspectorHiddenFields.Show)
                EditorGUILayout.HelpBox($"Valid definition: {_collection.Components.Count} GAC components. Preview creates definition data only.", MessageType.Info);
            _showPreview = EditorGUILayout.Foldout(_showPreview, "Authored GAC Preview", true);
            if (!_showPreview)
                return;
            if (_preview == null)
            {
                _preview = ScriptableObject.CreateInstance<GameAsset>();
                _preview.hideFlags = HideFlags.HideAndDontSave;
                _preview.SetComponents(_collection.Components);
            }
            GameAssetAuthoringInspectorGUI.DrawComponents(_preview, _collection.Sources);
        }

        private void DrawAuthoringSetup(GameAssetAuthoring authoring)
        {
            if (_hasDefinition)
            {
                if (_isDefinition)
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("_assetType"), new GUIContent("Game Asset Type", "Semantic category in the GameAsset key, such as weapon or door."));
                else
                    EditorGUILayout.LabelField("Game Asset Type", _definition.AssetType);
                if (!PrefabGameAssetDefinitions.IsValidAssetType(_definition.AssetType))
                    EditorGUILayout.HelpBox("Set a lowercase Game Asset Type, using letters, digits and hyphens.", MessageType.Error);
            }

            if (InspectorHiddenFields.Show && _hasDefinition && _isDefinition)
                EditorGUILayout.PropertyField(serializedObject.FindProperty("_readablePrefabKey"), new GUIContent("Readable prefab key"));

            var components = serializedObject.FindProperty("_components");
            var converters = serializedObject.FindProperty("_converters");
            if (_hasDefinition && !_isDefinition)
                DrawInstanceValues(components, converters);
            else
            {
                EditorGUILayout.PropertyField(components, new GUIContent("Manual GAC components"), true);
                EditorGUILayout.PropertyField(converters, new GUIContent("Converters (source → converter)"), true);
            }
            if (serializedObject.ApplyModifiedProperties())
            {
                _needsRefresh = true;
                RefreshPreview(authoring);
            }
        }

        private void DrawConverterSourceFields(GameAssetAuthoring authoring)
        {
            foreach (var binding in authoring.Converters)
            {
                if (binding.Source == null || binding.Converter?.InspectorFields.Count is not > 0)
                    continue;
                using var source = new SerializedObject(binding.Source);
                foreach (var definition in binding.Converter.InspectorFields)
                {
                    var field = source.FindProperty(definition.PropertyPath);
                    if (field != null)
                        EditorGUILayout.PropertyField(field, new GUIContent(definition.Label));
                }
                if (source.ApplyModifiedProperties())
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(binding.Source);
                    _needsRefresh = true;
                    RefreshPreview(authoring);
                }
            }
        }

        private void RefreshPreview(GameAssetAuthoring authoring)
        {
            if (!_needsRefresh)
                return;
            _needsRefresh = false;
            _hasDefinition = GameAssetAuthoringEditorUtility.TryGetDefinition(authoring, out _definition, out _guid, out _isDefinition, out _ownershipError);
            GameAssetAuthoringEditorUtility.TryCollect(authoring, out _collection, out _collectionError);
            if (_preview != null && _collection != null)
                _preview.SetComponents(_collection.Components);
        }

        private void InvalidatePreview()
        {
            _needsRefresh = true;
            Repaint();
        }

        private void OnObjectChanges(ref ObjectChangeEventStream changes)
        {
            InvalidatePreview();
        }

        private static void DrawInstanceValues(SerializedProperty components, SerializedProperty converters)
        {
            EditorGUILayout.LabelField("Manual GAC values", EditorStyles.boldLabel);
            for (var i = 0; i < components.arraySize; i++)
            {
                var value = components.GetArrayElementAtIndex(i);
                var type = ManagedReferenceUtility.GetType(value.managedReferenceFullTypename);
                var header = EditorGUILayout.GetControlRect();
                ComponentScriptMenu.Handle(header, type);
                value.isExpanded = EditorGUI.Foldout(header, value.isExpanded, type?.Name ?? "Missing GAC", true);
                if (value.isExpanded && value.managedReferenceValue != null)
                {
                    EditorGUI.indentLevel++;
                    GameAssetAuthoringInspectorGUI.DrawFields(value);
                    EditorGUI.indentLevel--;
                }
            }
            EditorGUILayout.LabelField("Converter values", EditorStyles.boldLabel);
            for (var i = 0; i < converters.arraySize; i++)
            {
                var binding = converters.GetArrayElementAtIndex(i);
                var source = binding.FindPropertyRelative("_source");
                var converter = binding.FindPropertyRelative("_converter");
                var type = ManagedReferenceUtility.GetType(converter.managedReferenceFullTypename);
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUILayout.PropertyField(source, new GUIContent("Source"));
                    EditorGUILayout.TextField("Converter", type?.Name ?? "None");
                }
                if (converter.managedReferenceValue != null)
                    GameAssetAuthoringInspectorGUI.DrawFields(converter);
            }
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= InvalidatePreview;
            EditorApplication.projectChanged -= InvalidatePreview;
            ObjectChangeEvents.changesPublished -= OnObjectChanges;
            if (_preview != null)
                DestroyImmediate(_preview);
        }
    }

    [CustomEditor(typeof(PrefabGameAssetIndex))]
    public class PrefabGameAssetIndexInspector : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var index = (PrefabGameAssetIndex)target;
            EditorGUILayout.HelpBox("Generated prefab definitions and instance snapshots. Entries are maintained after prefab or scene save/import and checked before builds.", MessageType.Info);
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.IntField("Definitions", index.Entries.Count);
                foreach (var entry in index.Entries)
                {
                    EditorGUILayout.TextField("Prefab GUID", entry.GUID);
                    EditorGUILayout.ObjectField("Authoring", entry.Authoring, typeof(GameAssetAuthoring), false);
                    EditorGUILayout.TextField("Content hash", entry.ContentHash);
                }
                EditorGUILayout.Space();
                EditorGUILayout.IntField("Generated snapshots", index.Overrides.Count);
                foreach (var entry in index.Overrides)
                {
                    EditorGUILayout.TextField("Record ID", entry.Id);
                    EditorGUILayout.ObjectField("Source authoring", entry.Source, typeof(GameAssetAuthoring), false);
                    EditorGUILayout.IntField("GAC components", entry.Components.Count);
                    EditorGUILayout.TextField("Content hash", entry.ContentHash);
                }
            }
        }
    }
}
