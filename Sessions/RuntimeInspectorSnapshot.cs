using System;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Sessions
{
    internal static class RuntimeInspectorSnapshot
    {
        public static JObject Sessions()
        {
            var rows = new JArray();
            foreach (var info in RuntimeSessionDirectory.Capture())
            {
                rows.Add(new JObject { ["sessionId"] = info.SessionId, ["inspectionSessionId"] = info.InspectionSessionId, ["label"] = info.Label, ["lifeGeneration"] = info.LifeGeneration, ["role"] = info.Role.ToString(), ["phase"] = info.Phase.ToString() });
            }
            return new JObject { ["ok"] = true, ["rows"] = rows };
        }

        public static JObject Stores(RuntimeSessionLife life)
        {
            var rows = new JArray();
            var stores = life.Context.Stores;
            foreach (var store in stores.ServerStores.V.Values.Concat(stores.ClientStores.V.Values).OrderBy(s => s.Realm).ThenBy(s => s.Id.ToString(), StringComparer.Ordinal))
            {
                var row = RuntimeInspectionResult.Address(life, store);
                row["count"] = store.Entries.Count;
                row["publicationVersion"] = store.DirtyPublishVersion;
                rows.Add(row);
            }
            return new JObject { ["ok"] = true, ["rows"] = rows };
        }

        public static JObject Tree(RuntimeSessionLife life, RuntimeStore store, JObject request)
        {
            var offset = request.Value<int>("offset");
            var limit = request.Value<int?>("limit") ?? 128;
            if (offset < 0 || limit < 1 || limit > 1024 || offset > 0 && request["expectedPublication"] == null)
                return RuntimeInspectionResult.Failure("invalid-page");
            if (request.Value<ulong?>("knownPublication") == store.DirtyPublishVersion)
                return new JObject { ["ok"] = true, ["unchanged"] = true };
            var rows = new JArray();
            foreach (var target in store.All.V.Values.OrderBy(value => value.InstanceId).Skip(offset).Take(limit))
            {
                var row = Identity(life, store, target);
                row["parentId"] = store.TryTakeParentRO(target.InstanceId, out var parent) ? (long?)parent.InstanceId : null;
                rows.Add(row);
            }
            return new JObject { ["ok"] = true, ["rows"] = rows, ["total"] = store.Entries.Count };
        }

        public static JObject Object(RuntimeSessionLife life, RuntimeStore store, GameRuntimeObject target, bool includeComponentFields = true)
        {
            var row = Identity(life, store, target);
            row["ok"] = true;
            row["parentId"] = store.TryTakeParentRO(target.InstanceId, out var parent) ? (long?)parent.InstanceId : null;
            var hasSource = !string.IsNullOrEmpty(target.SourceAssetKey.Key);
            row["sourceKey"] = hasSource ? target.SourceAssetKey.ToString() : null;
            if (!hasSource)
                row["sourceKeyReason"] = "no-source-definition";
            var hasOrigin = target.Origin.Asset.AssetGuid.isValid;
            row["effectiveKey"] = hasOrigin ? target.Origin.Asset.ExactKey.ToString() : null;
            if (!hasOrigin)
                row["effectiveKeyReason"] = "no-materialized-asset";
            if (includeComponentFields)
            {
                var codecs = life.Context.Content.PatchCodecs;
                var serializer = JsonSerializer.Create(GameRuntimeJson.Settings);
                row["components"] = new JArray(target.Components.Select(component => Component(component, codecs, serializer)));
            }
            row["placements"] = life.FindPlacements() == null ? new JArray() : new JArray(life.FindPlacements().Find(store, target.InstanceId).Select(RuntimeInspectionResult.Placement));
            if (!row["placements"].HasValues)
                row["placementReason"] = "no-registered-placement";
            row["actions"] = life.FindInspection()?.Actions(store, target, (JObject)row["address"]) ?? new JArray();
            return row;
        }

        private static JObject Identity(RuntimeSessionLife life, RuntimeStore store, GameRuntimeObject target) =>
            new() { ["id"] = target.InstanceId, ["guid"] = target.GUID.ToString(), ["key"] = target.Key.ToString(), ["address"] = RuntimeInspectionResult.Address(life, store, target) };

        private static JObject Component(GameRuntimeComponent component, RuntimePatchCodecRegistry codecs, JsonSerializer serializer)
        {
            var result = new JObject { ["type"] = component?.GetType().Name };
            if (component == null || codecs == null || !codecs.TryGet(component.GetType(), out var codec) || codec.FieldSchema == null)
            {
                result["reason"] = "field-schema-unavailable";
                return result;
            }
            result["typeId"] = codec.ComponentTypeId;
            var fields = new JArray();
            foreach (var id in codec.FieldSchema.RootFieldIds)
            {
                var field = new JObject { ["id"] = id };
                if (codec.TryGetFieldInfo(id, out var info) && info != null)
                {
                    field["name"] = info.Name;
                    try
                    {
                        var value = info.GetValue(component);
                        field["value"] = value == null ? JValue.CreateNull() : JToken.FromObject(value, serializer);
                    }
                    catch (Exception error) when (error is JsonException || error is NotSupportedException)
                    {
                        field["reason"] = "field-encoding-unavailable";
                    }
                }
                else
                    field["reason"] = "field-binding-unavailable";
                fields.Add(field);
            }
            result["fields"] = fields;
            return result;
        }

        public static JObject Library(GameAssetLibraryLock library)
        {
            var modules = new JArray();
            foreach (var module in library.Mods.Values.OrderBy(value => value.Mod, StringComparer.Ordinal))
            {
                modules.Add(new JObject { ["name"] = module.Mod, ["manifestVersion"] = module.ManifestVersion, ["contentHash"] = module.ContentHash });
            }
            var entries = new JArray();
            foreach (var entry in library.Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                entries.Add(new JObject { ["request"] = entry.Key, ["key"] = entry.Value.ResolvedKey.ToString(), ["guid"] = entry.Value.ResolvedGuid.ToString(), ["contentHash"] = entry.Value.MaterializedContentHash });
            }
            return new JObject { ["ok"] = true, ["formatVersion"] = library.FormatVersion, ["modules"] = modules, ["entries"] = entries };
        }
    }
}
