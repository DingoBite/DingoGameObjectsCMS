using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Unity.Collections;

namespace DingoGameObjectsCMS.Stores
{
    public static class RuntimeStoreResolution
    {
        public static RuntimeStore ResolveStore(this FixedString32Bytes storeId, RuntimeSessionContext context, StoreRealm realm)
        {
            if (context?.CurrentLife?.IsCurrent != true)
                return null;

            return context.Stores.TryGetRuntimeStore(storeId, realm, out var store) && !store.Retired ? store : null;
        }

        public static RuntimeStore ResolveStore(this RuntimeInstance value, RuntimeSessionContext context, StoreRealm realm)
        {
            value.TryResolveActiveStore(context, realm, out var store);
            return store;
        }

        public static bool TryResolveActiveStore(this RuntimeInstance value, RuntimeSessionContext context, StoreRealm realm, out RuntimeStore store)
        {
            if (context?.CurrentLife?.IsCurrent == true)
                return value.TryResolveActiveStore(context.Stores, realm, out store);

            store = null;
            return false;
        }

        internal static bool TryResolveActiveStore(this RuntimeInstance value, RuntimeStoreRegistry registry, StoreRealm realm, out RuntimeStore store)
        {
            if (registry.TryGetRuntimeStore(value.StoreId, realm, out store) && store.IsRuntimeInstanceActive(value))
                return true;

            store = null;
            return false;
        }

        public static RuntimeStore GetStore(this GameRuntimeObject value)
        {
            var store = value?.LinkedStore;
            if (store == null || store.Retired
                || !store.Registry.TryGetRuntimeStore(value.StoreId, value.Realm, out var registered)
                || !ReferenceEquals(store, registered))
                return null;

            return store;
        }

        public static IReadOnlyList<long> GetChildren(this GameRuntimeObject value)
        {
            var store = value.GetStore();
            if (store == null || !store.TryTakeChildren(value.InstanceId, out var children))
                return null;
            return children;
        }

        public static IEnumerable<GameRuntimeObject> GetChildrenObjectsRO(this GameRuntimeObject value)
        {
            var store = value.GetStore();
            if (store == null || !store.TryTakeChildren(value.InstanceId, out var children))
                yield break;

            foreach (var child in children)
            {
                if (!store.TryTakeRO(child, out var childObj))
                    continue;
                yield return childObj;
            }
        }
    }
}
