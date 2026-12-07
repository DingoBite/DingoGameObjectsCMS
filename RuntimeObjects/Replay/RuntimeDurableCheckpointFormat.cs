using System;
using System.Collections.Generic;
using System.IO;

namespace DingoGameObjectsCMS.RuntimeObjects.Replay
{
    internal readonly struct RuntimeDurableOperationReceipt
    {
        public readonly Guid OperationId;
        public readonly string RequestDigest;
        public readonly byte[] Outcome;
        public readonly RuntimeDurableBoundary Boundary;
        public readonly string RecordDigest;

        public RuntimeDurableOperationReceipt(Guid operationId, string requestDigest, byte[] outcome, RuntimeDurableBoundary boundary, string recordDigest)
        {
            OperationId = operationId;
            RequestDigest = requestDigest;
            Outcome = outcome;
            Boundary = boundary;
            RecordDigest = recordDigest;
        }
    }

    internal readonly struct RuntimeDurableCheckpointFileData
    {
        public readonly Guid StreamId;
        public readonly RuntimeReplayCheckpointEnvelope Checkpoint;
        public readonly string ChainDigest;
        public readonly RuntimeDurableOperationReceipt[] Receipts;

        public RuntimeDurableCheckpointFileData(Guid streamId, RuntimeReplayCheckpointEnvelope checkpoint, string chainDigest, RuntimeDurableOperationReceipt[] receipts)
        {
            StreamId = streamId;
            Checkpoint = checkpoint;
            ChainDigest = chainDigest;
            Receipts = receipts;
        }
    }

    internal readonly struct RuntimeDurableRecordFileData
    {
        public readonly Guid StreamId;
        public readonly RuntimeConfirmedCheckpointRecord Record;
        public readonly string PreviousDigest;
        public readonly string Digest;

        public RuntimeDurableRecordFileData(Guid streamId, RuntimeConfirmedCheckpointRecord record, string previousDigest, string digest)
        {
            StreamId = streamId;
            Record = record;
            PreviousDigest = previousDigest;
            Digest = digest;
        }

        public RuntimeDurableOperationReceipt Receipt() => new(Record.OperationId, Record.RequestDigest, Record.OutcomeBytes, RuntimeDurableBoundary.From(Record.AfterState), Digest);
    }

    internal static class RuntimeDurableCheckpointFormat
    {
        private const uint CHECKPOINT_MAGIC = 0x31434452;
        private const uint RECORD_MAGIC = 0x314a4452;
        private const uint FORMAT_VERSION = 1;
        private const int MAX_BODY_BYTES = RuntimeReplayCheckpointCodec.MAX_ENVELOPE_BYTES + RuntimeReplayCheckpointCodec.MAX_SECTION_BYTES;
        private const int MAX_OUTCOME_BYTES = RuntimeReplayCheckpointReader.DEFAULT_MAX_STRING_BYTES;
        private const int MAX_RECEIPTS = DgrReplayFormat.MAX_CHUNKS;
        private const int SHA256_BYTES = 32;

        public static byte[] EncodeCheckpoint(Guid streamId, RuntimeReplayCheckpointEnvelope checkpoint, string chainDigest, IReadOnlyList<RuntimeDurableOperationReceipt> receipts)
        {
            if (receipts.Count > MAX_RECEIPTS)
                throw new InvalidOperationException("Durable checkpoint receipt count exceeds the frame limit.");

            using var writer = new RuntimeReplayCheckpointWriter(maxBytes: MAX_BODY_BYTES);
            WriteHeader(writer, CHECKPOINT_MAGIC, streamId);
            writer.WriteString(chainDigest);
            writer.WriteBytes(RuntimeReplayCheckpointCodec.Encode(checkpoint));
            writer.WriteInt32(receipts.Count);
            foreach (var receipt in receipts)
            {
                writer.WriteGuid(receipt.OperationId);
                writer.WriteString(receipt.RequestDigest);
                writer.WriteBytes(receipt.Outcome);
                writer.WriteInt64(receipt.Boundary.CompletedTick);
                writer.WriteUInt64(receipt.Boundary.Cursor);
                writer.WriteString(receipt.RecordDigest);
            }

            return writer.ToArray();
        }

        public static byte[] EncodeRecord(Guid streamId, RuntimeConfirmedCheckpointRecord record, string previousDigest)
        {
            using var writer = new RuntimeReplayCheckpointWriter(maxBytes: MAX_BODY_BYTES);
            WriteHeader(writer, RECORD_MAGIC, streamId);
            writer.WriteGuid(record.OperationId);
            writer.WriteString(record.RequestDigest);
            writer.WriteString(previousDigest);
            writer.WriteBytes(record.OutcomeBytes);
            writer.WriteBytes(RuntimeReplayCheckpointCodec.Encode(record.AfterState));
            return writer.ToArray();
        }

        public static RuntimeDurableCheckpointFileData ReadCheckpoint(string path)
        {
            var body = ReadFrame(path, out _);
            using var reader = new RuntimeReplayCheckpointReader(body, MAX_BODY_BYTES);
            var streamId = ReadHeader(reader, CHECKPOINT_MAGIC);
            var chainDigest = ReadDigest(reader);
            var checkpoint = ReadEnvelope(reader);
            var count = reader.ReadInt32();
            if (count < 0 || count > MAX_RECEIPTS)
                throw new FormatException($"Durable checkpoint receipt count {count} is outside the frame limit.");

            var receipts = new RuntimeDurableOperationReceipt[count];
            var coveredThrough = RuntimeDurableBoundary.From(checkpoint);
            var seen = new HashSet<Guid>();
            for (var i = 0; i < count; i++)
            {
                var operationId = reader.ReadGuid();
                var requestDigest = ReadDigest(reader);
                var outcome = ReadOutcome(reader);
                var boundary = new RuntimeDurableBoundary(reader.ReadInt64(), reader.ReadUInt64());
                var digest = ReadDigest(reader);
                if (operationId == Guid.Empty || !seen.Add(operationId) || boundary.Cursor == 0 || boundary.Cursor > coveredThrough.Cursor || boundary.CompletedTick > coveredThrough.CompletedTick)
                    throw new FormatException($"Durable checkpoint has an invalid covered receipt '{operationId}' at {boundary}.");
                if (i > 0 && (boundary.Cursor - 1 != receipts[i - 1].Boundary.Cursor || boundary.CompletedTick < receipts[i - 1].Boundary.CompletedTick))
                    throw new FormatException("Durable checkpoint covered receipts are not in confirmed order.");

                receipts[i] = new RuntimeDurableOperationReceipt(operationId, requestDigest, outcome, boundary, digest);
            }

            if (count > 0 && (receipts[count - 1].Boundary.Cursor != coveredThrough.Cursor || !string.Equals(receipts[count - 1].RecordDigest, chainDigest, StringComparison.Ordinal)))
                throw new FormatException("Durable checkpoint receipts do not reach its confirmed chain head.");

            reader.RequireEnd();
            return new RuntimeDurableCheckpointFileData(streamId, checkpoint, chainDigest, receipts);
        }

        public static RuntimeDurableRecordFileData ReadRecord(string path)
        {
            var body = ReadFrame(path, out var digest);
            using var reader = new RuntimeReplayCheckpointReader(body, MAX_BODY_BYTES);
            var streamId = ReadHeader(reader, RECORD_MAGIC);
            var operationId = reader.ReadGuid();
            var requestDigest = ReadDigest(reader);
            var predecessor = ReadDigest(reader);
            var outcome = ReadOutcome(reader);
            var afterState = ReadEnvelope(reader);
            reader.RequireEnd();
            return new RuntimeDurableRecordFileData(streamId, new RuntimeConfirmedCheckpointRecord(operationId, requestDigest, outcome, afterState), predecessor, digest);
        }

        private static void WriteHeader(RuntimeReplayCheckpointWriter writer, uint magic, Guid streamId)
        {
            writer.WriteUInt32(magic);
            writer.WriteUInt32(FORMAT_VERSION);
            writer.WriteGuid(streamId);
        }

        private static Guid ReadHeader(RuntimeReplayCheckpointReader reader, uint magic)
        {
            if (reader.ReadUInt32() != magic)
                throw new FormatException("Durable checkpoint frame has invalid magic.");
            var version = reader.ReadUInt32();
            if (version != FORMAT_VERSION)
                throw new FormatException($"Durable checkpoint frame version {version} is not supported.");

            var streamId = reader.ReadGuid();
            if (streamId == Guid.Empty)
                throw new FormatException("Durable checkpoint frame has no stream identity.");

            return streamId;
        }

        private static byte[] ReadFrame(string path, out string digest)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            if (stream.Length <= SHA256_BYTES || stream.Length > (long)MAX_BODY_BYTES + SHA256_BYTES)
                throw new FormatException($"Durable checkpoint frame length {stream.Length} is invalid.");

            var body = new byte[(int)stream.Length - SHA256_BYTES];
            var expectedHash = new byte[SHA256_BYTES];
            Fill(stream, body);
            Fill(stream, expectedHash);
            var actual = RuntimeReplayHash.CalculateSha256(body);
            if (!RuntimeReplayHash.FixedTimeEquals(actual, expectedHash))
                throw new FormatException("Durable checkpoint frame checksum does not match its body.");

            digest = RuntimeReplayHash.ToHex(actual);
            return body;
        }

        private static void Fill(Stream stream, byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var count = stream.Read(buffer, offset, buffer.Length - offset);
                if (count == 0)
                    throw new EndOfStreamException("Durable checkpoint frame is truncated.");
                offset += count;
            }
        }

        private static string ReadDigest(RuntimeReplayCheckpointReader reader)
        {
            var value = reader.ReadString(RuntimeReplayHash.SHA256_HEX_CHARS);
            if (!RuntimeReplayHash.IsSha256Hex(value))
                throw new FormatException("Durable checkpoint frame has a malformed SHA-256 digest.");

            return value.ToLowerInvariant();
        }

        private static RuntimeReplayCheckpointEnvelope ReadEnvelope(RuntimeReplayCheckpointReader reader)
        {
            var bytes = reader.ReadBytes(RuntimeReplayCheckpointCodec.MAX_ENVELOPE_BYTES);
            if (bytes == null)
                throw new FormatException("Durable checkpoint frame has no replay envelope.");

            return RuntimeReplayCheckpointCodec.Decode(bytes);
        }

        private static byte[] ReadOutcome(RuntimeReplayCheckpointReader reader)
        {
            return reader.ReadBytes(MAX_OUTCOME_BYTES) ?? throw new FormatException("Durable checkpoint frame has no confirmed outcome.");
        }
    }
}
