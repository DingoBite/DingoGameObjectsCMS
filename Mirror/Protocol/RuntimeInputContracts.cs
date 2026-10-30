using System;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    [Serializable, Preserve]
    public readonly struct RuntimeInputStoreRevision
    {
        public readonly NetStoreRef Store;
        public readonly ulong StoreRevision;

        public RuntimeInputStoreRevision(NetStoreRef store, ulong storeRevision) { Store = store; StoreRevision = storeRevision; }
    }

    [Serializable, Preserve]
    public readonly struct RuntimeInputReceipt
    {
        public readonly ulong InputSequence;
        public readonly ulong CommittedThrough;
        public readonly RuntimeCommandRejectCode RejectCode;
        public readonly RuntimeInputStoreRevision[] Stores;
        public bool Accepted => RejectCode == RuntimeCommandRejectCode.None;

        public RuntimeInputReceipt(ulong inputSequence, ulong committedThrough, RuntimeCommandRejectCode rejectCode, RuntimeInputStoreRevision[] stores)
        {
            InputSequence = inputSequence;
            CommittedThrough = committedThrough;
            RejectCode = rejectCode;
            Stores = stores == null || stores.Length == 0 ? Array.Empty<RuntimeInputStoreRevision>() : (RuntimeInputStoreRevision[])stores.Clone();
        }
    }

    public readonly struct RuntimeInputExecutionContext
    {
        public readonly RuntimeCommandAuthority Authority;
        public readonly ulong Sequence;
        public int SenderConnectionId => Authority.SenderConnectionId;

        public RuntimeInputExecutionContext(in RuntimeCommandAuthority authority, ulong sequence) { Authority = authority; Sequence = sequence; }
    }

    public enum RuntimeInputCompletionState { Pending, Processed, Committed, Finalized, Retired }

    public class RuntimeInputCompletion
    {
        private readonly RuntimeInputCoordinator _owner;
        public readonly ulong Sequence;
        public readonly RuntimeInputStream Stream;
        public readonly RuntimeInputRegistration Registration;
        public readonly Action<RuntimeInputReceipt> Receipt;
        public readonly Func<bool> Current;
        public RuntimeInputCompletionState State { get; private set; }
        public RuntimeStore[] Stores { get; private set; } = Array.Empty<RuntimeStore>();
        public bool IsCurrent => _owner.IsCurrent(this);
        public bool IsPending => State == RuntimeInputCompletionState.Pending && IsCurrent;

        public RuntimeInputCompletion(RuntimeInputCoordinator owner, RuntimeInputStream stream, RuntimeInputRegistration registration, ulong sequence, Action<RuntimeInputReceipt> receipt, Func<bool> current)
        {
            _owner = owner;
            Stream = stream;
            Registration = registration;
            Sequence = sequence;
            Receipt = receipt;
            Current = current;
        }

        public void Reject(RuntimeCommandRejectCode code) => _owner.Reject(this, code);

        public void Processed(params RuntimeStore[] stores)
        {
            if (!IsPending)
                return;
            Stores = stores == null || stores.Length == 0 ? Array.Empty<RuntimeStore>() : (RuntimeStore[])stores.Clone();
            State = RuntimeInputCompletionState.Processed;
            _owner.ScheduleCompletion();
        }

        public void Finish(RuntimeInputCompletionState state) => State = state;
    }
}
