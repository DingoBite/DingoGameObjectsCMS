using System;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Protocol
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceNamespace: "DingoGameObjectsCMS.Mirror.Protocol", sourceAssembly: "DingoGameObjectsCMS.Mirror")]
    [RuntimeComponentRegistryIdentity("DingoGameObjectsCMS.Mirror", "DingoGameObjectsCMS.Mirror.Protocol.NetworkOwner_GRC")]
    public sealed class NetworkOwner_GRC : GameRuntimeComponent, IStoreDataDirty
    {
        public int ConnectionId = -1;
    }
}
