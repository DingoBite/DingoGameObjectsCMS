using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Editor.Authoring
{
    public static class PrefabGameAssetSparseOverrides
    {
        public static void Collect(JObject original, JObject effective, GameAssetOverrides overrides)
        {
            if (JToken.DeepEquals(original, effective))
                return;

            if (!CanCompareMembers(original, effective))
            {
                (overrides.OverrideComponents ??= new List<JObject>()).Add((JObject)effective.DeepClone());
                return;
            }

            var component = effective.Value<string>(GameAssetDocumentComposer.TYPE_PROPERTY);
            CollectMembers(original, effective, "/" + EncodeSegment(component), overrides);
        }

        private static void CollectMembers(JObject original, JObject effective, string parent, GameAssetOverrides overrides)
        {
            foreach (var name in original.Properties().Select(property => property.Name).Union(effective.Properties().Select(property => property.Name), StringComparer.Ordinal))
            {
                var before = original[name];
                var after = effective[name];
                if (JToken.DeepEquals(before, after))
                    continue;

                var path = parent + "/" + EncodeSegment(name);
                if (after == null)
                    (overrides.RemovedFields ??= new List<string>()).Add(path);
                else if (before is JObject oldObject && after is JObject newObject && CanCompareMembers(oldObject, newObject))
                    CollectMembers(oldObject, newObject, path, overrides);
                else
                    (overrides.OverrideFields ??= new Dictionary<string, JToken>(StringComparer.Ordinal)).Add(path, after.DeepClone());
            }
        }

        private static bool CanCompareMembers(JObject original, JObject effective) =>
            JToken.DeepEquals(original[GameAssetDocumentComposer.TYPE_PROPERTY], effective[GameAssetDocumentComposer.TYPE_PROPERTY])
            && !IsUnityAssetIdentity(original) && !IsUnityAssetIdentity(effective)
            && PathsAreAddressable(original) && PathsAreAddressable(effective);

        private static bool PathsAreAddressable(JObject value) =>
            value.Property(GameAssetDocumentComposer.PARENT_SEGMENT) == null
            && value.Property("$ref") == null && value.Property("$id") == null && value.Property("$values") == null;

        private static bool IsUnityAssetIdentity(JObject value) =>
            value.Count == 2 && value.Property(PrefabGameAssetUnityIdentityJsonConverter.ASSET_GUID_PROPERTY) != null
            && value.Property(PrefabGameAssetUnityIdentityJsonConverter.FILE_ID_PROPERTY) != null;

        private static string EncodeSegment(string name) => name.Replace("~", "~0").Replace("/", "~1");
    }
}
