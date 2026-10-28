using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>An immutable prediction result awaiting prepared Store publication.</summary>
    public class RuntimeTemporalCandidate : IDisposable
    {
        public const long CANDIDATE_BYTES = 256;

        private RuntimeTemporalState _owner;
        private readonly RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalHistoryEntry _frame;
        private long _metadataBytes;

        public readonly ulong OperationId;
        public readonly ulong Boundary;
        public readonly RuntimeTemporalConfirmedHandle Anchor;
        public readonly RuntimeTemporalHeadStamp ExpectedHead;
        public bool IsReleased => _frame == null;

        /// <summary>SDK ownership transfer. The workspace reserved this candidate before admission.</summary>
        public RuntimeTemporalCandidate(RuntimeTemporalState owner, RuntimeTemporalHistoryEntry frame, RuntimeTemporalWorkspace workspace)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _budget = owner.Budget;
            _frame = frame ?? throw new ArgumentNullException(nameof(frame));
            if (workspace == null)
                throw new ArgumentNullException(nameof(workspace));
            OperationId = workspace.OperationId;
            Boundary = workspace.Boundary;
            Anchor = workspace.Anchor;
            ExpectedHead = workspace.ExpectedHead;
            _metadataBytes = workspace.TransferCandidateReservation();
        }

        public RuntimeTemporalHistoryResult TryRead(out RuntimeTemporalReadLease lease)
        {
            lease = null;
            if (_frame == null)
                return RuntimeTemporalHistoryResult.StaleOperation;
            var owner = _owner;
            var result = owner == null ? RuntimeTemporalHistoryResult.StaleOperation : owner.ValidateCandidate(this);
            return result == RuntimeTemporalHistoryResult.Success ? _frame.TryAcquire(out lease) : result;
        }

        public void Dispose()
        {
            var frame = _frame;
            if (frame == null)
                return;
            _frame = null;
            var owner = _owner;
            _owner = null;
            try
            {
                frame.DropIndex();
            }
            finally
            {
                try
                {
                    _budget.Release(_metadataBytes);
                    _metadataBytes = 0;
                }
                finally
                {
                    owner?.ReleaseCandidate(this);
                }
            }
        }

        /// <summary>SDK publication transfer; the receiving owner keeps this indexed root alive as its published head.</summary>
        public RuntimeTemporalHistoryEntry TransferFrame(RuntimeTemporalState owner)
        {
            if (_frame == null || !ReferenceEquals(_owner, owner))
                throw new InvalidOperationException("A candidate can transfer its frame to its exact owner once.");
            var frame = _frame;
            _frame = null;
            _owner = null;
            _budget.Release(_metadataBytes);
            _metadataBytes = 0;
            owner.ReleaseCandidate(this);
            return frame;
        }
    }
}
