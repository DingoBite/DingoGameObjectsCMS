using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    public static class PreparedNativePrefabInspection
    {
        public static JObject Describe(PreparedNativePrefabContent content, GameAssetRuntimeEnvironment environment) => Describe(content, environment.PrefabOverridePolicy, environment.LibraryLock);

        public static JObject Describe(PreparedNativePrefabContent content, NativePrefabOverridePolicy policy, GameAssetLibraryLock library)
        {
            var result = new JObject
            {
                ["ok"] = content.Effective != null,
                ["canonicalKey"] = JObject.FromObject(content.SourceKey),
                ["readableGameAssetKey"] = content.ReadableKey.HasValue ? JObject.FromObject(content.ReadableKey.Value) : null,
                ["placementId"] = content.PlacementId,
                ["overrideId"] = content.OverrideId,
                ["hasIndexedOverride"] = content.HasIndexedOverride,
                ["defaultFieldOrigin"] = "Prefab",
                ["effectiveKey"] = content.Effective != null ? JObject.FromObject(content.Effective.Key) : null,
                ["profileFingerprint"] = content.ProfileFingerprint,
                ["policy"] = policy.ToString(),
                ["baseGac"] = Components(content.Source),
                ["effectiveGac"] = Components(content.Effective)
            };
            if (!string.IsNullOrEmpty(content.FallbackReason))
                result["reason"] = content.FallbackReason;
            if (content.Effective != null && library.TryGet(content.Effective.Key, out var entry))
            {
                result["effectiveKey"] = JObject.FromObject(entry.ResolvedKey);
                result["materializedContentHash"] = entry.MaterializedContentHash;
            }
            result["fieldOrigins"] = content.Provenance == null ? new JArray() : new JArray(content.Provenance.Fields.Select(field => new JObject
            {
                ["path"] = field.Path,
                ["origin"] = field.Origin.ToString(),
                ["modDocument"] = field.Origin == NativePrefabFieldOrigin.Mod ? JObject.FromObject(field.ModDocument) : null,
                ["value"] = field.AuthoredValueJson == null ? null : JToken.Parse(field.AuthoredValueJson),
                ["applied"] = field.Applied,
                ["conflictingPaths"] = new JArray(field.ConflictingPaths)
            }));
            return result;
        }

        private static JToken Components(GameAsset asset) =>
            asset != null ? JObject.Parse(asset.ToJson(false))["Components"] ?? new JArray() : JValue.CreateNull();
    }
}
