#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    public class GameAssetUnityResources
    {
        private readonly IDictionary<string, Object> _assets;

        public GameAssetUnityResources(IDictionary<string, Object> assets) => _assets = assets;

        public T Add<T>(string guid, string member) where T : Object
        {
            if (string.IsNullOrEmpty(guid))
                return null;

            var asset = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(guid));
            if (asset is not T typed)
            {
                Debug.LogError($"{member}: GA resource {guid} requires a main {typeof(T).Name} asset.");
                return null;
            }

            _assets[guid] = typed;
            return typed;
        }

        public void Add(Object asset)
        {
            if (asset != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out var guid, out long _) && !string.IsNullOrEmpty(guid))
                _assets[guid] = asset;
        }
    }
}
#endif
