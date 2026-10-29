using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>One immutable partition of a complete encoded sample. A missing partition never means absent Store state.</summary>
    public class RuntimeCoherentSampleFragment
    {
        public const int MAX_SAMPLE_BYTES = RuntimeProtocol.MAX_BASELINE_BYTES;
        public const int MAX_FRAGMENTS = ushort.MaxValue;

        private readonly byte[] _payload;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public readonly string EncodedHash;
        public readonly int TotalBytes;
        public readonly int FragmentBytes;
        public readonly int Index;
        public readonly string PayloadHash;
        public int Count => (int)(((long)TotalBytes + FragmentBytes - 1) / FragmentBytes);
        public int Offset => checked(Index * FragmentBytes);
        public int PayloadLength => _payload.Length;

        public RuntimeCoherentSampleFragment(RuntimeCoherentSampleIdentity sample, string manifestHash, string encodedHash, int totalBytes, int fragmentBytes, int index, byte[] payload)
        {
            if (!sample.IsValid || totalBytes <= 0 || totalBytes > MAX_SAMPLE_BYTES || fragmentBytes <= 0 || fragmentBytes > totalBytes)
                throw new ArgumentException("A fragment requires an exact sample and a bounded non-empty partition.");
            var count = ((long)totalBytes + fragmentBytes - 1) / fragmentBytes;
            if (count > MAX_FRAGMENTS || index < 0 || index >= count)
                throw new ArgumentException("A fragment index must belong to its bounded partition.");
            var offset = checked(index * fragmentBytes);
            var expected = Math.Min(fragmentBytes, totalBytes - offset);
            if (payload == null || payload.Length != expected)
                throw new ArgumentException("A fragment must contain exactly its declared partition bytes.", nameof(payload));
            Sample = sample;
            ManifestHash = RuntimeCoherentSampleCanonical.RequireHash(manifestHash, nameof(manifestHash));
            EncodedHash = RuntimeCoherentSampleCanonical.RequireHash(encodedHash, nameof(encodedHash));
            TotalBytes = totalBytes;
            FragmentBytes = fragmentBytes;
            Index = index;
            _payload = (byte[])payload.Clone();
            PayloadHash = RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(_payload));
        }

        public byte[] CopyPayload() => (byte[])_payload.Clone();

        public void CopyPayloadTo(byte[] destination, int offset) => Array.Copy(_payload, 0, destination, offset, _payload.Length);
    }

    public static class RuntimeCoherentSampleFragmenter
    {
        public static IReadOnlyList<RuntimeCoherentSampleFragment> Split(RuntimeCoherentSampleIdentity sample, string manifestHash, byte[] encoded, int maxFragmentPayloadBytes)
        {
            if (encoded == null || encoded.Length == 0 || encoded.Length > RuntimeCoherentSampleFragment.MAX_SAMPLE_BYTES || maxFragmentPayloadBytes <= 0)
                throw new ArgumentException("Fragmentation requires a bounded encoded sample and a positive transport payload budget.");
            var fragmentBytes = Math.Min(encoded.Length, maxFragmentPayloadBytes);
            var count = (int)(((long)encoded.Length + fragmentBytes - 1) / fragmentBytes);
            if (count > RuntimeCoherentSampleFragment.MAX_FRAGMENTS)
                throw new ArgumentException("The sample exceeds the bounded fragment count.");
            var encodedHash = RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(encoded));
            var fragments = new RuntimeCoherentSampleFragment[count];
            for (var index = 0; index < fragments.Length; index++)
            {
                var offset = index * fragmentBytes;
                var payload = new byte[Math.Min(fragmentBytes, encoded.Length - offset)];
                Array.Copy(encoded, offset, payload, 0, payload.Length);
                fragments[index] = new RuntimeCoherentSampleFragment(sample, manifestHash, encodedHash, encoded.Length, fragmentBytes, index, payload);
            }
            return Array.AsReadOnly(fragments);
        }
    }
}
