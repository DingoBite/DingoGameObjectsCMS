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
            }
            finally
            {
                EditorGUIUtility.wideMode = wideMode;
            }
        }

        private void RefreshPreview()
        {
            _refresh = false;
            if (!GameAssetEditorCatalog.HasName(_key))
                return;
            var path = GameAssetEditorCatalog.PrefabPath(_key);
            var prefab = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab != null && prefab.TryGetComponent<GameAssetAuthoring>(out var authoring) &&
                PrefabGameAssetDefinitions.TryGetAuthoredReference(authoring, out var reference) && reference.RequestedKey == _key)
            {
                _message = null;
                if (_inspector != null && _inspector.target == authoring)
                    return;
                ReleasePreview();
                _inspector = (GameAssetAuthoringInspector)UnityEditor.Editor.CreateEditor(authoring, typeof(GameAssetAuthoringInspector));
                _inspector.ConfigureForPreview();
                return;
            }

            ReleasePreview();
            if (_key.Mod == PrefabGameAssetDefinitions.MOD)
                _message = $"No prefab authoring definition was found for {_key}.";
            else
                _packagedAsset = GameAssetEditorCatalog.ReadPackagedAsset(_key, out _message);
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
