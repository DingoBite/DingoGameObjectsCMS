using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using Unity.Entities;

namespace DingoGameObjectsCMS.Systems
{
    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup), OrderFirst = true)]
    public partial class DestroyStaleRuntimeEntitiesSystem : SystemBase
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

            using var ecb = new EntityCommandBuffer(Allocator.Temp);
            var hasAny = false;
            var destroyStateLookup = SystemAPI.GetComponentLookup<RuntimeEntityDestroyState>(isReadOnly: true);

            foreach (var (instance, realm, entity) in SystemAPI
                         .Query<RefRO<RuntimeInstance>, RefRO<RuntimeRealm>>()
                         .WithEntityAccess())
            {
                if (destroyStateLookup.HasComponent(entity) && destroyStateLookup[entity].Pending != 0)
                    continue;

                if (instance.ValueRO.TryResolveActiveStore(stores, realm.ValueRO.Realm, out var store))
                {
                    if (store.IsEntityPendingDestroy(entity))
                        continue;
                    if (store.TryTakeRO(instance.ValueRO.Id, out _)
                        && (!store.TryGetEntity(instance.ValueRO.Id, out var linkedEntity) || linkedEntity == entity))
                        continue;
                }

                ecb.DestroyEntity(entity);
                hasAny = true;
            }

            if (hasAny)
            {
                ecb.Playback(EntityManager);
            }

            _lastEntityOrderVersion =
                _runtimeEntityQuery.GetCombinedComponentOrderVersion(
                    includeEntityType: true);
            _lastStoreLifecycleRevision =
                stores.LifecycleRevision;
            _lastSessionId = sessionId;
            _hasReconciled = true;
        }
    }
}
