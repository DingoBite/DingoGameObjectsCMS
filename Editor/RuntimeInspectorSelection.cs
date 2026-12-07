using System;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Editor
{
    [InitializeOnLoad]
    public static class RuntimeInspectorSelection
    {
        // static: 5 — the Editor has one Unity selection shared by its hierarchy windows.
        private static GameObject _preferredView;
        private static JObject _preferredMatch;
        private static RuntimeInspectorObjectSelection _object;

        internal static event Action PreferredMatchChanged;

        static RuntimeInspectorSelection()
        {
            Selection.selectionChanged += ClearUnselectedView;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Clear;
        }

        public static JObject PreferredMatch(GameObject view) => view != null && view == _preferredView ? _preferredMatch : null;

        internal static GameObject InspectorObject(RuntimePlacementBinding binding) => binding?.AuthoringRoot != null ? binding.AuthoringRoot : binding?.View;

        internal static void Select(RuntimeSessionLife life, RuntimeStore store, GameRuntimeObject target)
        {
            var address = RuntimeInspectionResult.Address(life, store, target);
            var placements = life.FindPlacements()?.Find(store, target.InstanceId);
            RuntimePlacementBinding preferred = null;
            var selection = Selection.activeGameObject;
            if (placements != null)
            {
                foreach (var binding in placements)
                {
                    var candidate = InspectorObject(binding);
                    if (candidate == null || !candidate.scene.IsValid())
                        continue;
                    if (selection != null && (candidate == selection || binding.View == selection))
                    {
                        preferred = binding;
                        break;
                    }
                    if (preferred == null || preferred.AuthoringRoot == null && binding.AuthoringRoot != null)
                        preferred = binding;
                }
            }

            if (preferred != null)
            {
                var match = RuntimeInspectionResult.Placement(preferred);
                match["address"] = address;
                var inspector = InspectorObject(preferred);
                SelectView(inspector, match);
                EditorGUIUtility.PingObject(inspector);
                return;
            }

            SelectProxy(RuntimeHierarchyWindow.ObjectName(store, target, technical: false), address, null);
        }

        internal static void SelectFolder(RuntimeSessionLife life, RuntimeStore store = null)
        {
            if (Selection.activeObject == _object && _object != null && _object.Folder is { IsCurrent: true } folder && folder.Life == life && folder.Store == store)
                return;
            var name = store == null ? life.Context.Role.ToString() : store.InspectionName ?? store.Id.ToString();
            SelectProxy(name, null, new RuntimeInspectorFolder(life, store));
        }

        private static void SelectProxy(string name, JObject address, RuntimeInspectorFolder folder)
        {
            if (_object == null)
                _object = ScriptableObject.CreateInstance<RuntimeInspectorObjectSelection>();
            _object.hideFlags = HideFlags.HideInHierarchy | HideFlags.DontSave;
            _object.name = name;
            _object.Address = address;
            _object.Folder = folder;
            if (Selection.activeObject != _object)
                Selection.activeObject = _object;
            else
                ActiveEditorTracker.sharedTracker.ForceRebuild();
        }

        public static void PreferMatch(GameObject view, JObject match)
        {
            _preferredView = view;
            _preferredMatch = match;
            PreferredMatchChanged?.Invoke();
        }

        internal static void SelectView(GameObject view, JObject match)
        {
            PreferMatch(view, match);
            if (Selection.activeGameObject != view)
                Selection.activeGameObject = view;
            else
                ActiveEditorTracker.sharedTracker.ForceRebuild();
        }

        internal static void ClearRuntimeSelection()
        {
            var active = Selection.activeGameObject;
            var clearUnity = (Selection.activeObject != null && Selection.activeObject == _object) ||
                active != null && (active == _preferredView || SceneMatches(active).OfType<JObject>().Any(row => row["address"] is JObject));
            ClearProxyTarget();
            if (clearUnity)
                Selection.activeObject = null;
            if (_preferredMatch != null)
                PreferMatch(null, null);
        }

        internal static JArray SceneMatches(GameObject view) => view.TryGetComponent<GameAssetAuthoring>(out _) ? RuntimeInspector.FindAuthoring(view) : RuntimeInspector.Find(view);

        private static void ClearUnselectedView()
        {
            if (Selection.activeObject != _object)
                ClearProxyTarget();
            if (Selection.activeGameObject != _preferredView && _preferredMatch != null)
                PreferMatch(null, null);
        }

        private static void ClearProxyTarget()
        {
            if (_object == null)
                return;
            _object.Address = null;
            _object.Folder = null;
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode)
                Clear();
        }

        private static void Clear()
        {
            _preferredView = null;
            _preferredMatch = null;
            if (_object == null)
                return;
            if (Selection.activeObject == _object)
                Selection.activeObject = null;
            Object.DestroyImmediate(_object);
            _object = null;
        }
    }
}
