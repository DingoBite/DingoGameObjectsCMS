using DingoGameObjectsCMS.AssetLibrary;
using UnityEditor;

namespace DingoGameObjectsCMS.Editor
{
    public static class GameAssetLibraryManifestEditorLifecycle
    {
        [InitializeOnLoadMethod]
        private static void InstallPlayModeReset()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.ExitingEditMode && state != PlayModeStateChange.ExitingPlayMode)
                return;

            GameAssetLibraryManifest.ClearRuntimeCaches();
        }
    }
}
