using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Sessions
{
    public static class RuntimeInspectionResult
    {
        public static JObject Failure(string reason) => new() { ["ok"] = false, ["reason"] = reason };

        public static JObject DescribeNativePrefab(RuntimeSessionContent source, GameAssetKey key, string placementId, string overrideId)
        {
            source.TryReadPreparedNativePrefab(key, placementId, overrideId, out var content);
            return content == null ? Failure("native-source-unavailable") : PreparedNativePrefabInspection.Describe(content, source.PrefabOverridePolicy, source.LibraryLock);
        }

        public static JObject PlacementAddress(RuntimePlacementBinding binding)
        {
            var a = binding.Address;
            return new JObject { ["sessionId"] = a.SessionId, ["inspectionSessionId"] = binding.Scope.Life.Context.InspectionSessionId, ["lifeGeneration"] = a.LifeGeneration, ["scopeId"] = a.ScopeId, ["bindingId"] = a.BindingId, ["authoredId"] = a.AuthoredId, ["role"] = a.Role };
        }

        internal static JObject Placement(RuntimePlacementBinding binding)
        {
            var a = binding.Address;
            var placement = PlacementAddress(binding);
            var result = new JObject { ["placement"] = placement, ["composition"] = binding.Scope.Composition, ["role"] = a.Role, ["ownership"] = binding.Source.Ownership.ToString(), ["elementId"] = binding.Source.ElementId, ["viewAvailable"] = binding.View != null, ["viewName"] = binding.View != null ? binding.View.name : null };
            var authoring = binding.Authoring;
            if (PrefabGameAssetDefinitions.TryGetAuthoredReference(authoring, out var reference))
                result["definition"] = DescribeNativePrefab(binding.Scope.Life.Context.Content, reference.RequestedKey, authoring.PlacementId, authoring.RuntimeOverrideId);
            else
                result["definition"] = Failure(binding.View == null ? "view-unavailable" : "no-native-definition");
            return result;
        }

        internal static JObject Address(RuntimeSessionLife life, RuntimeStore store, GameRuntimeObject target = null)
        {
            var address = new JObject { ["sessionId"] = life.Context.SessionId, ["inspectionSessionId"] = life.Context.InspectionSessionId, ["lifeGeneration"] = life.LifeGeneration, ["storeId"] = store.Id.ToString(), ["realm"] = store.Realm.ToString(), ["storeGeneration"] = store.StoreGeneration, ["epoch"] = store.Epoch };
            if (target != null)
            {
                address["objectId"] = target.InstanceId;
                address["objectGuid"] = target.GUID.ToString();
            }
            return address;
        }
    }
}
