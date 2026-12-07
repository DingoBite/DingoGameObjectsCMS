using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.AssetLibrary
{
    internal class GameAssetContentVariants
    {
        private readonly GameAssetContentRules _rules;
        private readonly GameAssetContentRequest _request;
        private readonly PrefabGameAssetDefinitions _prefabs;
        private readonly Dictionary<string, GameAssetKey> _latest = new(StringComparer.Ordinal);
        public readonly Dictionary<string, IReadOnlyList<GameAssetVariantDecision>> Decisions = new(StringComparer.Ordinal);

        public GameAssetContentVariants(GameAssetContentRules rules, GameAssetContentRequest request, IReadOnlyList<ModPackage> modules, PrefabGameAssetDefinitions prefabs)
        {
            _rules = rules;
            _request = request;
            _prefabs = prefabs;
            var keys = modules.SelectMany(module => module.Assets).Select(entry => entry.Key);
            if (prefabs != null)
                keys = keys.Concat(prefabs.Assets.Select(asset => asset.Key));
            foreach (var key in keys)
            {
                var identity = GameAssetIdentityKey.Normalize(key);
                if (!_latest.TryGetValue(identity, out var latest) || GameAssetVersionUtils.Compare(key.Version, latest.Version) > 0)
                    _latest[identity] = key;
            }
        }

        public bool HasRules => _rules.VariantTargets.Count != 0;

        public JObject Apply(GameAssetKey key, JObject document)
        {
            foreach (var decision in Select(key))
            {
                var overrides = decision.CopyOverrides();
                if (overrides == null)
                    continue;
                try
                {
                    var effective = GameAssetDocumentComposer.ApplyOverrides(key, document, overrides);
                    if (!JToken.DeepEquals(effective[GameAssetDocumentComposer.KEY_PROPERTY], document[GameAssetDocumentComposer.KEY_PROPERTY])
                        || !JToken.DeepEquals(effective[GameAssetDocumentComposer.GUID_PROPERTY], document[GameAssetDocumentComposer.GUID_PROPERTY])
                        || !JToken.DeepEquals(effective[GameAssetDocumentComposer.TYPE_PROPERTY], document[GameAssetDocumentComposer.TYPE_PROPERTY])
                        || !JToken.DeepEquals(effective[GameAssetDocumentComposer.SOURCE_ASSET_KEY_PROPERTY], document[GameAssetDocumentComposer.SOURCE_ASSET_KEY_PROPERTY]))
                        throw new InvalidDataException("A variant may not change definition identity or source.");
                    document = effective;
                }
                catch (Exception exception) when (exception is InvalidDataException or ArgumentException or JsonException)
                {
                    throw new InvalidDataException($"GameAsset '{key}' profile '{_request.Profile}' axis '{decision.Axis}' variant '{decision.SelectedValue}' from '{decision.Source}' failed: {exception.Message}", exception);
                }
            }
            return document;
        }

        public bool AppliesTo(GameAssetKey key) => Select(key).Any(decision => decision.SelectedValue != null);

        public void ValidateTargets(GameAssetLibraryLock library)
        {
            foreach (var key in _rules.VariantTargets)
            {
                if (!library.TryGet(key, out _))
                    throw new InvalidDataException($"Content profile '{_request.Profile}' declares a variant for unresolved GameAsset '{key}'.");
            }
        }

        private IReadOnlyList<GameAssetVariantDecision> Select(GameAssetKey key)
        {
            var exact = GameAssetRequestKey.Normalize(key);
            if (Decisions.TryGetValue(exact, out var selected))
                return selected;
            var aliases = new List<GameAssetKey>();
            if (_latest.TryGetValue(GameAssetIdentityKey.Normalize(key), out var latest) && GameAssetRequestKey.Normalize(latest) == exact)
                aliases.Add(new GameAssetKey(key.Mod, key.Type, key.Key, string.Empty));
            if (_prefabs != null && _prefabs.TryGetReadableRootKey(key, out var readable))
            {
                aliases.Add(readable);
                aliases.Add(new GameAssetKey(readable.Mod, readable.Type, readable.Key, string.Empty));
            }
            selected = _rules.SelectVariants(key, _request, aliases.ToArray());
            Decisions.Add(exact, selected);
            return selected;
        }
    }
}
