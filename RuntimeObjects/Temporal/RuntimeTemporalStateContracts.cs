using System;
using System.Runtime.CompilerServices;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public enum RuntimeTemporalWorkspaceKind : byte { ConfirmedIngest, Prediction }
    public enum RuntimeTemporalWorkspaceState : byte { Editing, Sealed, Committed, Aborted, Failed }
    public enum RuntimeTemporalStateStatus : byte { Ready, Preparing, Publishing, RecoveryFailed, Disposed }
    public enum RuntimeTemporalPublicationState : byte { Prepared, Applying, Committed, Aborted, RecoveryFailed, Released }

    /// <summary>Local identity of an explicitly accepted authoritative root; never a wire revision or a capture handle.</summary>
    public readonly struct RuntimeTemporalConfirmedHandle : IEquatable<RuntimeTemporalConfirmedHandle>
    {
        private readonly object _owner;
        public readonly ulong Version;
        public readonly ulong Boundary;

        public bool IsValid => _owner != null && Version != 0;

        public RuntimeTemporalConfirmedHandle(object owner, ulong version, ulong boundary)
        {
            _owner = owner;
            Version = version;
            Boundary = boundary;
        }

        public bool BelongsTo(object owner) => _owner != null && ReferenceEquals(_owner, owner);
        public bool Equals(RuntimeTemporalConfirmedHandle other) => ReferenceEquals(_owner, other._owner) && Version == other.Version && Boundary == other.Boundary;
        public override bool Equals(object obj) => obj is RuntimeTemporalConfirmedHandle other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_owner == null ? 0 : RuntimeHelpers.GetHashCode(_owner), Version, Boundary);
    }

    /// <summary>Published local head and its exact provenance. An initial live capture has no confirmed anchor.</summary>
    public readonly struct RuntimeTemporalHeadStamp : IEquatable<RuntimeTemporalHeadStamp>
    {
        private readonly object _owner;
        public readonly ulong Version;
        public readonly ulong Boundary;
        public readonly RuntimeTemporalConfirmedHandle Anchor;

        public RuntimeTemporalHeadStamp(object owner, ulong version, ulong boundary, RuntimeTemporalConfirmedHandle anchor)
        {
            _owner = owner;
            Version = version;
            Boundary = boundary;
            Anchor = anchor;
        }

        public bool Equals(RuntimeTemporalHeadStamp other) => ReferenceEquals(_owner, other._owner) && Version == other.Version && Boundary == other.Boundary && Anchor.Equals(other.Anchor);
        public override bool Equals(object obj) => obj is RuntimeTemporalHeadStamp other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_owner == null ? 0 : RuntimeHelpers.GetHashCode(_owner), Version, Boundary, Anchor);
    }

    /// <summary>Trusted ingest owner supplies every selected Store dependency explicitly; observing a live capture is not authority.</summary>
    public readonly struct RuntimeTemporalStoreRevision
    {
        public readonly FixedString32Bytes StoreId;
        public readonly StoreRealm Realm;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;
        public readonly ulong Revision;

        public RuntimeTemporalStoreRevision(RuntimeStore store, ulong revision)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            StoreId = store.Id;
            Realm = store.Realm;
            Epoch = store.Epoch;
            StoreGeneration = store.StoreGeneration;
            Revision = revision;
        }

        public bool Matches(RuntimeTemporalStoreSelection selection) => StoreId.Equals(selection.Store.Id) && Realm == selection.Store.Realm && Epoch == selection.Epoch && StoreGeneration == selection.StoreGeneration;
        public RuntimeTemporalCapturedStore ToCapturedStore() => new(StoreId, Realm, Epoch, StoreGeneration, Revision, 0);
    }
}
