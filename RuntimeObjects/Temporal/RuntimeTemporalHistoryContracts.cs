using System;
using System.Runtime.CompilerServices;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public enum RuntimeTemporalHistoryState : byte { Active, Retired, Disposed }

    public enum RuntimeTemporalHistoryResult : byte
    {
        Success,
        HistoryUnavailable,
        StaleOwner,
        BudgetExceeded,
        LeaseLimitExceeded,
        StaleBinding,
        WriterConflict,
        AlreadyEnrolled,
        ComponentNotSelected,
        BindingLimitExceeded,
        Busy,
        BaselineMismatch,
        IncompleteState,
        SchemaMismatch,
        StaleOperation,
        InstallFailed,
        RecoveryFailed,
    }

    public readonly struct RuntimeTemporalCaptureHandle : IEquatable<RuntimeTemporalCaptureHandle>
    {
        private readonly object _owner;
        public readonly ulong CaptureId;
        public readonly ulong Boundary;
        public readonly ulong HistoryGeneration;

        public RuntimeTemporalCaptureHandle(object owner, ulong captureId, ulong boundary, ulong historyGeneration)
        {
            _owner = owner;
            CaptureId = captureId;
            Boundary = boundary;
            HistoryGeneration = historyGeneration;
        }

        public bool BelongsTo(object owner) => _owner != null && ReferenceEquals(_owner, owner);
        public bool Equals(RuntimeTemporalCaptureHandle other) => ReferenceEquals(_owner, other._owner) && CaptureId == other.CaptureId && Boundary == other.Boundary && HistoryGeneration == other.HistoryGeneration;
        public override bool Equals(object obj) => obj is RuntimeTemporalCaptureHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_owner == null ? 0 : RuntimeHelpers.GetHashCode(_owner), CaptureId, Boundary, HistoryGeneration);
    }

    public readonly struct RuntimeTemporalComponentHandle : IEquatable<RuntimeTemporalComponentHandle>
    {
        private readonly object _owner;
        public readonly ulong EnrolmentId;
        public readonly FixedString32Bytes StoreId;
        public readonly StoreRealm Realm;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;
        public readonly long ObjectId;
        public readonly uint ComponentTypeId;

        public RuntimeTemporalComponentHandle(object owner, ulong enrolmentId, RuntimeStore store, long objectId, uint componentTypeId)
        {
            _owner = owner;
            EnrolmentId = enrolmentId;
            StoreId = store.Id;
            Realm = store.Realm;
            Epoch = store.Epoch;
            StoreGeneration = store.StoreGeneration;
            ObjectId = objectId;
            ComponentTypeId = componentTypeId;
        }

        public bool BelongsTo(object owner) => _owner != null && ReferenceEquals(_owner, owner);
        public bool Equals(RuntimeTemporalComponentHandle other) => ReferenceEquals(_owner, other._owner) && EnrolmentId == other.EnrolmentId && StoreId.Equals(other.StoreId) && Realm == other.Realm && Epoch == other.Epoch && StoreGeneration == other.StoreGeneration && ObjectId == other.ObjectId && ComponentTypeId == other.ComponentTypeId;
        public override bool Equals(object obj) => obj is RuntimeTemporalComponentHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_owner == null ? 0 : RuntimeHelpers.GetHashCode(_owner), EnrolmentId);
    }

    public readonly struct RuntimeTemporalCapturedStore
    {
        public readonly FixedString32Bytes StoreId;
        public readonly StoreRealm Realm;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;
        public readonly ulong StoreRevision;
        public readonly ulong DirtyPublishVersion;

        public RuntimeTemporalCapturedStore(RuntimeStore store)
        {
            StoreId = store.Id;
            Realm = store.Realm;
            Epoch = store.Epoch;
            StoreGeneration = store.StoreGeneration;
            StoreRevision = store.StoreRevision;
            DirtyPublishVersion = store.DirtyPublishVersion;
        }

        public RuntimeTemporalCapturedStore(FixedString32Bytes storeId, StoreRealm realm, uint epoch, uint storeGeneration, ulong storeRevision, ulong dirtyPublishVersion)
        {
            StoreId = storeId;
            Realm = realm;
            Epoch = epoch;
            StoreGeneration = storeGeneration;
            StoreRevision = storeRevision;
            DirtyPublishVersion = dirtyPublishVersion;
        }

        public bool Matches(RuntimeStore store) => StoreId.Equals(store.Id) && Realm == store.Realm && Epoch == store.Epoch && StoreGeneration == store.StoreGeneration && StoreRevision == store.StoreRevision && DirtyPublishVersion == store.DirtyPublishVersion;
    }
}
