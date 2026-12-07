using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    internal static class InspectorHiddenFields
    {
        private const string SESSION_KEY = "DingoCMS.Inspector.ShowHiddenFields";
        private static bool _show = SessionState.GetBool(SESSION_KEY, false);

        internal static bool Show
        {
            get => _show;
            set
            {
                _show = value;
                SessionState.SetBool(SESSION_KEY, value);
            }
        }

        internal static bool IsHidden(FieldInfo field) => field?.IsDefined(typeof(HiddenAttribute), true) == true;

        internal static bool IsHidden(Type type, string name)
        {
            return IsHidden(FindField(type, name));
        }

        internal static FieldInfo FindField(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var current = type; current != null; current = current.BaseType)
            {
                var field = current.GetField(name, flags);
                if (field != null)
                    return field;
            }
            return null;
        }

        internal static bool IsVisible(Type type, string name) => Show || !IsHidden(type, name);
    }

    [CustomPropertyDrawer(typeof(HiddenAttribute))]
    public class InspectorHiddenFieldDrawer : PropertyDrawer
    {
        public override float GetPropertyHeight(SerializedProperty property, GUIContent label) =>
            InspectorHiddenFields.Show ? EditorGUI.GetPropertyHeight(property, label, true) : -EditorGUIUtility.standardVerticalSpacing;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            if (!InspectorHiddenFields.Show)
                return;
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUI.PropertyField(position, property, label, true);
            }
        }
    }
}
