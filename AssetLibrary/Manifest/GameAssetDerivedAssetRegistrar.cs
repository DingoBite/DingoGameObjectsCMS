using System;
using System.Collections.Generic;
using System.IO;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public static class GameAssetDerivedAssetRegistrar
    {
        public static IReadOnlyList<GameAssetKey> RegisterAuthoredOverrides(
            GameAssetLibraryLock assetLock,
            GameAssetTemplateCache templateCache,
            IReadOnlyList<GameAsset> authoredAssets)
        {
            return RegisterAuthoredOverrides(assetLock, templateCache, authoredAssets, null);
        }

        internal static IReadOnlyList<GameAssetKey> RegisterAuthoredOverrides(
            GameAssetLibraryLock assetLock,
            GameAssetTemplateCache templateCache,
            IReadOnlyList<GameAsset> authoredAssets,
            Func<GameAssetKey, bool> wasSkipped)
        {
            if (assetLock == null)
                throw new ArgumentNullException(nameof(assetLock));
            if (templateCache == null)
                throw new ArgumentNullException(nameof(templateCache));
            if (authoredAssets == null)
                throw new ArgumentNullException(nameof(authoredAssets));

            var schemaHash = templateCache.CodecRegistry.SchemaHash;
            var registered = new List<GameAssetKey>();
            var known = new HashSet<Hash128>();
            var pending = new Queue<GameAsset>(authoredAssets.Count);
            for (var index = 0; index < authoredAssets.Count; index++)
            {
                pending.Enqueue(
                    authoredAssets[index]
                    ?? throw new InvalidOperationException(
                        $"Mounted GameAsset {index} is null and cannot be scanned for authored overrides."));
            }

            while (pending.Count > 0)
            {
                var owner = pending.Dequeue();
                var sites = GameAssetOverrideDiscovery.Collect(owner);
                for (var index = 0; index < sites.Count; index++)
                {
                    var site = sites[index];
                    var baseAsset = ResolveBase(assetLock, site, wasSkipped);
                    if (baseAsset == null)
                        continue;

                    var baseBlueprint = templateCache.ResolveStrict(site.Asset, assetLock);
                    var guid = GameAssetDerivedIdentity.CreateGuid(
                        baseBlueprint.Asset,
                        site.Overrides,
                        schemaHash);
                    if (!known.Add(guid))
                        continue;

                    var key = GameAssetDerivedIdentity.CreateKey(
                        baseBlueprint.Asset,
                        site.Overrides,
                        schemaHash);
                    var derived = Compose(site, baseAsset, key, guid);
                    var blueprint = templateCache.RegisterDerived(
                        baseBlueprint.Asset,
                        site.Overrides,
                        derived);
                    assetLock.Set(key, new GameAssetLibraryLockEntry(
                        key,
                        guid,
                        blueprint.Asset.MaterializedContentHash,
                        derived));
                    registered.Add(key);
                    pending.Enqueue(derived);
                }
            }

            return Array.AsReadOnly(registered.ToArray());
        }

        private static GameAsset ResolveBase(
            GameAssetLibraryLock assetLock,
            in GameAssetOverrideSite site,
            Func<GameAssetKey, bool> wasSkipped)
        {
            if (GameAssetLibraryLockBuilder.TryResolve(
                    site.Asset.RequestedKey,
                    assetLock,
                    out var resolved)
                && resolved is GameAsset gameAsset)
            {
                return gameAsset;
            }

            if (wasSkipped?.Invoke(site.Asset.RequestedKey) == true)
                return null;

            throw new InvalidDataException(
                $"GameAsset '{site.Owner}' overrides '{site.Asset.RequestedKey}' at '{site.Path}', "
                + "which no mounted module resolves to a GameAsset.");
        }

        private static GameAsset Compose(
            in GameAssetOverrideSite site,
            GameAsset baseAsset,
            GameAssetKey key,
            Hash128 guid)
        {
            JObject document;
            try
            {
                document = GameAssetDocumentComposer.ApplyOverrides(
                    baseAsset.Key,
                    JObject.Parse(baseAsset.ToJson()),
                    site.Overrides);
            }
            catch (Exception exception) when (
                exception is InvalidDataException
                || exception is JsonException)
            {
                throw new InvalidDataException(
                    $"GameAsset '{site.Owner}' cannot compose its override of '{baseAsset.Key}' at '{site.Path}'.",
                    exception);
            }

            document[GameAssetDocumentComposer.KEY_PROPERTY] =
                JObject.FromObject(key, GameAssetJson.JsonSerializer);
            document[GameAssetDocumentComposer.GUID_PROPERTY] = guid.ToString();

            document.Remove(GameAssetDocumentComposer.PREFAB_PROPERTY);

            GameAssetScriptableObject composed;
            try
            {
                composed = GameAssetJson.FromJObject(document);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(
                    $"GameAsset '{site.Owner}' composed an invalid asset from its override of "
                    + $"'{baseAsset.Key}' at '{site.Path}'.",
                    exception);
            }

            if (composed is not GameAsset derived)
            {
                throw new InvalidDataException(
                    $"GameAsset '{site.Owner}' composed its override of '{baseAsset.Key}' at '{site.Path}' "
                    + $"into '{composed?.GetType().FullName ?? "null"}', which is not a {nameof(GameAsset)}.");
            }

            derived.name = $"{key.Key}@{key.Version}";
            return derived;
        }
    }
}
