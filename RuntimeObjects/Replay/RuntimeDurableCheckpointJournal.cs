using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DingoGameObjectsCMS.RuntimeObjects.Replay
{
    public class RuntimeDurableCheckpointJournal
    {
        private const string CHECKPOINT_EXTENSION = ".rdc";
        private const string RECORD_EXTENSION = ".rdj";
        private readonly string _directory;
        private readonly Guid _streamId;

        // The temporary body is flushed, but its checksum and committed name do not exist yet.
        public event Action<string, string> BeforePromotion;

        public RuntimeDurableCheckpointJournal(string directory, Guid streamId)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("A durable checkpoint directory is required.", nameof(directory));
            if (streamId == Guid.Empty)
                throw new ArgumentException("A durable checkpoint stream identity is required.", nameof(streamId));

            _directory = Path.GetFullPath(directory);
            _streamId = streamId;
        }

        public void CommitCheckpoint(RuntimeReplayCheckpointEnvelope checkpoint)
        {
            if (checkpoint == null)
                throw new ArgumentNullException(nameof(checkpoint));

            RuntimeReplayCheckpointCodec.Validate(checkpoint);
            var boundary = RuntimeDurableBoundary.From(checkpoint);
            using var lease = TakeWriterLease();
            var fileName = CheckpointName(boundary);
            var destination = Path.Combine(_directory, fileName);
            if (File.Exists(destination))
            {
                var existing = ReadCheckpoint(destination, boundary);
                if (!RuntimeReplayHash.FixedTimeEquals(existing.Checkpoint.OverallHash, checkpoint.OverallHash))
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, boundary, $"Checkpoint {boundary} already contains different state.");
                return;
            }

            var current = ReadCurrent();
            string chainDigest;
            RuntimeDurableOperationReceipt[] receipts;
            if (current == null)
            {
                chainDigest = RuntimeReplayHash.ToHex(checkpoint.OverallHash);
                receipts = Array.Empty<RuntimeDurableOperationReceipt>();
            }
            else
            {
                var previous = current.VerifiedBoundary;
                if (boundary.Cursor != previous.Cursor || boundary.CompletedTick < previous.CompletedTick)
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Checkpoint {boundary} does not cover the current confirmed head.");

                if (boundary.Equals(previous) && !RuntimeReplayHash.FixedTimeEquals(current.LatestState.OverallHash, checkpoint.OverallHash))
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Checkpoint {boundary} does not match the confirmed state at its boundary.");

                chainDigest = current.ChainDigest;
                receipts = current.Receipts.Values.OrderBy(receipt => receipt.Boundary.Cursor).ToArray();
            }

            CommitFrame(destination, RuntimeDurableCheckpointFormat.EncodeCheckpoint(_streamId, checkpoint, chainDigest, receipts));
        }

        public bool TryGetConfirmed(Guid operationId, string requestDigest, out RuntimeConfirmedCheckpointRecord record)
        {
            if (operationId == Guid.Empty)
                throw new ArgumentException("A confirmed operation requires an identity.", nameof(operationId));
            if (!RuntimeReplayHash.IsSha256Hex(requestDigest))
                throw new ArgumentException("A confirmed operation requires a SHA-256 request digest.", nameof(requestDigest));

            record = null;
            var current = ReadCurrent();
            if (current == null || !current.Receipts.TryGetValue(operationId, out var receipt))
                return false;

            RequireSameRequest(receipt, requestDigest, current.VerifiedBoundary);
            record = ReadReceiptRecord(receipt, current.VerifiedBoundary);
            return true;
        }

        public RuntimeConfirmedCheckpointRecord CommitConfirmed(RuntimeConfirmedCheckpointRecord record)
        {
            if (record == null)
                throw new ArgumentNullException(nameof(record));

            RuntimeReplayCheckpointCodec.Validate(record.AfterState);
            var boundary = RuntimeDurableBoundary.From(record.AfterState);
            using var lease = TakeWriterLease();
            var current = ReadCurrent() ?? throw Failure(RuntimeDurableCheckpointFailure.Missing, null, "A checkpoint must be committed before confirmed records.");
            var previous = current.VerifiedBoundary;
            if (current.Receipts.TryGetValue(record.OperationId, out var receipt))
            {
                RequireSameRequest(receipt, record.RequestDigest, previous);
                var existing = ReadReceiptRecord(receipt, previous);
                if (!RuntimeReplayHash.FixedTimeEquals(existing.AfterState.OverallHash, record.AfterState.OverallHash) || !existing.OutcomeBytes.SequenceEqual(record.OutcomeBytes))
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Operation '{record.OperationId}' already has a different confirmed result.");
                return existing;
            }

            if (previous.Cursor == ulong.MaxValue || boundary.Cursor != previous.Cursor + 1 || boundary.CompletedTick < previous.CompletedTick)
                throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Confirmed operation '{record.OperationId}' at {boundary} must extend the head by one cursor without moving the tick backwards.");

            var destination = Path.Combine(_directory, RecordName(boundary.Cursor));
            CommitFrame(destination, RuntimeDurableCheckpointFormat.EncodeRecord(_streamId, record, current.ChainDigest));
            return record;
        }

        public RuntimeDurableCheckpointReadResult ReadThrough(RuntimeDurableBoundary target)
        {
            var current = ReadCheckpointAtOrBefore(target);
            if (current == null)
                throw Failure(RuntimeDurableCheckpointFailure.Missing, null, $"No committed checkpoint can start the requested {target}.");

            ReadTail(current, target.Cursor, target.CompletedTick);
            if (!current.VerifiedBoundary.Equals(target))
                throw Failure(RuntimeDurableCheckpointFailure.Missing, current.VerifiedBoundary, $"The requested {target} is not a confirmed boundary.");

            var incomplete = EnumerateFiles("checkpoint.*.rdc.*.tmp")
                .Concat(EnumerateFiles("record.*.rdj.*.tmp"))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            return new RuntimeDurableCheckpointReadResult(current.Checkpoint, current.Records.ToArray(), current.VerifiedBoundary, incomplete);
        }

        private RuntimeDurableReadState ReadCurrent()
        {
            var current = ReadCheckpointAtOrBefore(new RuntimeDurableBoundary(long.MaxValue, ulong.MaxValue));
            if (current == null)
            {
                if (EnumerateFiles("record.*.rdj").Any())
                    throw Failure(RuntimeDurableCheckpointFailure.Integrity, null, "Confirmed records exist without a committed starting checkpoint.");

                return null;
            }

            var lastCursor = current.VerifiedBoundary.Cursor;
            foreach (var path in EnumerateFiles("record.*.rdj"))
            {
                var name = Path.GetFileName(path);
                var fields = name.Split('.');
                if (fields.Length != 3 || !TryParseCursor(fields[1], out var cursor))
                    throw Failure(RuntimeDurableCheckpointFailure.Integrity, current.VerifiedBoundary, $"Committed record filename '{name}' is invalid.");
                if (cursor > lastCursor)
                    lastCursor = cursor;
            }

            ReadTail(current, lastCursor, maxTick: null);
            return current;
        }

        private RuntimeDurableReadState ReadCheckpointAtOrBefore(RuntimeDurableBoundary target)
        {
            string latestPath = null;
            RuntimeDurableBoundary latest = default;
            foreach (var path in EnumerateFiles("checkpoint.*.rdc"))
            {
                var name = Path.GetFileName(path);
                var fields = name.Split('.');
                if (fields.Length != 4 || !TryParseCursor(fields[1], out var cursor) || !long.TryParse(fields[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var tick) || tick < -1)
                    throw Failure(RuntimeDurableCheckpointFailure.Integrity, null, $"Committed checkpoint filename '{name}' is invalid.");
                if (cursor > target.Cursor || tick > target.CompletedTick)
                    continue;
                if (latestPath != null && (cursor < latest.Cursor || cursor == latest.Cursor && tick < latest.CompletedTick))
                    continue;

                var candidate = new RuntimeDurableBoundary(tick, cursor);
                if (latestPath != null && candidate.Equals(latest))
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, null, $"More than one committed checkpoint claims {candidate}.");
                latest = candidate;
                latestPath = path;
            }

            return latestPath == null ? null : new RuntimeDurableReadState(ReadCheckpoint(latestPath, latest));
        }

        private RuntimeDurableCheckpointFileData ReadCheckpoint(string path, RuntimeDurableBoundary expected)
        {
            var data = ReadFile(path, null, RuntimeDurableCheckpointFormat.ReadCheckpoint);
            RequireStream(data.StreamId, null);
            var actual = RuntimeDurableBoundary.From(data.Checkpoint);
            if (!actual.Equals(expected))
                throw Failure(RuntimeDurableCheckpointFailure.Integrity, null, $"Checkpoint '{Path.GetFileName(path)}' claims {actual} instead of {expected}.");

            return data;
        }

        private void ReadTail(RuntimeDurableReadState current, ulong targetCursor, long? maxTick)
        {
            while (current.VerifiedBoundary.Cursor < targetCursor)
            {
                var previous = current.VerifiedBoundary;
                var expected = previous.Cursor + 1;
                var data = ReadRecord(expected, previous);
                var actual = RuntimeDurableBoundary.From(data.Record.AfterState);
                if (actual.CompletedTick < previous.CompletedTick)
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Record {actual} moves the confirmed tick backwards.");
                if (maxTick.HasValue && actual.CompletedTick > maxTick.Value)
                    throw Failure(RuntimeDurableCheckpointFailure.Missing, previous, $"Confirmed cursor {actual.Cursor} is at tick {actual.CompletedTick}, past the requested tick {maxTick.Value}.");
                if (!string.Equals(data.PreviousDigest, current.ChainDigest, StringComparison.Ordinal))
                    throw Failure(RuntimeDurableCheckpointFailure.Integrity, previous, $"Confirmed cursor {actual.Cursor} does not connect to the verified chain.");
                if (!current.Receipts.TryAdd(data.Record.OperationId, data.Receipt()))
                    throw Failure(RuntimeDurableCheckpointFailure.Conflict, previous, $"Confirmed operation '{data.Record.OperationId}' appears again at cursor {actual.Cursor}.");

                current.Records.Add(data.Record);
                current.VerifiedBoundary = actual;
                current.ChainDigest = data.Digest;
            }
        }

        private RuntimeDurableRecordFileData ReadRecord(ulong cursor, RuntimeDurableBoundary verified)
        {
            var path = Path.Combine(_directory, RecordName(cursor));
            var data = ReadFile(path, verified, RuntimeDurableCheckpointFormat.ReadRecord);
            RequireStream(data.StreamId, verified);
            if (data.Record.AfterState.Cursor != cursor)
                throw Failure(RuntimeDurableCheckpointFailure.Integrity, verified, $"Confirmed record '{Path.GetFileName(path)}' contains cursor {data.Record.AfterState.Cursor} instead of {cursor}.");

            return data;
        }

        private RuntimeConfirmedCheckpointRecord ReadReceiptRecord(RuntimeDurableOperationReceipt receipt, RuntimeDurableBoundary verified)
        {
            var data = ReadRecord(receipt.Boundary.Cursor, verified);
            var record = data.Record;
            if (record.OperationId != receipt.OperationId || !string.Equals(record.RequestDigest, receipt.RequestDigest, StringComparison.Ordinal) || !RuntimeDurableBoundary.From(record.AfterState).Equals(receipt.Boundary) || !string.Equals(data.Digest, receipt.RecordDigest, StringComparison.Ordinal) || !record.OutcomeBytes.SequenceEqual(receipt.Outcome))
                throw Failure(RuntimeDurableCheckpointFailure.Integrity, verified, $"Confirmed operation '{receipt.OperationId}' does not match its checkpoint receipt.");

            return record;
        }

        private void RequireStream(Guid stream, RuntimeDurableBoundary? verified)
        {
            if (stream != _streamId)
                throw Failure(RuntimeDurableCheckpointFailure.Conflict, verified, $"Durable checkpoint stream '{stream}' does not match '{_streamId}'.");
        }

        private static void RequireSameRequest(RuntimeDurableOperationReceipt receipt, string digest, RuntimeDurableBoundary verified)
        {
            if (!string.Equals(receipt.RequestDigest, digest, StringComparison.OrdinalIgnoreCase))
                throw Failure(RuntimeDurableCheckpointFailure.Conflict, verified, $"Operation '{receipt.OperationId}' is already confirmed for different request data.");
        }

        private FileStream TakeWriterLease()
        {
            Directory.CreateDirectory(_directory);
            return new FileStream(Path.Combine(_directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private void CommitFrame(string destination, byte[] body)
        {
            var path = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var digest = RuntimeReplayHash.CalculateSha256(body);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
            {
                stream.Write(body, 0, body.Length);
                var beforePromotion = BeforePromotion;
                if (beforePromotion != null)
                {
                    stream.Flush(true);
                    beforePromotion(path, destination);
                }

                stream.Write(digest, 0, digest.Length);
                stream.Flush(true);
            }

            File.Move(path, destination);
        }

        private IEnumerable<string> EnumerateFiles(string pattern) =>
            Directory.Exists(_directory) ? Directory.EnumerateFiles(_directory, pattern) : Array.Empty<string>();

        private static T ReadFile<T>(string path, RuntimeDurableBoundary? verified, Func<string, T> read)
        {
            try
            {
                return read(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                throw Failure(RuntimeDurableCheckpointFailure.Missing, verified, $"Required durable checkpoint file '{Path.GetFileName(path)}' is missing.", exception);
            }
            catch (Exception exception) when (exception is FormatException or EndOfStreamException or InvalidDataException or ArgumentException or OverflowException)
            {
                throw Failure(RuntimeDurableCheckpointFailure.Integrity, verified, $"Durable checkpoint file '{Path.GetFileName(path)}' is invalid: {exception.Message}", exception);
            }
        }

        private static string CheckpointName(RuntimeDurableBoundary boundary) =>
            "checkpoint." + boundary.Cursor.ToString("X16", CultureInfo.InvariantCulture) + "." + boundary.CompletedTick.ToString(CultureInfo.InvariantCulture) + CHECKPOINT_EXTENSION;

        private static string RecordName(ulong cursor) => "record." + cursor.ToString("X16", CultureInfo.InvariantCulture) + RECORD_EXTENSION;

        private static bool TryParseCursor(string value, out ulong cursor) =>
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out cursor) && value.Length == 16;

        private static RuntimeDurableCheckpointException Failure(RuntimeDurableCheckpointFailure failure, RuntimeDurableBoundary? verified, string message, Exception inner = null) =>
            new(failure, verified, message, inner);
    }

    internal class RuntimeDurableReadState
    {
        public readonly RuntimeReplayCheckpointEnvelope Checkpoint;
        public readonly List<RuntimeConfirmedCheckpointRecord> Records = new();
        public readonly Dictionary<Guid, RuntimeDurableOperationReceipt> Receipts;
        public RuntimeDurableBoundary VerifiedBoundary;
        public string ChainDigest;

        public RuntimeReplayCheckpointEnvelope LatestState => Records.Count == 0 ? Checkpoint : Records[Records.Count - 1].AfterState;

        public RuntimeDurableReadState(RuntimeDurableCheckpointFileData checkpoint)
        {
            Checkpoint = checkpoint.Checkpoint;
            Receipts = checkpoint.Receipts.ToDictionary(receipt => receipt.OperationId);
            VerifiedBoundary = RuntimeDurableBoundary.From(Checkpoint);
            ChainDigest = checkpoint.ChainDigest;
        }
    }
}
