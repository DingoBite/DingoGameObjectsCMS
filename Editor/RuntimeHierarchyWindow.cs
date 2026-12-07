using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json.Linq;
using Unity.Hierarchy;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using NativeHierarchy = Unity.Hierarchy.Hierarchy;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeHierarchyWindow : EditorWindow
    {
        private static readonly Dictionary<GameAssetKey, string> ASSET_NAMES = new();
        private const double DISCOVERY_INTERVAL = 0.25;
        private const double HIERARCHY_UPDATE_MILLISECONDS = 2;

        private const string RUNTIME_ICON = "cms-runtime-icon";
        private readonly HashSet<HierarchyViewItem> _visibleObjectRows = new();
        private readonly Dictionary<RuntimeSessionLife, HierarchyNode> _sessions = new();
        private readonly List<StoreBranch> _stores = new();
        private readonly Dictionary<HierarchyNode, (StoreBranch Branch, long Id, Hash128 Guid)> _targets = new();
        private NativeHierarchy _hierarchy;
        private HierarchyView _view;
        private Label _status;
        private Texture2D _sceneIcon;
        private double _discoverAfter;
        private bool _syncingSelection;
        private bool _selectionPending;
        [SerializeField] private bool _technicalNames;

        [MenuItem("Dingo CMS/Runtime Hierarchy")]
        public static void Open() => GetWindow<RuntimeHierarchyWindow>("Runtime Hierarchy");

        public void CreateGUI()
        {
            Release();
            rootVisualElement.Clear();
            _hierarchy = new NativeHierarchy();
            _view = new HierarchyView { style = { flexGrow = 1 } };
            _view.SetSourceHierarchy(_hierarchy, HierarchyNodeFlags.None);
            _view.FlagsChanged += OnHierarchySelection;
            _view.BindViewItem += BindRow;
            _view.UnbindViewItem += UnbindRow;
            _sceneIcon = EditorGUIUtility.IconContent("GameObject Icon").image as Texture2D;
            _view.RegisterCallback<DragUpdatedEvent>(evt => evt.StopImmediatePropagation(), TrickleDown.TrickleDown);
            _view.RegisterCallback<DragPerformEvent>(evt => evt.StopImmediatePropagation(), TrickleDown.TrickleDown);
            _view.RegisterCallback<ClickEvent>(OnTreeClick, TrickleDown.TrickleDown);
            _view.RegisterCallback<KeyDownEvent>(OnTreeKeyDown, TrickleDown.TrickleDown);
            LoadHierarchyStyle("HierarchyWindow.uss");
            LoadHierarchyStyle(EditorGUIUtility.isProSkin ? "HierarchyWindow_dark.uss" : "HierarchyWindow_light.uss");
            var toolbar = new Toolbar();
            var search = new ToolbarSearchField { style = { flexGrow = 1 } };
            search.RegisterValueChangedCallback(change => _view.Filter = change.newValue);
            var technicalNames = new ToolbarToggle { text = "Technical Names", tooltip = "Show full GameAsset keys and RuntimeStore object IDs." };
            technicalNames.SetValueWithoutNotify(_technicalNames);
            technicalNames.RegisterValueChangedCallback(change => SetTechnicalNames(change.newValue));
            toolbar.Add(search);
            toolbar.Add(technicalNames);
            rootVisualElement.Add(toolbar);
            _status = new Label();
            rootVisualElement.Add(_status);
            rootVisualElement.Add(_view);
            Selection.selectionChanged += RequestSelectionSync;
            RuntimeInspectorSelection.PreferredMatchChanged += RequestSelectionSync;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.update += Tick;
            _discoverAfter = 0;
            Tick();
        }

        private void LoadHierarchyStyle(string file)
        {
            if (EditorGUIUtility.Load($"StyleSheets/HierarchyWindow/{file}") is StyleSheet style)
                _view.styleSheets.Add(style);
        }

        private void OnTreeClick(ClickEvent evt)
        {
            if (evt.button != 0 || evt.target is not VisualElement element || element is Scroller || element.GetFirstAncestorOfType<Scroller>() != null)
                return;
            var item = element as HierarchyViewItem ?? element.GetFirstAncestorOfType<HierarchyViewItem>();
            if (item?.Toggle.worldBound.Contains(evt.position) == true)
                return;
            if (item == null)
            {
                _view.DeselectAll();
                SelectFolder(null);
            }
            else if ((evt.ctrlKey || evt.commandKey) && !_view.IsSelected(item.Node))
                SelectFolder(null);
            else if (!TrySelectObject(item.Node))
                SelectFolder(item.Node);
            if (item != null && item.Name.parent.worldBound.Contains(evt.position))
                evt.StopImmediatePropagation();
        }

        private void OnTreeKeyDown(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.Escape)
                return;
            _view.DeselectAll();
            SelectFolder(null);
            evt.StopPropagation();
        }

        private void BindRow(HierarchyView view, HierarchyViewItem item)
        {
            if (!_targets.ContainsKey(item.Node))
                return;
            _visibleObjectRows.Add(item);
            UpdateRowIcon(item);
        }

        private void UnbindRow(HierarchyView view, HierarchyViewItem item)
        {
            if (!_visibleObjectRows.Remove(item))
                return;
            item.Icon.style.display = StyleKeyword.Null;
            item.Icon.style.backgroundImage = StyleKeyword.Null;
            item.Icon.tooltip = null;
            item.Icon.Q<Label>(RUNTIME_ICON)?.RemoveFromHierarchy();
        }

        private void UpdateRowIcon(HierarchyViewItem item)
        {
            if (!_targets.TryGetValue(item.Node, out var row))
                return;
            var placements = row.Branch.Life.FindPlacements()?.Find(row.Branch.Store, row.Id);
            var hasSceneObject = placements?.Any(binding => RuntimeInspectorSelection.InspectorObject(binding) is { } sceneObject && sceneObject.scene.IsValid()) == true;
            var runtime = item.Icon.Q<Label>(RUNTIME_ICON);
            if (runtime == null)
            {
                runtime = new Label("R") { name = RUNTIME_ICON, pickingMode = PickingMode.Ignore, style = { unityTextAlign = TextAnchor.MiddleCenter, unityFontStyleAndWeight = FontStyle.Bold, flexGrow = 1 } };
                item.Icon.Add(runtime);
            }
            item.Icon.style.display = DisplayStyle.Flex;
            item.Icon.style.backgroundImage = hasSceneObject ? new StyleBackground(_sceneIcon) : new StyleBackground(StyleKeyword.None);
            runtime.style.display = hasSceneObject ? DisplayStyle.None : DisplayStyle.Flex;
            item.Icon.tooltip = hasSceneObject ? "Scene GameObject" : "RuntimeStore object";
        }

        private void OnDisable() => Release();

        private void Release()
        {
            Selection.selectionChanged -= RequestSelectionSync;
            RuntimeInspectorSelection.PreferredMatchChanged -= RequestSelectionSync;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.update -= Tick;
            ClearTree();
            if (_view != null)
            {
                _view.FlagsChanged -= OnHierarchySelection;
                _view.Dispose();
                _view.BindViewItem -= BindRow;
                _view.UnbindViewItem -= UnbindRow;
                _visibleObjectRows.Clear();
                _view = null;
            }
            _hierarchy?.Dispose();
            _hierarchy = null;
        }

        private void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state is PlayModeStateChange.ExitingPlayMode or PlayModeStateChange.EnteredEditMode)
                ClearTree();
            _discoverAfter = 0;
        }

        private void ClearTree()
        {
            foreach (var branch in _stores)
            {
                branch.Dispose();
            }
            _stores.Clear();
            _targets.Clear();
            _sessions.Clear();
            _hierarchy?.Clear();
            _selectionPending = false;
        }

        private void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now >= _discoverAfter)
            {
                _discoverAfter = now + DISCOVERY_INTERVAL;
                if (EditorApplication.isPlaying)
                {
                    RefreshStores();
                    foreach (var item in _visibleObjectRows)
                    {
                        UpdateRowIcon(item);
                    }
                }
                _status.text = EditorApplication.isPlaying ? _sessions.Count == 0 ? "Waiting for a RuntimeStore session." : string.Empty : "Enter Play Mode to browse RuntimeStore.";
                _status.style.display = _status.text.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            }

            var updating = UpdateTree();
            if (_selectionPending && !updating)
            {
                _selectionPending = false;
                FollowUnitySelection();
            }
        }

        private bool UpdateTree()
        {
            if (!_view.UpdateNeeded && !_view.Updating)
                return false;
            _syncingSelection = true;
            try
            {
                return _view.UpdateIncrementalTimed(HIERARCHY_UPDATE_MILLISECONDS);
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private void RefreshStores()
        {
            for (var i = _stores.Count - 1; i >= 0; i--)
            {
                if (_stores[i].IsCurrent)
                    continue;
                _stores[i].Dispose();
                _stores.RemoveAt(i);
            }
            foreach (var info in RuntimeSessionDirectory.Capture())
            {
                if (!RuntimeSessionDirectory.TryFind(info.SessionId, out var session) || session.CurrentLife?.IsCurrent != true)
                    continue;
                var life = session.CurrentLife;
                if (!_sessions.TryGetValue(life, out var group))
                {
                    group = _hierarchy.Add(_hierarchy.Root);
                    _hierarchy.SetName(group, $"{info.Label} · {info.Role} · {info.SessionId}/{life.LifeGeneration}");
                    _sessions.Add(life, group);
                }
                foreach (var store in session.Stores.ServerStores.V.Values.Concat(session.Stores.ClientStores.V.Values))
                {
                    if (store.Retired || _stores.Any(branch => ReferenceEquals(branch.Life, life) && ReferenceEquals(branch.Store, store)))
                        continue;
                    _stores.Add(new StoreBranch(this, life, store, group));
                    _selectionPending = true;
                }
            }

            foreach (var life in _sessions.Keys.Where(life => !life.IsCurrent).ToArray())
            {
                _hierarchy.Remove(_sessions[life]);
                _sessions.Remove(life);
            }
        }

        private void RequestSelectionSync()
        {
            if (!_syncingSelection)
                _selectionPending = true;
        }

        private void OnHierarchySelection(HierarchyView view, HierarchyNodeFlags flags)
        {
            if (_syncingSelection || (flags & HierarchyNodeFlags.Selected) == 0)
                return;
            HierarchyNode? folder = null;
            foreach (var node in view.ViewModel.EnumerateNodesWithFlags(HierarchyNodeFlags.Selected))
            {
                if (TrySelectObject(node))
                    return;
                folder ??= node;
            }
            if (folder != null)
                SelectFolder(folder);
            else
                RequestSelectionSync();
        }

        private bool TrySelectObject(HierarchyNode node)
        {
            if (_syncingSelection || !_targets.TryGetValue(node, out var row) || !row.Branch.IsCurrent ||
                !row.Branch.Store.TryTakeRO(row.Id, out var target) || target.GUID != row.Guid)
                return false;
            _syncingSelection = true;
            try
            {
                RuntimeInspectorSelection.Select(row.Branch.Life, row.Branch.Store, target);
            }
            finally
            {
                _syncingSelection = false;
            }
            return true;
        }

        private void SelectFolder(HierarchyNode? node)
        {
            if (_syncingSelection)
                return;
            _syncingSelection = true;
            try
            {
                var branch = _stores.Find(candidate => candidate.Root == node && candidate.IsCurrent);
                if (branch != null)
                {
                    RuntimeInspectorSelection.SelectFolder(branch.Life, branch.Store);
                    return;
                }
                foreach (var pair in _sessions)
                {
                    if (pair.Value != node || !pair.Key.IsCurrent)
                        continue;
                    RuntimeInspectorSelection.SelectFolder(pair.Key);
                    return;
                }
                RuntimeInspectorSelection.ClearRuntimeSelection();
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private void FollowUnitySelection()
        {
            var view = Selection.activeGameObject;
            var match = RuntimeInspectorSelection.PreferredMatch(view);
            if (match == null && view != null)
            {
                var matches = RuntimeInspectorSelection.SceneMatches(view);
                var candidates = matches.OfType<JObject>().Where(item => item["address"] is JObject).Take(2).ToArray();
                if (candidates.Length == 1)
                    match = candidates[0];
            }
            var selection = Selection.activeObject as RuntimeInspectorObjectSelection;
            var address = (match?["address"] as JObject) ?? selection?.Address;
            _syncingSelection = true;
            try
            {
                if (address != null)
                {
                    foreach (var branch in _stores)
                    {
                        if (!branch.TryGetNode(address, out var node))
                            continue;
                        FollowNode(node);
                        return;
                    }
                }
                if (selection?.Folder is { IsCurrent: true } folder)
                {
                    if (folder.Store == null && _sessions.TryGetValue(folder.Life, out var sessionNode))
                    {
                        FollowNode(sessionNode);
                        return;
                    }
                    var branch = _stores.Find(candidate => candidate.Life == folder.Life && candidate.Store == folder.Store && candidate.IsCurrent);
                    if (branch != null)
                    {
                        FollowNode(branch.Root);
                        return;
                    }
                }
                _view.DeselectAll();
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private void FollowNode(HierarchyNode node)
        {
            if (_view.IsSelected(node))
                return;
            _view.SetSelection(node);
            _view.Frame(node);
        }

        private void SetTechnicalNames(bool enabled)
        {
            _technicalNames = enabled;
            foreach (var branch in _stores)
            {
                branch.RefreshNames();
            }
        }

        public static void RegisterAssetDisplayName(GameAssetKey key, string displayName) => ASSET_NAMES[key] = displayName;

        internal static string ObjectName(RuntimeStore store, GameRuntimeObject value, bool technical)
        {
            var key = value.Key;
            var hasKey = !string.IsNullOrWhiteSpace(key.Key) && key.Key != GameAssetKey.NONE;
            if (technical && hasKey)
                return $"{key} · {value.InstanceId}";

            string name;
            if (value.InstanceId == RuntimeStore.STORE_ROOT_OBJECT_ID)
                name = "Store Root";
            else
                name = PrefabName(value.SourceAssetKey) ?? PrefabName(key) ?? ASSET_NAMES.GetValueOrDefault(key) ?? store.InspectionName ?? (hasKey && !IsNativePrefab(key) ? key.Key : "Runtime Object");

            return technical ? $"{name} · {value.InstanceId}" : name;
        }

        private static bool IsNativePrefab(GameAssetKey key) => key.Mod == PrefabGameAssetDefinitions.MOD && key.Type == PrefabGameAssetDefinitions.TYPE;

        private static string PrefabName(GameAssetKey key)
        {
            if (!IsNativePrefab(key) || string.IsNullOrEmpty(key.Key))
                return null;
            var guid = key.Key.Split(GameAssetDerivedIdentity.KEY_SUFFIX_SEPARATOR, 2)[0];
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(path) : null;
        }

        private class StoreBranch : IDisposable
        {
            private readonly RuntimeHierarchyWindow _window;
            private readonly HierarchyNode _root;
            private readonly Dictionary<long, (HierarchyNode Node, Hash128 Guid)> _nodes = new();
            private readonly HashSet<long> _changed = new();
            private readonly IDisposable _observer;
            private readonly uint _generation;
            private readonly uint _epoch;
            private readonly string _name;
            private readonly string _realm;
            private bool _seeded;
            public HierarchyNode Root => _root;

            public RuntimeSessionLife Life { get; }
            public RuntimeStore Store { get; }
            public bool IsCurrent => Life.IsCurrent && !Store.Retired && Store.StoreGeneration == _generation && Store.Epoch == _epoch;

            public StoreBranch(RuntimeHierarchyWindow window, RuntimeSessionLife life, RuntimeStore store, HierarchyNode parent)
            {
                _window = window;
                Life = life;
                Store = store;
                _generation = store.StoreGeneration;
                _epoch = store.Epoch;
                _name = store.Id.ToString();
                _realm = store.Realm.ToString();
                _root = window._hierarchy.Add(parent);
                window._hierarchy.SetName(_root, $"{_name} · {_realm}");
                _observer = store.ObserveCollectionChanges(OnPublication);
                if (!store.HasUnpublishedChanges)
                    Seed();
            }

            public bool TryGetNode(JObject address, out HierarchyNode node)
            {
                node = default;
                if (!IsCurrent || Life.Context.SessionId != address.Value<ulong>("sessionId") ||
                    Life.Context.InspectionSessionId != address.Value<string>("inspectionSessionId") ||
                    Life.LifeGeneration != address.Value<ulong>("lifeGeneration") ||
                    _name != address.Value<string>("storeId") || _realm != address.Value<string>("realm") ||
                    _generation != address.Value<uint>("storeGeneration") || _epoch != address.Value<uint>("epoch") ||
                    !_nodes.TryGetValue(address.Value<long>("objectId"), out var row) || row.Guid.ToString() != address.Value<string>("objectGuid"))
                    return false;
                node = row.Node;
                return true;
            }

            public void Dispose()
            {
                _observer.Dispose();
                foreach (var row in _nodes.Values)
                {
                    _window._targets.Remove(row.Node);
                }
                _window._hierarchy.Remove(_root);
            }

            private void Seed()
            {
                _seeded = true;
                foreach (var entry in Store.Entries)
                {
                    AddNode(entry.Value);
                }
                foreach (var id in _nodes.Keys)
                {
                    Reparent(id);
                }
                _window._selectionPending = true;
            }

            private void AddNode(GameRuntimeObject value)
            {
                var node = _window._hierarchy.Add(_root);
                _window._hierarchy.SetName(node, ObjectName(Store, value, _window._technicalNames));
                _nodes.Add(value.InstanceId, (node, value.GUID));
                _window._targets.Add(node, (this, value.InstanceId, value.GUID));
            }

            public void RefreshNames()
            {
                if (!IsCurrent)
                    return;
                foreach (var pair in _nodes)
                {
                    if (Store.TryTakeRO(pair.Key, out var value) && value.GUID == pair.Value.Guid)
                        _window._hierarchy.SetName(pair.Value.Node, ObjectName(Store, value, _window._technicalNames));
                }
            }

            private void RemoveNode(long id)
            {
                if (!_nodes.Remove(id, out var row))
                    return;
                _window._targets.Remove(row.Node);
                if (_window._hierarchy.Exists(row.Node))
                    _window._hierarchy.Remove(row.Node);
            }

            private void Reparent(long id)
            {
                if (_nodes.TryGetValue(id, out var row) && Store.TryTakeParentRO(id, out var parent) && _nodes.TryGetValue(parent.InstanceId, out var known))
                    _window._hierarchy.SetParent(row.Node, known.Node);
            }

            private void OnPublication(RuntimeStoreCollectionPublication publication)
            {
                if (!IsCurrent)
                    return;
                if (!_seeded)
                {
                    Seed();
                    return;
                }
                if ((publication.Publication.Kinds & RuntimeStoreDirtyKinds.Structure) == 0)
                    return;

                _changed.Clear();
                foreach (var change in publication.Changes)
                {
                    if (change.Kind <= RuntimeStoreCollectionChangeKind.Remove)
                        _changed.Add(change.Id);
                }
                foreach (var id in _changed)
                {
                    // Temporarily detach affected nodes so reversing a parent relation cannot create a cycle.
                    if (_nodes.TryGetValue(id, out var old))
                        _window._hierarchy.SetParent(old.Node, _root);
                    if (_nodes.ContainsKey(id) || !Store.TryTakeRO(id, out var current))
                        continue;
                    AddNode(current);
                }
                foreach (var id in _changed)
                {
                    if (Store.TryTakeRO(id, out _))
                        Reparent(id);
                    else
                        RemoveNode(id);
                }
                _window._selectionPending = true;
            }
        }
    }
}
