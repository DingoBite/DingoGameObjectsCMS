using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>All explicitly participating input bindings at one completed sample boundary. It is metadata, not an applied capability.</summary>
    public class RuntimeCoherentSampleInputProofSet
    {
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly RuntimeCoherentSampleBoundary Boundary;
        public readonly IReadOnlyList<RuntimeTickInputConsumptionProof> Proofs;
        public readonly string ProofHash;
        public readonly long EstimatedBytes;

        public RuntimeCoherentSampleInputProofSet(RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, IReadOnlyList<RuntimeTickInputConsumptionProof> proofs)
        {
            if (!sample.IsValid || !boundary.IsValid || proofs == null || proofs.Count > RuntimeCoherentSampleInputProofCodec.MAX_BINDINGS)
                throw new ArgumentException("An input proof set requires an exact sample, completed boundary and bounded binding list.");
            var copy = new RuntimeTickInputConsumptionProof[proofs.Count];
            var statuses = 0;
            for (var i = 0; i < copy.Length; i++)
            {
                var value = proofs[i];
                if (value == null || !value.Sample.Equals(sample) || !value.Boundary.Equals(boundary))
                    throw new ArgumentException("Every input proof must attest the same exact sample and completed clock boundary.");
                statuses = checked(statuses + value.SparseStatuses.Count);
                copy[i] = value;
            }
            if (statuses > RuntimeCoherentSampleInputProofCodec.MAX_STATUSES)
                throw new ArgumentException("An input proof set exceeds its bounded terminal evidence window.");
            Array.Sort(copy, (first, second) => RuntimeCoherentSampleInputProofCodec.CompareBindings(first.Binding, second.Binding));
            for (var i = 1; i < copy.Length; i++)
            {
                if (copy[i - 1].Binding.Equals(copy[i].Binding))
                    throw new ArgumentException("A sample cannot contain two proofs for the same input binding.");
            }
            Sample = sample;
            Boundary = boundary;
            Proofs = Array.AsReadOnly(copy);
            EstimatedBytes = 512L + copy.Length * 512L + statuses * 384L;
            ProofHash = RuntimeCoherentSampleInputProofCodec.CalculateHash(this);
        }

        public bool TryGet(RuntimeTickInputBindingIdentity binding, out RuntimeTickInputConsumptionProof proof)
        {
            foreach (var value in Proofs)
            {
                if (value.Binding.Equals(binding))
                {
                    proof = value;
                    return true;
                }
            }
            proof = null;
            return false;
        }

        public bool Matches(RuntimeCoherentSampleManifest manifest) => manifest != null && Sample.Equals(manifest.Sample) && Boundary.Equals(manifest.Boundary) && string.Equals(ProofHash, manifest.InputProofHash, StringComparison.Ordinal);
    }
}
