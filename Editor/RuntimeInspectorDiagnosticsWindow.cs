using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    internal class RuntimeInspectorDiagnosticsWindow : EditorWindow
    {
        private readonly InspectorHistoryReader _history = new("unity-entity-inspector");
        private JObject _address;
        private string _output;
        private Vector2 _scroll;

        public static void Open(JObject address)
        {
            var window = GetWindow<RuntimeInspectorDiagnosticsWindow>("Runtime Diagnostics");
            if (!JToken.DeepEquals(window._address, address))
            {
                window._history.Dispose();
                window._address = (JObject)address.DeepClone();
                window._scroll = Vector2.zero;
            }
            window.Read("object");
        }

        private void OnEnable() => EditorApplication.playModeStateChanged += OnPlayModeChanged;

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            _history.Dispose();
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode)
                Close();
        }

        private void OnGUI()
        {
            if (_address == null)
            {
                EditorGUILayout.HelpBox("Open Diagnostics from a runtime object's Inspector.", MessageType.Info);
                return;
            }

            EditorGUILayout.LabelField($"Object {_address["objectId"]} · {_address["storeId"]} · {_address["realm"]}", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Copy Address"))
                    EditorGUIUtility.systemCopyBuffer = _address.ToString(Formatting.None);
                if (GUILayout.Button("Object"))
                    Read("object");
                if (GUILayout.Button("Replication"))
                    Read("replication");
                if (GUILayout.Button("Content Lock"))
                    Read("lock");
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("History"))
                    Read("history");
                if (GUILayout.Button("Start History"))
                    Show(_history.Start(_address));
                if (GUILayout.Button("Stop History"))
                    Show(_history.Stop(_address));
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.SelectableLabel(_output ?? string.Empty, EditorStyles.wordWrappedLabel, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private void Read(string operation) => Show(RuntimeInspector.Read(operation, _address));

        private void Show(JObject result)
        {
            _output = result.ToString(Formatting.Indented);
            _scroll = Vector2.zero;
            Repaint();
        }
    }
}
