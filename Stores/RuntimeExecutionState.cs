using System.Collections.Generic;
using Bind;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.Stores
{
    public enum RuntimeExecutionPhase : byte
    {
        OfflineAuthoritative = 0,
        ServerAuthoritative = 1,
        HostAuthoritative = 2,
        ClientConnectingReplica = 3,
        ClientReplicaReady = 4,
    }

    public readonly struct RuntimeExecutionState
    {
        public readonly RuntimeExecutionPhase Phase;
        public readonly RuntimeExecutionRole StableRole;
        public readonly StoreRealm ReadRealm;
        public readonly StoreRealm WriteRealm;
        public readonly bool CanMutateStores;
        public readonly bool IsReplicaReady;

        public RuntimeExecutionState(RuntimeExecutionPhase phase, RuntimeExecutionRole stableRole, StoreRealm readRealm, StoreRealm writeRealm, bool canMutateStores, bool isReplicaReady)
        {
            Phase = phase;
            StableRole = stableRole;
            ReadRealm = readRealm;
            WriteRealm = writeRealm;
            CanMutateStores = canMutateStores;
            IsReplicaReady = isReplicaReady;
        }
    }
}
