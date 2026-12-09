using System.Collections.Generic;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public class GameAssetPreviewWindow : EditorWindow
    {
        [SerializeField] private GameAssetKey _key;
        private GameAssetAuthoringInspector _inspector;
        private GameAsset _packagedAsset;
        private bool _refresh = true;
        private string _message;
        private GameAssetBrowserEntry? _source;
        private bool _showSource;
        private GameAssetKey? _effectiveKey;
        private IReadOnlyList<NativePrefabFieldDecision> _fieldOrigins;
        private string _inspectionMessage;

        public GameAssetKey Key => _key;

        internal static void Open(GameAssetKey key)
        {
            foreach (var existing in Resources.FindObjectsOfTypeAll<GameAssetPreviewWindow>())
            {
                if (existing.Key != key)
                    continue;
                existing.UpdateTitle();
                existing.Focus();
                return;
            }

            var window = CreateWindow<GameAssetPreviewWindow>(typeof(GameAssetPreviewWindow));
            window._key = key;
            window.UpdateTitle();
            window.MarkForRefresh();
        }

        public void CreateGUI()
        {
            minSize = new Vector2(280, 180);
            UpdateTitle();
            rootVisualElement.Clear();
            var scroll = new ScrollView { style = { flexGrow = 1 } };
            scroll.Add(new IMGUIContainer(DrawPreview));
            rootVisualElement.Add(scroll);
        }

        private void UpdateTitle()
        {
            if (!GameAssetEditorCatalog.HasName(_key))
                return;
            var name = GameAssetEditorCatalog.DisplayName(_key);
            var isPrefab = _key.Mod == PrefabGameAssetDefinitions.MOD;
            if (!isPrefab && !string.IsNullOrEmpty(_key.Version))
                name = $"{name} · {_key.Version}";
            titleContent = new GUIContent(name, EditorGUIUtility.FindTexture(isPrefab ? "Prefab Icon" : "ScriptableObject Icon"), _key.ToString());
        }

        private void OnEnable()
        {
            _refresh = true;
            EditorApplication.projectChanged += MarkForRefresh;
        }

        private void OnDisable()
        {
            EditorApplication.projectChanged -= MarkForRefresh;
            ReleasePreview();
        }

        private void MarkForRefresh()
        {
            _refresh = true;
            Repaint();
        }

        private void DrawPreview()
        {
            if (_refresh)
                RefreshPreview();
            var wideMode = EditorGUIUtility.wideMode;
            EditorGUIUtility.wideMode = position.width >= 330;
            try
            {
                if (_inspector != null)
                {
                    EditorGUILayout.LabelField("Game Asset Authoring", EditorStyles.boldLabel);
                    _inspector.OnInspectorGUI();
                }
                else if (_packagedAsset != null)
                {
                    EditorGUILayout.LabelField("Authored GAC", EditorStyles.boldLabel);
                    if (_packagedAsset.Components is { Count: > 0 })
                        GameAssetAuthoringInspectorGUI.DrawComponents(_packagedAsset);
                    else
                        EditorGUILayout.LabelField("No authored components.");
                }
                else if (_message != null)
                    EditorGUILayout.HelpBox(_message, MessageType.Warning);

                if (_source is { } source)
                    DrawSource(source);
            }
            finally
            {
                EditorGUIUtility.wideMode = wideMode;
            }
        }

        private void DrawSource(GameAssetBrowserEntry source)
        {
            EditorGUILayout.Space();
            _showSource = EditorGUILayout.Foldout(_showSource, "Source", true);
            if (!_showSource)
                return;

            EditorGUILayout.SelectableLabel(source.Key.ToString(), EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            EditorGUILayout.SelectableLabel(source.SourcePath, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            if (source.Authoring == null)
                return;

            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button("Resolve Native Overrides"))
                    InspectNative(source.Key);
            }
            if (_inspectionMessage != null)
                EditorGUILayout.HelpBox(_inspectionMessage, MessageType.Warning);
            if (_effectiveKey is not { } effective)
                return;

            EditorGUILayout.LabelField("Effective key");
            EditorGUILayout.SelectableLabel(effective.ToString(), EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            if (_fieldOrigins is not { Count: > 0 })
            {
                EditorGUILayout.LabelField("No root overrides in this profile.");
                return;
            }

            foreach (var field in _fieldOrigins)
            {
                var origin = field.Origin == NativePrefabFieldOrigin.Mod ? field.ModDocument.ToString() : field.Origin.ToString();
                if (!field.Applied)
                    origin += " (skipped)";
                EditorGUILayout.LabelField(new GUIContent(field.Path, field.AuthoredValueJson), new GUIContent(origin, origin));
            }
        }

        private void InspectNative(GameAssetKey key)
        {
            _effectiveKey = null;
            _fieldOrigins = null;
            if (!NativeCatalogPreview.TryOpen(out _, out var environment, out _, out _inspectionMessage))
                return;

            using (environment)
            {
                environment.TryReadPreparedNativePrefab(key, null, null, out var content);
                _inspectionMessage = content.FallbackReason;
                if (content.Effective == null)
                    return;

                _effectiveKey = environment.LibraryLock.TryGet(content.Effective.Key, out var entry) ? entry.ResolvedKey : content.Effective.Key;
                _fieldOrigins = content.Provenance?.Fields;
            }
        }

        private void RefreshPreview()
        {
            _refresh = false;
            _message = null;
            _effectiveKey = null;
            _fieldOrigins = null;
            _inspectionMessage = null;
            if (!GameAssetEditorCatalog.HasName(_key))
                return;

            var entries = GameAssetEditorCatalog.Read(out var diagnostics);
            _source = GameAssetEditorCatalog.Resolve(entries, _key);
            if (_source is not { } source)
            {
                ReleasePreview();
                _message = $"No Game Asset source was found for {_key}.";
                if (!string.IsNullOrEmpty(diagnostics))
                    _message += $"\n{diagnostics}";
                return;
            }

            if (source.Authoring != null)
            {
                if (_inspector != null && _inspector.target == source.Authoring)
                    return;
                ReleasePreview();
                _inspector = (GameAssetAuthoringInspector)UnityEditor.Editor.CreateEditor(source.Authoring, typeof(GameAssetAuthoringInspector));
                _inspector.ConfigureForPreview();
                return;
            }

            ReleasePreview();
            _packagedAsset = GameAssetEditorCatalog.ReadDocument(source, out _message);
        }

        private void ReleasePreview()
        {
            if (_inspector != null)
                DestroyImmediate(_inspector);
            if (_packagedAsset != null)
                DestroyImmediate(_packagedAsset);
            _inspector = null;
            _packagedAsset = null;
        }
    }
}
