using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeInspectorObjectSelection : ScriptableObject
    {
        public JObject Address { get; internal set; }
        internal RuntimeInspectorFolder Folder { get; set; }
    }

    internal class RuntimeInspectorFolder
    {
        private readonly uint _generation;
        private readonly uint _epoch;

        public RuntimeSessionLife Life { get; }
        public RuntimeStore Store { get; }
        public bool IsCurrent => Life.IsCurrent && (Store == null || !Store.Retired && Store.StoreGeneration == _generation && Store.Epoch == _epoch);

        public RuntimeInspectorFolder(RuntimeSessionLife life, RuntimeStore store)
        {
            Life = life;
            Store = store;
            _generation = store?.StoreGeneration ?? 0;
            _epoch = store?.Epoch ?? 0;
        }
    }

    [CustomEditor(typeof(RuntimeInspectorObjectSelection))]
    public class RuntimeInspectorObjectSelectionEditor : UnityEditor.Editor
    {
        private readonly EntityInspectorGUI _gui = new();
        private RuntimeInspectorFolder _folder;
        private (string Title, int Objects, string Components)[] _stores;
        private double _refreshAfter;

        public override void OnInspectorGUI()
        {
            var selection = (RuntimeInspectorObjectSelection)target;
            if (selection.Address is JObject address)
                _gui.DrawRuntime(address);
            else if (selection.Folder is { IsCurrent: true } folder)
                DrawFolder(folder);
            else
                EditorGUILayout.HelpBox("The RuntimeStore selection has expired.", MessageType.Info);
        }

        private void DrawFolder(RuntimeInspectorFolder folder)
        {
            var now = EditorApplication.timeSinceStartup;
            if (_folder != folder || Event.current.type == EventType.Layout && now >= _refreshAfter)
            {
                _folder = folder;
                var stores = folder.Life.Context.Stores;
                var selected = folder.Store == null
                    ? stores.ServerStores.V.Values.Concat(stores.ClientStores.V.Values)
                    : new[] { folder.Store };
                _stores = selected.Where(store => !store.Retired).Select(store => Summarize(store, folder.Store == null)).ToArray();
                _refreshAfter = now + .75;
            }

            if (folder.Store == null)
            {
                EditorGUILayout.LabelField("Role", folder.Life.Context.Role.ToString());
                EditorGUILayout.LabelField("Stores", _stores.Length.ToString());
            }

            foreach (var store in _stores)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField(store.Title, EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Objects", store.Objects.ToString());
                EditorGUILayout.LabelField(store.Components, EditorStyles.wordWrappedLabel);
            }
        }

        private static (string Title, int Objects, string Components) Summarize(RuntimeStore store, bool compact)
        {
            var count = 0;
            var components = new Dictionary<Type, int>();
            foreach (var entry in store.Entries)
            {
                if (entry.Key == RuntimeStore.STORE_ROOT_OBJECT_ID)
                    continue;
                count++;
                foreach (var component in entry.Value.Components)
                {
                    if (component == null)
                        continue;
                    var type = component.GetType();
                    components.TryGetValue(type, out var current);
                    components[type] = current + 1;
                }
            }

            var title = $"{store.InspectionName ?? store.Id.ToString()} · {store.Realm}";
            if (components.Count == 0)
                return (title, count, "No runtime components.");
            var names = components.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .Select(pair => $"{ObjectNames.NicifyVariableName(pair.Key.Name.Replace("_GRC", ""))} ({pair.Value})");
            return (title, count, compact && components.Count > 3
                ? $"{string.Join(", ", names.Take(3))}, +{components.Count - 3} more"
                : string.Join(compact ? ", " : "\n", names));
        }

        public override bool RequiresConstantRepaint() => true;
    }
}
