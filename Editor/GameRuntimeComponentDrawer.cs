#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    [CustomPropertyDrawer(typeof(GameRuntimeComponent), true)]
    public sealed class GameRuntimeComponentDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            label = new GUIContent(GetNiceTypeName(property));

            var line = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
            if (Event.current.type == EventType.ContextClick && property.propertyType == SerializedPropertyType.ManagedReference)
                ComponentScriptMenu.Handle(line, property.managedReferenceValue?.GetType());
            if (!VisibleFields(property).Any())
            {
                EditorGUI.LabelField(line, label);
                return;
            }
            property.isExpanded = EditorGUI.Foldout(line, property.isExpanded, label, true);

            if (!property.isExpanded)
                return;

            EditorGUI.indentLevel++;

            var y = line.yMax + EditorGUIUtility.standardVerticalSpacing;

            using (new EditorGUI.DisabledScope(true))
            {
                foreach (var field in VisibleFields(property))
                {
                    var h = EditorGUI.GetPropertyHeight(field, true);
                    var r = new Rect(position.x, y, position.width, h);
                    EditorGUI.PropertyField(r, field, true);
                    y += h + EditorGUIUtility.standardVerticalSpacing;
                }
            }

            EditorGUI.indentLevel--;
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            var height = EditorGUIUtility.singleLineHeight;

            if (!property.isExpanded)
                return height;

            foreach (var field in VisibleFields(property))
            {
                height += EditorGUI.GetPropertyHeight(field, true) + EditorGUIUtility.standardVerticalSpacing;
            }

            return height;
        }

        private static IEnumerable<SerializedProperty> VisibleFields(SerializedProperty property)
        {
            var type = property.propertyType == SerializedPropertyType.ManagedReference ? property.managedReferenceValue?.GetType() : null;
            return Fields(property).Where(field => InspectorHiddenFields.IsVisible(type, field.name));
        }

        internal static IEnumerable<SerializedProperty> Fields(SerializedProperty property)
        {
            var field = property.Copy();
            var end = field.GetEndProperty();
            if (!field.NextVisible(true))
                yield break;
            do
            {
                if (SerializedProperty.EqualContents(field, end))
                    yield break;
                yield return field.Copy();
            } while (field.NextVisible(false));
        }

        private static string GetNiceTypeName(SerializedProperty property)
        {
            if (property.propertyType != SerializedPropertyType.ManagedReference)
                return property.displayName;

            var full = property.managedReferenceFullTypename;
            if (string.IsNullOrEmpty(full))
                return "None";

            var parts = full.Split(' ');
            if (parts.Length < 2)
                return full;

            var asm = parts[0].Trim('[', ']');
            var typeName = parts[1].Replace('/', '+');

            var t = Type.GetType($"{typeName}, {asm}");

            var shortName = typeName;
            var dot = shortName.LastIndexOf('.');
            if (dot >= 0)
                shortName = shortName[(dot + 1)..];
            if (t == null)
                return ObjectNames.NicifyVariableName(shortName);

            return ObjectNames.NicifyVariableName(t.Name);
        }
    }

    internal static class ComponentScriptMenu
    {
        internal static void Handle(Rect header, Type type)
        {
            var evt = Event.current;
            if (type == null || evt.type != EventType.ContextClick || !header.Contains(evt.mousePosition))
                return;

            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Edit Script"), false, () => OpenSource(type));
            menu.ShowAsContext();
            evt.Use();
        }

        private static void OpenSource(Type type)
        {
            var source = FindSource(type);
            if (source.Script != null)
                AssetDatabase.OpenAsset(source.Script, source.Line);
            else
                EditorUtility.DisplayDialog("Edit Script", $"Source script for {type.Name} could not be located.", "OK");
        }

        internal static (MonoScript Script, int Line) FindSource(Type type)
        {
            var name = type.Name.Split('`')[0];
            var exact = AssetDatabase.FindAssets($"t:MonoScript {name}")
                .Select(guid => AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid)))
                .FirstOrDefault(script => script != null && script.GetClass() == type);
            var declaration = new Regex($@"^[ \t]*(?:(?:public|internal|protected|private|sealed|abstract|static|partial|readonly|ref|unsafe|new)\s+)*(?:class|struct)\s+@?{Regex.Escape(name)}\b", RegexOptions.Multiline);
            if (exact != null)
                return (exact, FindDeclarationLine(exact.text, declaration));

            var assembly = type.Assembly.GetName().Name;
            var candidates = new List<(MonoScript Script, int Line)>();
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
            {
                var path = AssetDatabase.GetAssetPath(script);
                if (Path.GetFileNameWithoutExtension(CompilationPipeline.GetAssemblyNameFromScriptPath(path)) != assembly)
                    continue;
                var line = FindDeclarationLine(script.text, declaration);
                if (line > 0)
                    candidates.Add((script, line));
            }

            if (candidates.Count == 1)
                return candidates[0];
            if (string.IsNullOrEmpty(type.Namespace))
                return default;
            var namespaced = new Regex($@"^\s*namespace\s+{Regex.Escape(type.Namespace)}\s*[;{{]", RegexOptions.Multiline);
            var matches = candidates.Where(candidate => namespaced.IsMatch(candidate.Script.text)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : default;
        }

        private static int FindDeclarationLine(string text, Regex declaration)
        {
            var match = declaration.Match(text);
            if (!match.Success)
                return -1;
            var line = 1;
            for (var index = 0; index < match.Index; index++)
            {
                if (text[index] == '\n')
                    line++;
            }
            return line;
        }
    }
}
#endif