using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.Sessions
{
    public readonly struct RuntimeStoreHandle
    {
        public readonly ulong SessionId;
        public readonly ulong LifeGeneration;
        public readonly FixedString32Bytes StoreId;
        public readonly StoreRealm Realm;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;

        internal RuntimeStoreHandle(ulong sessionId, ulong lifeGeneration, FixedString32Bytes storeId, StoreRealm realm, uint epoch, uint storeGeneration)
        {
            SessionId = sessionId;
            LifeGeneration = lifeGeneration;
            StoreId = storeId;
            Realm = realm;
            Epoch = epoch;
            StoreGeneration = storeGeneration;
        }

        public bool TryResolve(RuntimeSessionContext context, out RuntimeStore store)
        {
            store = null;
            if (context == null || context.IsDisposed || context.SessionId != SessionId)
                return false;

            var life = context.CurrentLife;
            if (life == null || !life.IsCurrent || life.LifeGeneration != LifeGeneration)
                return false;

            if (!context.Stores.TryGetRuntimeStore(StoreId, StoreGeneration, Realm, out var candidate) || candidate.Epoch != Epoch)
                return false;

            store = candidate;
            return true;
        }
    }
}
