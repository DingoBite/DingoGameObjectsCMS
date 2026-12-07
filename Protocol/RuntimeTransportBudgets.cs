using System;

namespace DingoGameObjectsCMS.Protocol
{
    public static class RuntimeCommandTransportBudget
    {
        public static bool Fits(ulong sessionId, in RuntimeCommandEnvelope envelope, int maxBytes)
            => RuntimeWireCodec.Measure(new RtCommandEnvelope { SessionId = sessionId, Value = envelope }) <= maxBytes;
    }

    public static class RuntimeServerCommandTransportBudget
    {
        public static bool Fits(ulong sessionId, in RuntimeCommandEnvelope envelope, int maxBytes)
            => RuntimeWireCodec.Measure(new RtServerCommandEnvelope { SessionId = sessionId, Value = envelope }) <= maxBytes;
    }

    public static class RuntimeJournalTransportBudget
    {
        public static bool Fits(RuntimeCommandJournalBatch batch, int maxBytes)
            => RuntimeWireCodec.Measure(RuntimeCommandJournalWireCodec.ToWire(batch)) <= maxBytes;
    }

    public readonly struct RuntimeReliableDeltaWireSize
    {
        public readonly int PackedBytes;
        public readonly int MaxPackedBytes;
        public bool Fits => PackedBytes <= MaxPackedBytes;

        public RuntimeReliableDeltaWireSize(int packedBytes, int maxPackedBytes)
        {
            PackedBytes = packedBytes;
            MaxPackedBytes = maxPackedBytes;
        }
    }

    public static class RuntimeReliableDeltaTransportBudget
    {
        public static RuntimeReliableDeltaWireSize Measure(in RuntimeReliableDeltaTransportEnvelope envelope, int reliableTransportPacketBytes)
        {
            if (reliableTransportPacketBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(reliableTransportPacketBytes));
            var message = new RtStoreDelta
            {
                Kind = envelope.Kind,
                SessionId = envelope.SessionId,
                Store = envelope.Store,
                BaselineId = envelope.BaselineId,
                DeliverySequence = envelope.DeliverySequence,
                FromRevision = envelope.FromRevision,
                ToRevision = envelope.ToRevision,
                Payload = envelope.PayloadBuffer,
            };
            return new RuntimeReliableDeltaWireSize(RuntimeWireCodec.Measure(message), Math.Min(reliableTransportPacketBytes, RuntimeProtocol.MAX_RELIABLE_DELTA_BATCH_BYTES));
        }
    }

    public static class RuntimeSessionManifestTransportBudget
    {
        public static RuntimeSessionHandshakeResult Validate(in RtSessionManifest message, int maxBytes)
        {
            var bytes = RuntimeWireCodec.Measure(message);
            return bytes <= maxBytes ? RuntimeSessionHandshakeResult.Success()
                : RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidManifest, $"Session manifest is {bytes} bytes; reliable message limit is {maxBytes} bytes.");
        }
    }

    public static class RuntimeBaselineChunkTransportBudget
    {
        public static int GetPayloadCapacity(in RuntimeBaselineChunk header, int reliableTransportPacketBytes)
        {
            if (reliableTransportPacketBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(reliableTransportPacketBytes));
            if (header.PayloadHash == null || header.PayloadHash.Length != 32)
                throw new ArgumentException("Baseline transport sizing requires a SHA-256 payload hash.", nameof(header));
            var probe = header;
            probe.Payload = Array.Empty<byte>();
            var headerBytes = RuntimeWireCodec.Measure(new RtBaselineChunk { Value = probe });
            var available = Math.Min(RuntimeProtocol.BASELINE_CHUNK_BYTES, reliableTransportPacketBytes - headerBytes);
            if (available <= 0)
                throw new InvalidOperationException($"Reliable payload limit {reliableTransportPacketBytes} cannot fit a baseline chunk header of {headerBytes} bytes.");
            return available;
        }
    }
}
