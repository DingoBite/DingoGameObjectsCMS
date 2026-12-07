using System.Collections.Generic;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    public enum RuntimeStoreCollectionChangeKind : byte
    {
        Spawn = (byte)RuntimeStoreOpKind.Spawn,
        Reparent = (byte)RuntimeStoreOpKind.Reparent,
        Move = (byte)RuntimeStoreOpKind.Move,
        Remove = (byte)RuntimeStoreOpKind.Remove,
        ComponentAdded,
        ComponentRemoved,
        ComponentValue,
    }

    public readonly struct RuntimeStoreCollectionChange
    {
        public readonly long Id;
        public readonly RuntimeStoreCollectionChangeKind Kind;
        /// <summary>The component type for the three component causes. Use Kind to distinguish object causes.</summary>
        public readonly uint ComponentTypeId;

        internal RuntimeStoreCollectionChange(long id, RuntimeStoreCollectionChangeKind kind, uint componentTypeId = default)
        {
            Id = id;
            Kind = kind;
            ComponentTypeId = componentTypeId;
        }
        internal RuntimeStoreCollectionChange(RuntimeStructureDirty change) : this(change.Id, (RuntimeStoreCollectionChangeKind)change.Kind) { }

        internal RuntimeStoreCollectionChange(ObjectStructDirty change) : this(change.Id, change.Dirty.Kind == CompStructOpKind.Add ? RuntimeStoreCollectionChangeKind.ComponentAdded : RuntimeStoreCollectionChangeKind.ComponentRemoved, change.Dirty.CompTypeId) { }

        internal RuntimeStoreCollectionChange(ObjectComponentDirty change) : this(change.Id, RuntimeStoreCollectionChangeKind.ComponentValue, change.Dirty.CompTypeId) { }
    }

    public readonly struct RuntimeStoreCollectionPublication
    {
        public readonly RuntimeStore Store;
        public readonly RuntimeStoreDirtyPublish Publication;
        public readonly IReadOnlyList<RuntimeStoreCollectionChange> Changes;

        internal RuntimeStoreCollectionPublication(RuntimeStore store, RuntimeStoreDirtyPublish publication, IReadOnlyList<RuntimeStoreCollectionChange> changes)
        {
            Store = store;
            Publication = publication;
            Changes = changes;
        }
    }
}
