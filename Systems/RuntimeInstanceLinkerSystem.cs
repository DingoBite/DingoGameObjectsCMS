using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Entities;

namespace DingoGameObjectsCMS.Systems
{
    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(DestroyStaleRuntimeEntitiesSystem))]
    public partial class RuntimeInstanceLinkerSystem : SystemBase
    {
        private EntityQuery _runtimeEntityQuery;
        private int _lastEntityOrderVersion;
        private ulong _lastStoreLifecycleRevision;
        private ulong _lastSessionId;
        private bool _hasReconciled;

        protected override void OnCreate()
        {
            _runtimeEntityQuery = GetEntityQuery(
                ComponentType.ReadOnly<RuntimeInstance>(),
                ComponentType.ReadOnly<RuntimeRealm>());
        }

        protected override void OnUpdate()
        {
            if (!RuntimeSessionWorldBinding.TryGetStores(World, out var stores, out var sessionId))
            {
                _hasReconciled = false;
                return;
            }

            var entityOrderVersion =
                _runtimeEntityQuery.GetCombinedComponentOrderVersion(
                    includeEntityType: true);
            var storeLifecycleRevision =
                stores.LifecycleRevision;
            if (_hasReconciled
                && sessionId == _lastSessionId
                && entityOrderVersion == _lastEntityOrderVersion
                && storeLifecycleRevision
                == _lastStoreLifecycleRevision)
            {
                return;
            }

            BeginLinkPass(stores, StoreRealm.Server);
            BeginLinkPass(stores, StoreRealm.Client);

            try
            {
                foreach (var (instance, realm, entity) in SystemAPI
                             .Query<RefRO<RuntimeInstance>, RefRO<RuntimeRealm>>()
                             .WithEntityAccess())
                {
                    if (!instance.ValueRO.TryResolveActiveStore(stores, realm.ValueRO.Realm, out var store))
                        continue;

                    if (store.IsEntityPendingDestroy(entity))
                        continue;

                    store.LinkEntity(instance.ValueRO.Id, entity);
                }
            }
            finally
            {
                EndLinkPass(stores, StoreRealm.Server);
                EndLinkPass(stores, StoreRealm.Client);
            }

            _lastEntityOrderVersion =
                _runtimeEntityQuery.GetCombinedComponentOrderVersion(
                    includeEntityType: true);
            _lastStoreLifecycleRevision =
                stores.LifecycleRevision;
            _lastSessionId = sessionId;
            _hasReconciled = true;
        }

        private static void BeginLinkPass(RuntimeStoreRegistry stores, StoreRealm realm)
        {
            foreach (var store in stores.EnumerateStores(realm))
            {
                store.BeginEntityLinkPass();
            }
        }

        private static void EndLinkPass(RuntimeStoreRegistry stores, StoreRealm realm)
        {
            foreach (var store in stores.EnumerateStores(realm))
            {
                store.EndEntityLinkPass();
            }
        }
    }
}
