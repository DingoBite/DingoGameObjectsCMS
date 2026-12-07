using System;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    public static class A
    {
        public static bool TryGet(GameAssetKey key, out GameAssetScriptableObject asset)
        {
            if (!HasFullKey(key))
            {
                asset = null;
                return false;
            }

            return GameAssetLibraryManifest.TryResolve(key, out asset);
        }

        public static GameAssetScriptableObject Get(GameAssetKey key)
        {
            if (TryGet(key, out var asset))
                return asset;

            throw new InvalidOperationException($"Cannot resolve asset by full key: {key}");
        }

        private static bool HasFullKey(GameAssetKey key)
        {
            return !string.IsNullOrWhiteSpace(key.Mod)
                   && !string.IsNullOrWhiteSpace(key.Type)
                   && !string.IsNullOrWhiteSpace(key.Key)
                   && !string.IsNullOrWhiteSpace(key.Version);
        }
    }
}
