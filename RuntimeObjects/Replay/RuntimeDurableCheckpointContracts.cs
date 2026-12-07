using System;
using System.Collections.Generic;
using System.IO;

namespace DingoGameObjectsCMS.RuntimeObjects.Replay
{
    public readonly struct RuntimeDurableBoundary : IEquatable<RuntimeDurableBoundary>
    {
        public long CompletedTick { get; }
        public ulong Cursor { get; }

        public RuntimeDurableBoundary(long completedTick, ulong cursor)
        {
            if (completedTick < -1)
                throw new ArgumentOutOfRangeException(nameof(completedTick));

            CompletedTick = completedTick;
            Cursor = cursor;
        }

        public bool Equals(RuntimeDurableBoundary other) => CompletedTick == other.CompletedTick && Cursor == other.Cursor;
        public override bool Equals(object obj) => obj is RuntimeDurableBoundary other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(CompletedTick, Cursor);
        public override string ToString() => $"tick {CompletedTick}, cursor {Cursor}";

        internal static RuntimeDurableBoundary From(RuntimeReplayCheckpointEnvelope envelope) => new(envelope.CompletedTick, envelope.Cursor);
    }

    public class RuntimeConfirmedCheckpointRecord
    {
        private readonly byte[] _outcome;

        public Guid OperationId { get; }
        public string RequestDigest { get; }
        public byte[] Outcome => (byte[])_outcome.Clone();
        public RuntimeReplayCheckpointEnvelope AfterState { get; }

        internal byte[] OutcomeBytes => _outcome;

        public RuntimeConfirmedCheckpointRecord(Guid operationId, string requestDigest, byte[] outcome, RuntimeReplayCheckpointEnvelope afterState)
        {
            if (operationId == Guid.Empty)
                throw new ArgumentException("A confirmed operation requires an identity.", nameof(operationId));
            if (!RuntimeReplayHash.IsSha256Hex(requestDigest))
                throw new ArgumentException("A confirmed operation requires a SHA-256 request digest.", nameof(requestDigest));
            if (outcome == null)
                throw new ArgumentNullException(nameof(outcome));
            if (outcome.Length > RuntimeReplayCheckpointReader.DEFAULT_MAX_STRING_BYTES)
                throw new ArgumentOutOfRangeException(nameof(outcome), "Confirmed operation outcome exceeds the record limit.");

            OperationId = operationId;
            RequestDigest = requestDigest.ToLowerInvariant();
            _outcome = (byte[])outcome.Clone();
            AfterState = afterState ?? throw new ArgumentNullException(nameof(afterState));
        }
    }

    public class RuntimeDurableCheckpointReadResult
    {
        public RuntimeReplayCheckpointEnvelope Checkpoint { get; }
        public IReadOnlyList<RuntimeConfirmedCheckpointRecord> Records { get; }
        public RuntimeDurableBoundary VerifiedBoundary { get; }
        public IReadOnlyList<string> IncompleteTemporaryFiles { get; }

        internal RuntimeDurableCheckpointReadResult(RuntimeReplayCheckpointEnvelope checkpoint, RuntimeConfirmedCheckpointRecord[] records, RuntimeDurableBoundary verifiedBoundary, string[] incompleteTemporaryFiles)
        {
            Checkpoint = checkpoint;
            Records = Array.AsReadOnly(records);
            VerifiedBoundary = verifiedBoundary;
            IncompleteTemporaryFiles = Array.AsReadOnly(incompleteTemporaryFiles);
        }
    }

    public enum RuntimeDurableCheckpointFailure
    {
        Missing,
        Conflict,
        Integrity,
    }

    public class RuntimeDurableCheckpointException : IOException
    {
        public RuntimeDurableCheckpointFailure Failure { get; }
        public RuntimeDurableBoundary? LastVerifiedBoundary { get; }

        public RuntimeDurableCheckpointException(RuntimeDurableCheckpointFailure failure, RuntimeDurableBoundary? lastVerifiedBoundary, string message, Exception innerException = null)
            : base(lastVerifiedBoundary.HasValue ? $"{message} Last verified boundary: {lastVerifiedBoundary.Value}." : message, innerException)
        {
            Failure = failure;
            LastVerifiedBoundary = lastVerifiedBoundary;
        }
    }
}
