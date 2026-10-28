using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>An immutable prediction result awaiting the future Store publication owner.</summary>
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
    }
}
