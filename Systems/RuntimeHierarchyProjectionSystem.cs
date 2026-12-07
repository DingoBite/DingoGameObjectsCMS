using DingoGameObjectsCMS.Sessions;
using Unity.Entities;

namespace DingoGameObjectsCMS.Systems
{
    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(RuntimeInstanceLinkerSystem))]
    public partial class RuntimeHierarchyProjectionSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            if (!RuntimeSessionWorldBinding.TryGetStores(World, out var stores))
                return;

            FlushRealm(stores, StoreRealm.Server);
            FlushRealm(stores, StoreRealm.Client);
        }

        private void FlushRealm(RuntimeStoreRegistry stores, StoreRealm realm)
        {
            foreach (var store in stores.EnumerateStores(realm))
            {
                store.PruneDestroyedEntities(EntityManager);
                store.FlushEntityHierarchy(EntityManager);
            }
        }
    }
}
