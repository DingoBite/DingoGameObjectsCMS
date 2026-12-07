using System;
using System.Collections.Generic;
using Bind;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace DingoGameObjectsCMS.Stores
{
    public enum StoreNetDir : byte
    {
        None = 0,
        S2C = 1,
        C2S = 2,
    }

    public enum RuntimeExecutionRole : byte
    {
        OfflineAuthoritative = 0,
        ServerAuthoritative = 1,
        HostAuthoritative = 2,
        ClientReplica = 3,
    }

    public readonly struct RuntimeStoresRestoreCompleted
    {
        public readonly StoreRealm Realm;
        public readonly IReadOnlyList<RuntimeStore> Stores;

        public RuntimeStoresRestoreCompleted(
            StoreRealm realm,
            IReadOnlyList<RuntimeStore> stores)
        {
            Realm = realm;
            Stores = stores ?? throw new ArgumentNullException(nameof(stores));
        }
    }

    // Temporary compatibility entry point for callers awaiting explicit session ownership.
}
