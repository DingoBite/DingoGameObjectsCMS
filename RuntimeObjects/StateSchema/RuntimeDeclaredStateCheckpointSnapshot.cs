using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.StateSchema
{
    internal enum RuntimeDeclaredStateParent : byte
    {
        None,
        StoreRoot,
        Object,
    }

    internal readonly struct RuntimeDeclaredStateObjectSnapshot
    {
        public readonly Hash128 Guid;
        public readonly RuntimeStateAddress Address;
        public readonly RuntimeDeclaredStateParent Parent;
        public readonly Hash128 ParentGuid;
        public readonly int SiblingIndex;
        public readonly ResolvedGameAssetReference Asset;
        public readonly Dictionary<string, byte[]> Components;

        public RuntimeDeclaredStateObjectSnapshot(Hash128 guid, RuntimeStateAddress address, RuntimeDeclaredStateParent parent, Hash128 parentGuid, int siblingIndex, ResolvedGameAssetReference asset, Dictionary<string, byte[]> components)
        {
            Guid = guid;
            Address = address;
            Parent = parent;
            ParentGuid = parentGuid;
            SiblingIndex = siblingIndex;
            Asset = asset;
            Components = components;
        }
    }

    internal readonly struct RuntimeDeclaredStateStoreSnapshot
    {
        public readonly FixedString32Bytes Id;
        public readonly StoreNetDir Direction;
        public readonly ulong Revision;
        public readonly long NextObjectId;
        public readonly bool HasRoot;
        public readonly RuntimeDeclaredStateObjectSnapshot[] Objects;

        public RuntimeDeclaredStateStoreSnapshot(FixedString32Bytes id, StoreNetDir direction, ulong revision, long nextObjectId, bool hasRoot, RuntimeDeclaredStateObjectSnapshot[] objects)
        {
            Id = id;
            Direction = direction;
            Revision = revision;
            NextObjectId = nextObjectId;
            HasRoot = hasRoot;
            Objects = objects;
        }
    }
}
