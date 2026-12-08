using System;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    [CustomPropertyDrawer(typeof(GameAssetReference))]
    public class GameAssetReferenceDrawer : PropertyDrawer
    {
        private string[] Types => fieldInfo?.GetCustomAttribute<GameAssetTypesAttribute>()?.Types ?? Array.Empty<string>();

        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            var targets = property.serializedObject.targetObjects;
            var path = property.propertyPath;
            var types = Types;
            var button = new Button(() => Open(targets, path, types)) { name = "ga-picker-button" };
            button.AddToClassList(ObjectField.inputUssClassName);
            button.style.flexDirection = FlexDirection.Row;
            button.style.marginLeft = 0;
            button.style.marginRight = 0;
            button.style.marginTop = 0;
            button.style.marginBottom = 0;
            button.style.paddingRight = 0;
            var value = new Label { style = { flexGrow = 1, unityTextAlign = TextAnchor.MiddleLeft, overflow = Overflow.Hidden, whiteSpace = WhiteSpace.NoWrap, textOverflow = TextOverflow.Ellipsis } };
            var selector = new VisualElement { pickingMode = PickingMode.Ignore };
            selector.AddToClassList(ObjectField.selectorUssClassName);
            button.Add(value);
            button.Add(selector);
            var field = new GameAssetReferenceField(property.displayName, button) { tooltip = property.tooltip };
            field.AddToClassList(ObjectField.ussClassName);

            void Refresh(SerializedObject serialized)
            {
                var fieldProperty = serialized.FindProperty(path);
                if (fieldProperty == null)
                    return;
                var key = Read(fieldProperty, out var mixed);
                value.text = mixed ? "—" : GameAssetEditorCatalog.DisplayName(key);
                button.tooltip = GameAssetEditorCatalog.HasName(key) && !mixed ? key.ToString() : "Select Game Asset";
            }

            Refresh(property.serializedObject);
            field.TrackSerializedObjectValue(property.serializedObject, Refresh);
            return field;
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            label = EditorGUI.BeginProperty(position, label, property);
            var value = EditorGUI.PrefixLabel(position, label);
            var key = Read(property, out var mixed);
            var title = mixed ? "—" : GameAssetEditorCatalog.DisplayName(key);
            var icon = EditorGUIUtility.FindTexture("pick");
            var pick = new Rect(value.xMax - 18, value.y, 18, value.height);
            value.width -= pick.width;
            if (GUI.Button(value, new GUIContent(title, GameAssetEditorCatalog.HasName(key) && !mixed ? key.ToString() : "Select Game Asset"), EditorStyles.objectField) ||
                GUI.Button(pick, new GUIContent(icon == null ? "◉" : "", icon, "Select Game Asset"), EditorStyles.miniButton))
                Open(property.serializedObject.targetObjects, property.propertyPath, Types);
            EditorGUI.EndProperty();
        }

        private static void Open(Object[] targets, string path, string[] types)
        {
            if (targets.Length == 0 || targets.Any(target => target == null))
                return;
            using var serialized = new SerializedObject(targets);
            var property = serialized.FindProperty(path);
            if (property == null)
                return;
            var current = Read(property, out var mixed);
            GameAssetLibraryWindow.SelectFor(mixed ? default : current, types, key => Assign(targets, path, key));
        }

        internal static void Assign(Object[] targets, string path, GameAssetKey key)
        {
            if (targets.Length == 0 || targets.Any(target => target == null))
                return;
            using var serialized = new SerializedObject(targets);
            var property = serialized.FindProperty(path)?.FindPropertyRelative(nameof(GameAssetReference.RequestedKey));
            if (property == null)
                return;
            property.FindPropertyRelative(nameof(GameAssetKey.Mod)).stringValue = key.Mod ?? string.Empty;
            property.FindPropertyRelative(nameof(GameAssetKey.Type)).stringValue = key.Type ?? string.Empty;
            property.FindPropertyRelative(nameof(GameAssetKey.Key)).stringValue = key.Key ?? string.Empty;
            property.FindPropertyRelative(nameof(GameAssetKey.Version)).stringValue = key.Version ?? string.Empty;
            serialized.ApplyModifiedProperties();
        }

        private static GameAssetKey Read(SerializedProperty property, out bool mixed)
        {
            var key = property.FindPropertyRelative(nameof(GameAssetReference.RequestedKey));
            var mod = key.FindPropertyRelative(nameof(GameAssetKey.Mod));
            var type = key.FindPropertyRelative(nameof(GameAssetKey.Type));
            var name = key.FindPropertyRelative(nameof(GameAssetKey.Key));
            var version = key.FindPropertyRelative(nameof(GameAssetKey.Version));
            mixed = mod.hasMultipleDifferentValues || type.hasMultipleDifferentValues || name.hasMultipleDifferentValues || version.hasMultipleDifferentValues;
            return new GameAssetKey { Mod = mod.stringValue, Type = type.stringValue, Key = name.stringValue, Version = version.stringValue };
        }
    }

    internal class GameAssetReferenceField : BaseField<string>
    {
        public GameAssetReferenceField(string label, VisualElement input) : base(label, input)
        {
            AddToClassList(alignedFieldUssClassName);
        }
    }
}
