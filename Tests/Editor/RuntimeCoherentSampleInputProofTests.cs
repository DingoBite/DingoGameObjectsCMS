using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentSampleInputProofTests
    {
        [Test]
        public void CanonicalProofBodyRoundTripsIndependentBindingsAndImmutableTerminalEvidence()
        {
            var first = Proof(1, 0, RuntimeTickInputUnitConsumption.Rejected(Unit(1, 2), RuntimeCommandRejectCode.ValidationFailed));
            var second = Proof(2, 1, RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(Unit(2, 3), 7, 8, 9, 106)));
            var set = new RuntimeCoherentSampleInputProofSet(Sample(), Boundary(), new[] { second, first });
            var restored = RuntimeCoherentSampleInputProofCodec.Decode(RuntimeCoherentSampleInputProofCodec.Encode(set));
            Assert.That(restored.ProofHash, Is.EqualTo(set.ProofHash));
            Assert.That(restored.Proofs[0].Binding, Is.EqualTo(first.Binding));
            Assert.That(restored.Proofs[1].SparseStatuses[0].Assignment.ServerTick, Is.EqualTo(106));
            Assert.That(restored.TryGet(first.Binding, out var proof), Is.True);
            Assert.That(proof.CoveredThrough, Is.Zero);
            Assert.That(proof.Covers(Unit(1, 1)), Is.False);
            Assert.Throws<NotSupportedException>(() => ((IList<RuntimeTickInputConsumptionProof>)restored.Proofs)[0] = second);
        }

        [Test]
        public void EmptyProofBodyStillCommitsItsExactSampleAndClock()
        {
            var first = new RuntimeCoherentSampleInputProofSet(Sample(), Boundary(), Array.Empty<RuntimeTickInputConsumptionProof>());
            var next = new RuntimeCoherentSampleInputProofSet(new RuntimeCoherentSampleIdentity(Sample().Stream, 2), Boundary(), Array.Empty<RuntimeTickInputConsumptionProof>());
            Assert.That(RuntimeCoherentSampleInputProofCodec.Decode(RuntimeCoherentSampleInputProofCodec.Encode(first)).ProofHash, Is.EqualTo(first.ProofHash));
            Assert.That(next.ProofHash, Is.Not.EqualTo(first.ProofHash));
        }

        [Test]
        public void DuplicateBindingAndMismatchedSampleAreRejectedBeforeProofSetConstruction()
        {
            var proof = Proof(1, 0);
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleInputProofSet(Sample(), Boundary(), new[] { proof, proof }));
            Assert.Throws<ArgumentException>(() => new RuntimeCoherentSampleInputProofSet(new RuntimeCoherentSampleIdentity(Sample().Stream, 2), Boundary(), new[] { proof }));
        }

        [Test]
        public void BoundedProofReaderRejectsImpossibleCountsTrailingBytesAndUnsupportedFormat()
        {
            var bytes = RuntimeCoherentSampleInputProofCodec.Encode(new RuntimeCoherentSampleInputProofSet(Sample(), Boundary(), Array.Empty<RuntimeTickInputConsumptionProof>()));
            var malformed = (byte[])bytes.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(76, 4), RuntimeCoherentSampleInputProofCodec.MAX_BINDINGS);
            Assert.Throws<FormatException>(() => RuntimeCoherentSampleInputProofCodec.Decode(malformed));
            malformed = (byte[])bytes.Clone();
            malformed[0] ^= 0xff;
            Assert.Throws<FormatException>(() => RuntimeCoherentSampleInputProofCodec.Decode(malformed));
            var trailing = new byte[bytes.Length + 1];
            Array.Copy(bytes, trailing, bytes.Length);
            Assert.Throws<FormatException>(() => RuntimeCoherentSampleInputProofCodec.Decode(trailing));
            Assert.Throws<FormatException>(() => RuntimeCoherentSampleInputProofCodec.Decode(new byte[RuntimeCoherentSampleInputProofCodec.MAX_BYTES + 1]));
        }

        private static RuntimeTickInputConsumptionProof Proof(ulong stream, ulong through, params RuntimeTickInputUnitConsumption[] statuses) => new(Binding(stream), Sample(), Boundary(), through, statuses);
        private static RuntimeTickInputUnitIdentity Unit(ulong stream, ulong sequence) => new(Binding(stream), sequence);
        private static RuntimeTickInputBindingIdentity Binding(ulong stream) => new(1, stream, 3, 4, new NetObjectRef(new NetStoreRef("proof-input", 1), 7), 1);
        private static RuntimeCoherentSampleIdentity Sample() => new(new RuntimeCoherentStreamIdentity(1, 2, 3, 4), 1);
        private static RuntimeCoherentSampleBoundary Boundary() => new(7, 8, 9, 106);
    }
}
