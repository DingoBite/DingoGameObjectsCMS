using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.Protocol
{
    /// <summary>Retains only terminal outcomes and fixed-size fingerprints for one negotiated participant.</summary>
    internal class RuntimeCommandReplayWindow
    {
        public const int CAPACITY = 64;
        private readonly Dictionary<ulong, RuntimeCommandReplayEntry> _entries = new();
        private readonly Queue<ulong> _sequence = new();

        public bool TryGet(in RuntimeCommandEnvelope envelope, out RuntimeCommandResult result)
        {
            if (!_entries.TryGetValue(envelope.ClientSequence, out var entry))
            {
                result = default;
                return false;
            }
            result = entry.Matches(envelope)
                ? entry.Result
                : new RuntimeCommandResult(envelope.ClientSequence, RuntimeCommandRejectCode.InvalidSequence);
            return true;
        }

        public void Add(in RuntimeCommandReplayEntry entry)
        {
            if (!_entries.TryAdd(entry.Result.ClientSequence, entry))
                return;
            _sequence.Enqueue(entry.Result.ClientSequence);
            if (_sequence.Count > CAPACITY)
                _entries.Remove(_sequence.Dequeue());
        }
    }

    internal readonly struct RuntimeCommandReplayEntry
    {
        private readonly uint _type;
        private readonly uint _generation;
        private readonly int _payloadLength;
        private readonly byte[] _hash;
        public readonly RuntimeCommandResult Result;

        public RuntimeCommandReplayEntry(in RuntimeCommandEnvelope envelope) : this(envelope.CommandTypeId, envelope.ExpectedStoreGeneration, envelope.Payload?.Length ?? -1, Hash(envelope.Payload), default) { }

        private RuntimeCommandReplayEntry(uint type, uint generation, int payloadLength, byte[] hash, RuntimeCommandResult result)
        {
            _type = type;
            _generation = generation;
            _payloadLength = payloadLength;
            _hash = hash;
            Result = result;
        }

        public RuntimeCommandReplayEntry WithResult(RuntimeCommandResult result) => new(_type, _generation, _payloadLength, _hash, result);

        public bool Matches(in RuntimeCommandEnvelope envelope)
            => _type == envelope.CommandTypeId && _generation == envelope.ExpectedStoreGeneration && _payloadLength == (envelope.Payload?.Length ?? -1)
                && _hash.AsSpan().SequenceEqual(Hash(envelope.Payload));

        private static byte[] Hash(byte[] payload) => payload?.Length > 0 ? RuntimeReplayHash.CalculateSha256(payload) : Array.Empty<byte>();
    }
}
