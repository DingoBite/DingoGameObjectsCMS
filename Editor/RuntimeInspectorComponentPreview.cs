using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;

namespace DingoGameObjectsCMS.Editor
{
    internal class RuntimeInspectorComponentPreview : ScriptableObject
    {
        [SerializeReference] public GameRuntimeComponent Component;

        internal static RuntimeInspectorComponentPreview Create()
        {
            var preview = CreateInstance<RuntimeInspectorComponentPreview>();
            preview.hideFlags = HideFlags.HideInHierarchy | HideFlags.DontSave;
            return preview;
        }
    }
}
