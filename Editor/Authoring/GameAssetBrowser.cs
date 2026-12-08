using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    internal class GameAssetBrowser : VisualElement
    {
        private readonly bool _picker;
        private readonly HashSet<string> _types;
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
        private readonly IReadOnlyList<GameAssetBrowserEntry> _entries;
        private readonly Dictionary<string, int> _versionCounts;
        private readonly ToolbarSearchField _search;
        private readonly ToolbarMenu _filters;
        private readonly TreeView _tree;
        private readonly Label _empty = new("No matching Game Assets");
        private readonly Texture _folderIcon = EditorGUIUtility.FindTexture("Folder Icon");
        private readonly Texture _prefabIcon = EditorGUIUtility.FindTexture("Prefab Icon");
        private readonly Texture _assetIcon = EditorGUIUtility.FindTexture("ScriptableObject Icon");

        public event Action SelectionChanged;
        public event Action<GameAssetKey> Chosen;

        public GameAssetKey? SelectedKey => _tree.selectedItem is GameAssetBrowserRow row ? row.Key : null;

        public GameAssetBrowser(IReadOnlyList<GameAssetBrowserEntry> entries, IEnumerable<string> types, bool picker, string diagnostics)
        {
            _entries = entries;
            _versionCounts = entries.GroupBy(entry => GameAssetIdentityKey.Normalize(entry.Key)).ToDictionary(group => group.Key, group => group.Count());
            _picker = picker;
            _types = new HashSet<string>(types.Where(type => !string.IsNullOrWhiteSpace(type)).Select(type => type.Trim()), StringComparer.OrdinalIgnoreCase);
            style.flexGrow = 1;
            var toolbar = new Toolbar();
            _search = new ToolbarSearchField { name = "ga-search", style = { flexGrow = 1 } };
            _filters = new ToolbarMenu { name = "ga-type-filters" };
            toolbar.Add(_search);
            toolbar.Add(_filters);
            Add(toolbar);
            if (!string.IsNullOrEmpty(diagnostics))
                Add(new HelpBox(diagnostics, HelpBoxMessageType.Warning));

            _tree = new TreeView { name = "ga-tree", fixedItemHeight = 19, selectionType = SelectionType.Single, style = { flexGrow = 1 } };
            _tree.makeItem = MakeRow;
            _tree.bindItem = BindRow;
            _tree.selectionChanged += _ => SelectionChanged?.Invoke();
            _tree.itemsChosen += _ => Choose();
            Add(_tree);
            _empty.style.marginLeft = 8;
            _empty.style.marginTop = 5;
            Add(_empty);

            _search.RegisterValueChangedCallback(_ => Rebuild());
            _search.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode != KeyCode.DownArrow || _tree.itemsSource.Count == 0)
                    return;
                if (_tree.selectedIndex < 0)
                    _tree.SetSelection(0);
                _tree.Focus();
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            _filters.menu.AppendAction("All Types", _ =>
            {
                _types.Clear();
                Rebuild();
            }, _ => _types.Count == 0 ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            _filters.menu.AppendSeparator();
            foreach (var type in entries.Select(entry => entry.Key.Type).Concat(_types).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(type => type, StringComparer.OrdinalIgnoreCase))
                _filters.menu.AppendAction(type, _ => ToggleType(type), _ => _types.Contains(type) ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            Rebuild();
        }

        public void FocusSearch() => _search.Focus();

        public void Reveal(GameAssetKey key, bool clearFilters)
        {
            var entry = FindEntry(key);
            if (!entry.HasValue)
                return;
            var exact = entry.Value.Key;
            if (clearFilters && !Matches(entry.Value, SearchTerms()))
            {
                _types.Clear();
                _search.SetValueWithoutNotify(string.Empty);
                Rebuild();
            }
            if (Matches(entry.Value, SearchTerms()))
                Select(Id("asset/" + GameAssetRequestKey.Normalize(exact)));
        }

        public void Choose()
        {
            if (SelectedKey is { } key)
                Chosen?.Invoke(key);
            else if (_tree.selectedIndex >= 0)
            {
                var id = _tree.GetIdForIndex(_tree.selectedIndex);
                if (_tree.IsExpanded(id))
                    _tree.CollapseItem(id);
                else
                    _tree.ExpandItem(id);
            }
        }

        private void ToggleType(string type)
        {
            if (!_types.Add(type))
                _types.Remove(type);
            Rebuild();
        }

        private GameAssetBrowserEntry? FindEntry(GameAssetKey requested)
        {
            var normalized = GameAssetRequestKey.Normalize(requested);
            var identity = GameAssetIdentityKey.Normalize(requested);
            GameAssetBrowserEntry? latest = null;
            foreach (var entry in _entries)
            {
                if (GameAssetRequestKey.Normalize(entry.Key) == normalized)
                    return entry;
                if (!string.IsNullOrWhiteSpace(entry.Alias))
                {
                    var alias = new GameAssetKey(entry.Key.Mod, entry.Key.Type, entry.Alias, entry.Key.Version);
                    if (GameAssetRequestKey.Normalize(alias) == normalized)
                        return entry;
                }
                if (string.IsNullOrEmpty(requested.Version) && GameAssetIdentityKey.Normalize(entry.Key) == identity &&
                    (!latest.HasValue || GameAssetVersionUtils.Compare(entry.Key.Version, latest.Value.Key.Version) > 0))
                    latest = entry;
            }
            return latest;
        }

        private string[] SearchTerms() => (_search.value ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

        private bool Matches(GameAssetBrowserEntry entry, string[] terms) =>
            (_types.Count == 0 || _types.Contains(entry.Key.Type)) &&
            terms.All(term => entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || entry.Key.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) || entry.Alias?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);

        private void Rebuild()
        {
            var previouslySelected = SelectedKey;
            var terms = SearchTerms();
            var matching = _entries.Where(entry => Matches(entry, terms)).ToArray();
            var roots = new List<TreeViewItemData<GameAssetBrowserRow>>();
            if (_picker)
                roots.Add(new TreeViewItemData<GameAssetBrowserRow>(Id("none"), new GameAssetBrowserRow("None", default(GameAssetKey))));

            foreach (var module in matching.GroupBy(entry => entry.Key.Mod).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                var types = new List<TreeViewItemData<GameAssetBrowserRow>>();
                foreach (var type in module.GroupBy(entry => entry.Key.Type).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var objects = new List<TreeViewItemData<GameAssetBrowserRow>>();
                    foreach (var group in type.GroupBy(entry => GameAssetIdentityKey.Normalize(entry.Key)).OrderBy(group => group.First().Name, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.Key, StringComparer.Ordinal))
                    {
                        var newest = group.OrderByDescending(entry => entry.Key.Version, Comparer<string>.Create(GameAssetVersionUtils.Compare)).ToArray();
                        if (_versionCounts[group.Key] == 1)
                            objects.Add(AssetRow(newest[0], newest[0].Name));
                        else
                            objects.Add(new TreeViewItemData<GameAssetBrowserRow>(Id("object/" + group.Key), new GameAssetBrowserRow(newest[0].Name), newest.Select(entry => AssetRow(entry, entry.Key.Version)).ToList()));
                    }
                    types.Add(new TreeViewItemData<GameAssetBrowserRow>(Id($"type/{module.Key}/{type.Key}"), new GameAssetBrowserRow(type.Key), objects));
                }
                roots.Add(new TreeViewItemData<GameAssetBrowserRow>(Id("module/" + module.Key), new GameAssetBrowserRow(module.Key), types));
            }

            _filters.text = _types.Count switch { 0 => "All Types", 1 => _types.First(), _ => $"Types ({_types.Count})" };
            _filters.tooltip = _types.Count == 0 ? "Filter by GameAsset type" : string.Join(", ", _types.OrderBy(type => type, StringComparer.Ordinal));
            _empty.style.display = matching.Length == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _tree.SetRootItems(roots);
            _tree.Rebuild();
            _tree.ClearSelection();
            if (terms.Length != 0 || _types.Count != 0)
                _tree.ExpandAll();
            else
                _tree.ExpandRootItems();

            if (previouslySelected.HasValue && GameAssetEditorCatalog.HasName(previouslySelected.Value))
                Reveal(previouslySelected.Value, false);
            else if (_picker && previouslySelected.HasValue)
                Select(Id("none"));
        }

        private TreeViewItemData<GameAssetBrowserRow> AssetRow(GameAssetBrowserEntry entry, string label) =>
            new(Id("asset/" + GameAssetRequestKey.Normalize(entry.Key)), new GameAssetBrowserRow(label, entry.Key));

        private void Select(int id)
        {
            _tree.SetSelectionById(id);
            _tree.ScrollToItemById(id);
        }

        private int Id(string name)
        {
            if (!_ids.TryGetValue(name, out var id))
                _ids.Add(name, id = _ids.Count + 1);
            return id;
        }

        private static VisualElement MakeRow()
        {
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexGrow = 1 } };
            row.Add(new Image { name = "icon", scaleMode = ScaleMode.ScaleToFit, style = { width = 16, height = 16, marginRight = 4 } });
            row.Add(new Label { name = "label", style = { flexShrink = 1, overflow = Overflow.Hidden, textOverflow = TextOverflow.Ellipsis, whiteSpace = WhiteSpace.NoWrap } });
            row.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || !evt.ctrlKey || row.userData is not GameAssetBrowserRow { Key: { } key } || !GameAssetEditorCatalog.HasName(key))
                    return;
                evt.StopImmediatePropagation();
                GameAssetPreviewWindow.Open(key);
            }, TrickleDown.TrickleDown);
            row.AddManipulator(new ContextualMenuManipulator(evt =>
            {
                if (row.userData is not GameAssetBrowserRow { Key: { } key } || !GameAssetEditorCatalog.HasName(key))
                    return;
                evt.menu.AppendAction("Preview", _ => GameAssetPreviewWindow.Open(key));
                var path = GameAssetEditorCatalog.PrefabPath(key);
                if (!string.IsNullOrEmpty(path) && AssetDatabase.LoadAssetAtPath<GameObject>(path) is { } prefab)
                    evt.menu.AppendAction("Find in Project", _ =>
                    {
                        EditorUtility.FocusProjectWindow();
                        EditorGUIUtility.PingObject(prefab);
                    });
                evt.StopPropagation();
            }));
            return row;
        }

        private void BindRow(VisualElement element, int index)
        {
            var row = _tree.GetItemDataForIndex<GameAssetBrowserRow>(index);
            element.userData = row;
            element.Q<Label>("label").text = row.Name;
            element.Q<Image>("icon").image = !row.Key.HasValue ? _folderIcon :
                row.Key.Value.Mod == PrefabGameAssetDefinitions.MOD ? _prefabIcon :
                GameAssetEditorCatalog.HasName(row.Key.Value) ? _assetIcon : null;
            element.tooltip = row.Key.HasValue && GameAssetEditorCatalog.HasName(row.Key.Value) ? row.Key.Value.ToString() : row.Name;
        }
    }

    internal readonly struct GameAssetBrowserRow
    {
        public readonly string Name;
        public readonly GameAssetKey? Key;

        public GameAssetBrowserRow(string name, GameAssetKey? key = null)
        {
            Name = name;
            Key = key;
        }
    }
}
