using System;
using DingoGameObjectsCMS.RuntimeObjects;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public class GameAssetLibraryWindow : EditorWindow
    {
        private GameAssetBrowser _browser;
        private GameAssetKey _current;
        private string[] _defaultTypes = Array.Empty<string>();
        private Action<GameAssetKey> _assign;
        private bool _closeOnFinish;

        [MenuItem("Dingo CMS/GA Library")]
        public static void Open()
        {
            var window = GetWindow<GameAssetLibraryWindow>("GA Library");
            if (window._assign != null)
                window.Browse(window._browser?.SelectedKey ?? window._current);
        }

        internal static void SelectFor(GameAssetKey current, string[] types, Action<GameAssetKey> assign)
        {
            var wasOpen = HasOpenInstances<GameAssetLibraryWindow>();
            var window = GetWindow<GameAssetLibraryWindow>("GA Library");
            window._closeOnFinish |= !wasOpen;
            window._current = current;
            window._defaultTypes = types;
            window._assign = assign;
            window.CreateGUI();
        }

        public void CreateGUI()
        {
            minSize = new Vector2(380, 280);
            rootVisualElement.Clear();
            var entries = GameAssetEditorCatalog.Read(out var diagnostics);
            var picking = _assign != null;
            var content = new VisualElement { style = { flexGrow = 1 } };
            rootVisualElement.Add(content);
            _browser = new GameAssetBrowser(entries, _defaultTypes, picking, diagnostics);
            content.Add(_browser);
            if (picking)
                DrawPickerActions(content);
            else
                DrawAssetKey(content);

            _browser.Reveal(_current, !picking);
            if (picking)
                _browser.schedule.Execute(_browser.FocusSearch);
        }

        private void DrawAssetKey(VisualElement content)
        {
            var details = new Label { style = { marginLeft = 8, marginBottom = 4, overflow = Overflow.Hidden, textOverflow = TextOverflow.Ellipsis, whiteSpace = WhiteSpace.NoWrap } };
            _browser.SelectionChanged += () =>
            {
                var entry = _browser.SelectedEntry;
                details.text = entry?.Key.ToString() ?? string.Empty;
                details.tooltip = entry is { } source ? $"{source.Key}\n{source.SourcePath}" : string.Empty;
            };
            content.Add(details);
        }

        private void DrawPickerActions(VisualElement content)
        {
            var footer = new Toolbar();
            var select = new ToolbarButton(_browser.Choose) { text = "Select" };
            select.SetEnabled(false);
            _browser.SelectionChanged += () => select.SetEnabled(_browser.SelectedKey.HasValue);
            _browser.Chosen += key =>
            {
                _assign(key);
                FinishPicking(key);
            };
            footer.Add(new VisualElement { style = { flexGrow = 1 } });
            footer.Add(select);
            content.Add(footer);
            content.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode != KeyCode.Escape)
                    return;
                evt.StopPropagation();
                FinishPicking(_current);
            }, TrickleDown.TrickleDown);
        }

        private void FinishPicking(GameAssetKey key)
        {
            if (_closeOnFinish)
                Close();
            else
                Browse(key);
        }

        private void Browse(GameAssetKey key)
        {
            _assign = null;
            _current = key;
            _defaultTypes = Array.Empty<string>();
            _closeOnFinish = false;
            CreateGUI();
        }
    }
}
