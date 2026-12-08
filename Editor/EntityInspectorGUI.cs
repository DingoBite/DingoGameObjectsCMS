using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Editor.Authoring;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Editor
{
    public class EntityInspectorGUI
    {
        private static readonly ConditionalWeakTable<UnityEditor.Editor, EntityInspectorGUI> SceneInspectors = new();
        private static RuntimeInspectorComponentPreview _componentPreview;
        private readonly EntityInspectorTarget _target = new();
        private readonly HashSet<Type> _collapsedComponents = new();
        private readonly Dictionary<Type, GameRuntimeComponent> _componentCopies = new();
        private readonly Dictionary<Type, string[]> _runtimeFieldNames = new();
        private const float COMPONENT_SPACING = 6f;
        private (GameRuntimeObject Value, RuntimePatchCodecRegistry Codecs) _snapshot;
        private JObject _address;
        private JObject _placement;
        private JObject _card;
        private JObject[] _matches = Array.Empty<JObject>();
        private bool _showGac = true;
        private bool _showGrc = true;
        private static bool _editGrc;
        private const string SCENE_GIZMOS_KEY = "DingoCMS.Inspector.SceneGizmos";
        public static bool ShowSceneGizmos { get; private set; }
        private const string DIRECT_EDIT_WARNING = "Enable the available GRC actions for the selected runtime object. Actions may affect the running simulation.";
        private string _message;
        private double _refreshAfter;
        private double _matchesRefreshAfter;
        private bool _canStageOverride;

        [InitializeOnLoadMethod]
        private static void RegisterSceneInspector()
        {
            ShowSceneGizmos = SessionState.GetBool(SCENE_GIZMOS_KEY, false);
            UnityEditor.Editor.finishedDefaultHeaderGUI += DrawSceneHeader;
            AssemblyReloadEvents.beforeAssemblyReload += ReleaseInspectorResources;
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingPlayMode)
                    ReleaseInspectorResources();
            };
        }

        private static void ReleaseInspectorResources()
        {
            _editGrc = false;
            if (_componentPreview != null)
                Object.DestroyImmediate(_componentPreview);
            _componentPreview = null;
        }

        private static void DrawSceneHeader(UnityEditor.Editor editor)
        {
            if (editor.targets.Length != 1 || editor.target is not GameObject view || !Application.IsPlaying(view) || view.TryGetComponent<GameAssetAuthoring>(out _))
                return;
            SceneInspectors.GetValue(editor, _ => new EntityInspectorGUI()).DrawForScene(view);
        }

        public void DrawForScene(GameObject view, bool authoringRoot = false)
        {
            if (view == null || !Application.IsPlaying(view))
                return;
            if (Event.current.type == EventType.Layout && EditorApplication.timeSinceStartup >= _matchesRefreshAfter)
            {
                var rows = authoringRoot ? RuntimeInspector.FindAuthoring(view) : RuntimeInspector.Find(view);
                _matches = rows.OfType<JObject>().Where(match => match["address"] is JObject).ToArray();
                _matchesRefreshAfter = EditorApplication.timeSinceStartup + .15;
            }

            var preferred = RuntimeInspectorSelection.PreferredMatch(view);
            var candidates = _matches;
            if (preferred != null && !candidates.Any(match => JToken.DeepEquals(match["placement"], preferred["placement"])))
                candidates = new[] { preferred }.Concat(candidates).ToArray();
            if (candidates.Length == 0)
            {
                if (authoringRoot)
                {
                    DrawAuthoringToolbar(view.GetComponent<GameAssetAuthoring>());
                    EditorGUILayout.HelpBox("No live RuntimeStore binding for this object.", MessageType.Info);
                }
                return;
            }

            var index = Array.FindIndex(candidates, match => JToken.DeepEquals(match["placement"], preferred?["placement"] ?? _placement));
            index = Mathf.Max(0, index);
            if (candidates.Length > 1)
            {
                var labels = candidates.Select(MatchLabel).ToArray();
                EditorGUI.BeginChangeCheck();
                index = EditorGUILayout.Popup("Runtime Binding", index, labels);
                if (EditorGUI.EndChangeCheck())
                    RuntimeInspectorSelection.PreferMatch(view, candidates[index]);
            }
            var selected = candidates[index];
            var placement = selected["placement"] as JObject;
            var inspector = RuntimeInspectorSelection.InspectorObject(RuntimeInspector.ResolvePlacement(placement));
            if (inspector != null && inspector != view)
            {
                if (GUILayout.Button($"Select {inspector.name} Inspector"))
                    RuntimeInspectorSelection.SelectView(inspector, selected);
                return;
            }
            DrawRuntime((JObject)selected["address"], placement);
        }

        private static string MatchLabel(JObject match) =>
            $"{match["role"]} · {match["address"]?["storeId"]} · {match["address"]?["realm"]} · {match["placement"]?["authoredId"]}";

        public void DrawRuntime(JObject address, JObject placement = null)
        {
            if (!JToken.DeepEquals(address, _address) || !JToken.DeepEquals(placement, _placement))
            {
                _address = address;
                _placement = placement;
                _target.SetMatch(address, placement);
                _card = null;
                _message = null;
                _canStageOverride = false;
                _refreshAfter = 0;
            }

            var now = EditorApplication.timeSinceStartup;
            if (_card == null || Event.current.type == EventType.Layout && now >= _refreshAfter)
            {
                _card = _target.RefreshUnityCard(out _snapshot);
                _componentCopies.Clear();
                _refreshAfter = now + .15;
            }

            if (_card.Value<bool?>("ok") != true)
            {
                EditorGUILayout.HelpBox(Label(_card.Value<string>("reason") ?? "Unavailable"), MessageType.Info);
                return;
            }
            if (_message != null)
                EditorGUILayout.HelpBox(_message, MessageType.Info);

            var actions = (_card["actions"] as JArray)?.OfType<JObject>().ToArray() ?? Array.Empty<JObject>();
            var binding = RuntimeInspector.ResolvePlacement(_placement);
            var editable = actions.Any(action => !IsGac(action) && !IsHiddenRuntimeAction(action));
            DrawToolbar(FindSourcePrefab(binding?.Authoring, RuntimeInspectorSelection.InspectorObject(binding)), address, editable);
            var gac = ReadEffectiveAsset(binding);
            var gacActions = actions.Where(IsGac).ToArray();
            var grcActions = actions.Where(action => !IsGac(action) && !IsHiddenRuntimeAction(action)).ToArray();
            DrawEffectiveGac(gac);
            DrawActions(gacActions, "GAC Play Preview");
            if (gac?.Components is { Count: > 0 } || gacActions.Length > 0)
                DrawSectionDivider();

            _showGrc = EditorGUILayout.Foldout(_showGrc, "GRC · Runtime State", true);
            if (_showGrc)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.LabelField("Store", $"{address["storeId"]} · {address["realm"]}");
                    DrawAssetKey("Source GameAsset", _card["sourceKey"]);
                    DrawAssetKey("Effective GameAsset", _card["effectiveKey"]);
                    DrawPlacements();
                    DrawActions(grcActions, null);
                    var first = true;
                    foreach (var component in _snapshot.Value.Components)
                    {
                        DrawComponent(component, grcActions, ref first);
                    }
                }
            }
        }

        private static void DrawSectionDivider()
        {
            EditorGUILayout.Space(COMPONENT_SPACING);
            var line = EditorGUILayout.GetControlRect(false, 1f);
            if (Event.current.type == EventType.Repaint)
                EditorGUI.DrawRect(line, new Color(.5f, .5f, .5f, .4f));
            EditorGUILayout.Space(COMPONENT_SPACING);
        }

        private void DrawEffectiveGac(GameAsset asset)
        {
            if (asset == null || asset.Components is not { Count: > 0 })
                return;
            _showGac = EditorGUILayout.Foldout(_showGac, "GAC · Effective Definition", true);
            if (!_showGac)
                return;
            using var fields = new SerializedObject(asset);
            var components = fields.FindProperty("_components");
            using (new EditorGUI.IndentLevelScope())
            {
                var first = true;
                for (var index = 0; index < asset.Components.Count; index++)
                {
                    var component = asset.Components[index];
                    if (component == null)
                        continue;
                    var property = components.GetArrayElementAtIndex(index);
                    if (!ShowComponent(component.GetType(), "_GAC", GameRuntimeComponentDrawer.Fields(property).Any(), ref first))
                        continue;
                    using (new EditorGUI.IndentLevelScope())
                        GameAssetAuthoringInspectorGUI.DrawFields(property, readOnly: true);
                }
            }
        }

        internal static GameAsset ReadEffectiveAsset(RuntimePlacementBinding binding)
        {
            var store = binding?.Source.Store;
            if (store == null || !store.TryTakeRO(binding.Source.ObjectId, out var value) || !value.Origin.Asset.AssetGuid.isValid)
                return null;
            var content = binding.Scope.Life.Context.Content;
            var library = content.Locks.TryGet(store.Id, store.Realm, out var locked) ? locked : content.LibraryLock;
            return library.TryGet(value.Origin.Asset.ExactKey, out var entry) ? entry.ResolvedAsset as GameAsset : null;
        }

        internal void DrawAuthoringToolbar(GameAssetAuthoring authoring, Action drawActions = null, bool showGizmos = true) => DrawToolbar(FindSourcePrefab(authoring, authoring.gameObject), null, false, drawActions, showGizmos);

        private void DrawToolbar(GameObject prefab, JObject address, bool editable, Action drawActions = null, bool showGizmos = true)
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                using (new EditorGUI.DisabledScope(prefab == null))
                {
                    if (GUILayout.Button(Icon("Prefab Icon", "", "Show source prefab in Project"), EditorStyles.toolbarButton, GUILayout.Width(23f)))
                        EditorGUIUtility.PingObject(prefab);
                }

                using (new EditorGUI.DisabledScope(address == null))
                {
                    var requested = GUILayout.Toggle(address != null && _editGrc, Icon("editicon.sml", "✎", DIRECT_EDIT_WARNING), EditorStyles.toolbarButton, GUILayout.Width(23f));
                    if (address != null && requested != _editGrc)
                    {
                        _editGrc = requested;
                        UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                    }
                }

                var showHidden = InspectorHiddenFields.Show;
                var eye = showHidden
                    ? Icon("scenevis_visible_hover", "Eye", "Hide technical fields.")
                    : Icon("scenevis_hidden_hover", "Eye", "Show hidden technical fields in read-only mode.");
                var requestedVisibility = GUILayout.Toggle(showHidden, eye, EditorStyles.toolbarButton, GUILayout.Width(23f));
                if (requestedVisibility != showHidden)
                {
                    InspectorHiddenFields.Show = requestedVisibility;
                    UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                }

                if (showGizmos)
                {
                    var showSceneGizmos = GUILayout.Toggle(ShowSceneGizmos, Icon("GizmosToggle", "Gizmo", "Show editing handles for the selected entity in Scene View"), EditorStyles.toolbarButton, GUILayout.Width(38f));
                    if (showSceneGizmos != ShowSceneGizmos)
                    {
                        ShowSceneGizmos = showSceneGizmos;
                        SessionState.SetBool(SCENE_GIZMOS_KEY, showSceneGizmos);
                        SceneView.RepaintAll();
                    }
                }

                using (new EditorGUI.DisabledScope(address == null))
                {
                    if (GUILayout.Button(Icon("DebuggerAttached", "Bug", "Open Runtime Diagnostics"), EditorStyles.toolbarButton, GUILayout.Width(23f)))
                        RuntimeInspectorDiagnosticsWindow.Open(address);
                }
                if (address != null && _editGrc)
                {
                    var status = editable ? "Editing GRC" : "No GRC editing actions";
                    GUILayout.Label(new GUIContent(status, DIRECT_EDIT_WARNING), EditorStyles.miniLabel);
                }
                GUILayout.FlexibleSpace();
                drawActions?.Invoke();
            }
        }

        private static GUIContent Icon(string name, string fallback, string tooltip)
        {
            var image = EditorGUIUtility.FindTexture(name);
            return new GUIContent(image == null ? fallback : string.Empty, image, tooltip);
        }

        private static GameObject FindSourcePrefab(GameAssetAuthoring authoring, GameObject view)
        {
            var guid = authoring?.SourceDefinitionGuid;
            if (authoring != null && GameAssetAuthoringEditorUtility.TryGetDefinition(authoring, out var definition, out _, out _))
                return definition.gameObject;
            var prefab = string.IsNullOrEmpty(guid) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(guid));
            return prefab != null || view == null ? prefab : PrefabUtility.GetCorrespondingObjectFromSource(view);
        }

        private void DrawPlacements()
        {
            if (_card["placements"] is not JArray rows)
                return;
            foreach (var row in rows.OfType<JObject>())
            {
                if (row["placement"] is not JObject placement || JToken.DeepEquals(_placement, placement))
                    continue;
                var binding = RuntimeInspector.ResolvePlacement(placement);
                var view = RuntimeInspectorSelection.InspectorObject(binding);
                if (view == null)
                    continue;
                if (GUILayout.Button($"Select {view.name} · {row["role"]}"))
                    _target.SelectPlacement(placement);
            }
        }

        private static void DrawAssetKey(string label, JToken value)
        {
            if (value is JValue key && key.Type == JTokenType.String && !string.IsNullOrEmpty(key.Value<string>()))
                EditorGUILayout.LabelField(label, key.Value<string>());
        }

        private static bool IsGac(JObject action) => Metadata(action).Value<string>("section") == "GAC";

        private static JObject Metadata(JObject action) => action["request"] as JObject ?? action;
        private static string Label(string text) => ObjectNames.NicifyVariableName(text.Replace('-', ' '));

        private bool ShowComponent(Type type, string suffix, bool hasFields, ref bool first)
        {
            if (!first)
                EditorGUILayout.Space(COMPONENT_SPACING);
            first = false;
            var label = ObjectNames.NicifyVariableName(type.Name.Replace(suffix, ""));
            var header = EditorGUILayout.GetControlRect();
            ComponentScriptMenu.Handle(header, type);
            if (!hasFields)
            {
                EditorGUI.LabelField(header, label, EditorStyles.boldLabel);
                return false;
            }
            var expanded = EditorGUI.Foldout(header, !_collapsedComponents.Contains(type), label, true);
            if (expanded)
                _collapsedComponents.Remove(type);
            else
                _collapsedComponents.Add(type);
            return expanded;
        }

        private void DrawComponent(GameRuntimeComponent component, JObject[] actions, ref bool first)
        {
            if (component == null)
                return;
            var type = component.GetType();
            if (!_snapshot.Codecs.TryGet(type, out var codec))
            {
                ShowComponent(type, "_GRC", false, ref first);
                EditorGUILayout.LabelField("Component schema unavailable.", EditorStyles.miniLabel);
                return;
            }

            var headingDrawn = false;
            if (_collapsedComponents.Contains(type) && _runtimeFieldNames.TryGetValue(type, out var names))
            {
                var hasFields = names.Any(name => IsVisibleRuntimeField(actions, type, name));
                if (!ShowComponent(type, "_GRC", hasFields, ref first))
                    return;
                headingDrawn = true;
            }
            if (!_componentCopies.TryGetValue(type, out var copy))
            {
                copy = codec.Clone(component);
                _componentCopies.Add(type, copy);
            }

            if (_componentPreview == null)
                _componentPreview = RuntimeInspectorComponentPreview.Create();
            _componentPreview.Component = copy;
            using var serialized = new SerializedObject(_componentPreview);
            var properties = GameRuntimeComponentDrawer.Fields(serialized.FindProperty(nameof(RuntimeInspectorComponentPreview.Component))).ToArray();
            if (!_runtimeFieldNames.ContainsKey(type))
                _runtimeFieldNames.Add(type, properties.Select(field => field.name).ToArray());
            var fields = properties.Where(field => IsVisibleRuntimeField(actions, type, field.name)).ToArray();
            if (!headingDrawn && !ShowComponent(type, "_GRC", fields.Length != 0, ref first))
                return;

            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(true))
            {
                foreach (var field in fields)
                {
                    EditorGUILayout.PropertyField(field, true);
                }
            }
        }

        private static bool IsVisibleRuntimeField(JObject[] actions, Type type, string name) =>
            InspectorHiddenFields.IsVisible(type, name) &&
                !actions.Any(action => Metadata(action).Value<string>("component") == type.Name && Metadata(action).Value<string>("field") == name);

        private bool IsHiddenRuntimeAction(JObject action)
        {
            var field = Metadata(action);
            var name = field.Value<string>("field");
            if (string.IsNullOrEmpty(name))
                return false;
            var component = field.Value<string>("component");
            return _snapshot.Value.Components.Any(value => value != null && value.GetType().Name == component && InspectorHiddenFields.IsHidden(value.GetType(), name));
        }

        private void DrawActions(JObject[] actions, string heading)
        {
            if (actions.Length == 0)
                return;
            if (heading != null)
                EditorGUILayout.LabelField(heading, EditorStyles.boldLabel);

            foreach (var action in actions)
            {
                if (action["request"] is not JObject request)
                    continue;
                var operation = action.Value<string>("operation");
                var field = Metadata(action);
                var value = field["value"];
                var name = field.Value<string>("label") ?? ObjectNames.NicifyVariableName(operation?.Replace('.', ' ') ?? "Action");
                var reason = request.Value<string>("unavailableReason");
                var permitted = request.Value<bool?>("permitted") != false && reason == null;
                if (IsGac(action) && (_placement == null || !JToken.DeepEquals(request["placement"], _placement)))
                {
                    permitted = false;
                    reason ??= "Select the registered scene placement to edit this value.";
                }
                var canSubmit = permitted && (IsGac(action) || _editGrc);
                using (new EditorGUI.DisabledScope(!canSubmit))
                {
                    if (RuntimeInspectorActionDrawer.TryGet(operation, out var drawer))
                        drawer.Draw(new GUIContent(name), value?.DeepClone(), edited =>
                        {
                            if (canSubmit && (IsGac(action) || _editGrc))
                                Submit(operation, request, edited);
                        });
                    else if (value is JValue scalar && scalar.Type is JTokenType.Boolean or JTokenType.String or JTokenType.Integer or JTokenType.Float)
                    {
                        EditorGUI.BeginChangeCheck();
                        var edited = DrawValue(name, scalar);
                        if (EditorGUI.EndChangeCheck())
                            Submit(operation, request, edited);
                    }
                    else if (GUILayout.Button(name))
                        Submit(operation, request, null);
                }
                if (!permitted && reason != null)
                    EditorGUILayout.LabelField(Label(reason), EditorStyles.miniLabel);
                if (canSubmit && _canStageOverride && request.Value<string>("sceneOverrideProperty") is string path &&
                    request.Value<string>("sceneOverrideSource") is string sourceId && value?.Type == JTokenType.Boolean &&
                    GUILayout.Button(new GUIContent("Apply as Scene Override", "Applies this value to the scene instance when Play Mode ends.")))
                {
                    var source = FindAuthoringSource(sourceId);
                    _message = EntitySceneOverride.TryStage(source, path, value.Value<bool>())
                        ? "Scene override queued for Edit Mode."
                        : "The selected source does not have a saved scene identity.";
                }
            }
        }

        private Component FindAuthoringSource(string sourceId)
        {
            var authoring = RuntimeInspector.ResolvePlacement(_placement)?.Authoring;
            if (authoring == null)
                return null;
            return authoring.Converters.Select(binding => binding.Source).FirstOrDefault(source => source != null && source.GetEntityId().ToString() == sourceId);
        }

        private static JToken DrawValue(string label, JToken value)
        {
            switch (value?.Type)
            {
                case JTokenType.Boolean:
                    return new JValue(EditorGUILayout.Toggle(label, value.Value<bool>()));
                case JTokenType.Integer when long.TryParse(value.ToString(Formatting.None), out var number):
                    return new JValue(EditorGUILayout.LongField(label, number));
                case JTokenType.Float:
                    return new JValue(EditorGUILayout.DelayedDoubleField(label, value.Value<double>()));
                case JTokenType.String:
                    return new JValue(EditorGUILayout.DelayedTextField(label, value.Value<string>()));
                default:
                    EditorGUILayout.LabelField(label, value?.ToString(Formatting.None) ?? "—");
                    return value;
            }
        }

        private void Submit(string operation, JObject captured, JToken value)
        {
            var response = _target.InvokeDisplayedAction(operation, value);
            _message = response.Value<bool?>("ok") == true
                ? (response.Value<string>("delivery") == "submitted" ? "Submitted to authority." : null)
                : Label(response.Value<string>("reason") ?? "Edit rejected");
            if (response.Value<bool?>("ok") == true && captured.Value<string>("sceneOverrideProperty") != null)
                _canStageOverride = true;
            _refreshAfter = 0;
        }
    }
}
