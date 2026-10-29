using System;
using System.Runtime.CompilerServices;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>A reserved logical object slot. Numeric object reuse does not reuse this registration identity.</summary>
    public readonly struct RuntimeTemporalObjectHandle : IEquatable<RuntimeTemporalObjectHandle>
    {
        private readonly object _owner;
        public readonly ulong EnrolmentId;
        public readonly FixedString32Bytes StoreId;
        public readonly StoreRealm Realm;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;
        public readonly long ObjectId;

        public RuntimeTemporalObjectHandle(object owner, ulong enrolmentId, RuntimeStore store, long objectId)
        {
            _owner = owner;
            EnrolmentId = enrolmentId;
            StoreId = store.Id;
            Realm = store.Realm;
            Epoch = store.Epoch;
            StoreGeneration = store.StoreGeneration;
            ObjectId = objectId;
        }

        public bool BelongsTo(object owner) => _owner != null && ReferenceEquals(_owner, owner);
        public bool Equals(RuntimeTemporalObjectHandle other) => ReferenceEquals(_owner, other._owner) && EnrolmentId == other.EnrolmentId && StoreId.Equals(other.StoreId) && Realm == other.Realm && Epoch == other.Epoch && StoreGeneration == other.StoreGeneration && ObjectId == other.ObjectId;
        public override bool Equals(object obj) => obj is RuntimeTemporalObjectHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_owner == null ? 0 : RuntimeHelpers.GetHashCode(_owner), EnrolmentId);
    }

    /// <summary>Immutable logical identity and topology; neither live projections nor Model bindings enter history.</summary>
    public readonly struct RuntimeTemporalCapturedObject
    {
        public readonly RuntimeTemporalObjectHandle Handle;
        public readonly bool IsPresent;
        public readonly ulong Incarnation;
        public readonly RuntimeObjectOrigin Origin;
        public readonly GameAssetKey Key;
        public readonly Hash128 AssetGUID;
        public readonly GameAssetKey SourceAssetKey;
        public readonly Hash128 Guid;
        public readonly RuntimeGameAssetIdentity AssetIdentity;
        public readonly long ParentId;
        public readonly int SiblingIndex;
        public readonly bool IsRoot;

        public RuntimeTemporalCapturedObject(RuntimeTemporalObjectHandle handle, bool isPresent, ulong incarnation, RuntimeObjectOrigin origin, GameAssetKey key, Hash128 assetGuid, GameAssetKey sourceAssetKey, Hash128 guid, RuntimeGameAssetIdentity assetIdentity, long parentId, int siblingIndex, bool isRoot)
        {
            Handle = handle;
            IsPresent = isPresent;
            Incarnation = isPresent ? incarnation : 0;
            Origin = origin;
            Key = key;
            AssetGUID = assetGuid;
            SourceAssetKey = sourceAssetKey;
            Guid = guid;
            AssetIdentity = assetIdentity;
            ParentId = parentId;
            SiblingIndex = siblingIndex;
            IsRoot = isRoot;
        }

        public RuntimeTemporalCapturedObject(RuntimeTemporalObjectHandle handle, GameRuntimeObject value, ulong incarnation, long parentId, int siblingIndex, bool isRoot) : this(handle, value != null, incarnation, value?.Origin ?? default, value?.Key ?? default, value?.AssetGUID ?? default, value?.SourceAssetKey ?? default, value?.GUID ?? default, value?.RuntimeGameAssetIdentity ?? default, parentId, siblingIndex, isRoot) { }

        public RuntimeTemporalCapturedObject WithPresence(bool present, ulong incarnation) => new(Handle, present, incarnation, Origin, Key, AssetGUID, SourceAssetKey, Guid, AssetIdentity, ParentId, SiblingIndex, IsRoot);
        public RuntimeTemporalCapturedObject WithPosition(long parentId, int siblingIndex, bool isRoot) => new(Handle, IsPresent, Incarnation, Origin, Key, AssetGUID, SourceAssetKey, Guid, AssetIdentity, parentId, siblingIndex, isRoot);
        public static RuntimeTemporalCapturedObject Absent(RuntimeTemporalObjectHandle handle) => new(handle, null, 0, RuntimeStoreStructureChange.NO_PARENT_ID, RuntimeStoreStructureChange.NO_INDEX, false);
    }

    public class RuntimeTemporalObjectBinding
    {
        public readonly RuntimeTemporalStoreSelection Selection;
        public readonly RuntimeTemporalObjectHandle Handle;
        public readonly RuntimeTemporalLifecycleOwner LifecycleOwner;
        public readonly bool OwnsStructure;
        public readonly bool InitiallyPresent;
        public GameRuntimeObject RuntimeObject { get; private set; }
        public ulong Incarnation { get; private set; }
        public ulong LastIncarnation { get; private set; }
        public bool IsCurrent => Selection.IsCurrent && (Selection.Store.TryTakeRO(Handle.ObjectId, out var current) ? ReferenceEquals(current, RuntimeObject) : RuntimeObject == null);

        public RuntimeTemporalObjectBinding(RuntimeTemporalStoreSelection selection, RuntimeTemporalObjectHandle handle, RuntimeTemporalLifecycleOwner lifecycleOwner, bool ownsStructure, GameRuntimeObject value)
        {
            Selection = selection;
            Handle = handle;
            LifecycleOwner = lifecycleOwner;
            OwnsStructure = ownsStructure;
            InitiallyPresent = value != null;
            RefreshLive(value, value == null ? 0ul : 1ul);
        }

        public ulong AllocateIncarnation()
        {
            if (LastIncarnation == ulong.MaxValue)
                throw new InvalidOperationException("Temporal object incarnation range is exhausted.");
            return ++LastIncarnation;
        }

        public void RefreshLive(GameRuntimeObject value, ulong incarnation)
        {
            Selection.Ownership.InvalidateValidation();
            RuntimeObject = value;
            Incarnation = value == null ? 0 : incarnation;
            LastIncarnation = Math.Max(LastIncarnation, incarnation);
        }

        public RuntimeTemporalCapturedObject Capture()
        {
            if (RuntimeObject == null)
                return RuntimeTemporalCapturedObject.Absent(Handle);
            var parentId = RuntimeStoreStructureChange.NO_PARENT_ID;
            var siblingIndex = RuntimeStoreStructureChange.NO_INDEX;
            if (Selection.Store.TryTakeParentRO(Handle.ObjectId, out var parent))
            {
                parentId = parent.InstanceId;
                Selection.Store.TryTakeChildren(parentId, out var children);
                for (var i = 0; i < children.Count; i++)
                {
                    if (children[i] == Handle.ObjectId)
                        siblingIndex = i;
                }
            }
            return new RuntimeTemporalCapturedObject(Handle, RuntimeObject, Incarnation, parentId, siblingIndex, Selection.Store.Parents.V.ContainsKey(Handle.ObjectId));
        }
    }
}
