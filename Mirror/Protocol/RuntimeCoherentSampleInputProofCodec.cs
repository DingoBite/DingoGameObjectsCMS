using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Bounded canonical metadata codec; command values continue to use the single generated GRC codec.</summary>
    public static class RuntimeCoherentSampleInputProofCodec
    {
        public const uint MAGIC = 0x34504943;
        public const uint FORMAT_VERSION = 1;
        public const int MAX_BINDINGS = 128;
        public const int MAX_STATUSES = 8192;
        public const int MAX_BYTES = 1024 * 1024;

        public static byte[] Encode(RuntimeCoherentSampleInputProofSet value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(MAGIC);
            WriteBody(writer, value);
            if (writer.Length > MAX_BYTES)
                throw new InvalidOperationException("The canonical input proof body exceeds its metadata budget.");
            return writer.ToArray();
        }

        public static RuntimeCoherentSampleInputProofSet Decode(byte[] payload) => Decode(new ReadOnlyMemory<byte>(payload ?? throw new ArgumentNullException(nameof(payload))));

        public static RuntimeCoherentSampleInputProofSet Decode(ReadOnlyMemory<byte> payload)
        {
            if (payload.Length > MAX_BYTES)
                throw new FormatException("Input proof body exceeds its bounded metadata budget.");
            var reader = new CanonicalPatchBinaryReader(payload);
            if (reader.ReadUInt32() != MAGIC || reader.ReadUInt32() != FORMAT_VERSION)
                throw new FormatException("Input proof body has an unsupported canonical format.");
            try
            {
                var sample = new RuntimeCoherentSampleIdentity(new RuntimeCoherentStreamIdentity(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64()), reader.ReadUInt64());
                var boundary = new RuntimeCoherentSampleBoundary(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadUInt64());
                var count = ReadCount(reader, MAX_BINDINGS, 65);
                var proofs = new RuntimeTickInputConsumptionProof[count];
                var total = 0;
                for (var i = 0; i < proofs.Length; i++)
                {
                    var binding = RuntimeTickInputPacketCodec.ReadBinding(reader);
                    var through = reader.ReadUInt64();
                    var statusCount = ReadCount(reader, MAX_STATUSES - total, 10);
                    total += statusCount;
                    var statuses = new RuntimeTickInputUnitConsumption[statusCount];
                    ulong previous = through;
                    for (var row = 0; row < statuses.Length; row++)
                    {
                        var sequence = reader.ReadUInt64();
                        var disposition = (RuntimeTickInputUnitDisposition)reader.ReadByte();
                        var reject = (RuntimeCommandRejectCode)reader.ReadByte();
                        if (sequence <= previous)
                            throw new FormatException("Input proof status identities must be strictly ordered above their prefix.");
                        var unit = new RuntimeTickInputUnitIdentity(binding, sequence);
                        if (disposition == RuntimeTickInputUnitDisposition.Consumed)
                        {
                            if (reject != RuntimeCommandRejectCode.None)
                                throw new FormatException("Consumed input evidence cannot include a rejection.");
                            statuses[row] = RuntimeTickInputUnitConsumption.Consumed(new RuntimeTickInputServerAssignment(unit, reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadUInt64()));
                        }
                        else if (disposition == RuntimeTickInputUnitDisposition.Rejected)
                            statuses[row] = RuntimeTickInputUnitConsumption.Rejected(unit, reject);
                        else
                            throw new FormatException("Input proof contains an unknown terminal disposition.");
                        previous = sequence;
                    }
                    proofs[i] = new RuntimeTickInputConsumptionProof(binding, sample, boundary, through, statuses);
                    if (i > 0 && CompareBindings(proofs[i - 1].Binding, binding) >= 0)
                        throw new FormatException("Input proof bindings must be unique and canonically ordered.");
                }
                reader.RequireEnd();
                return new RuntimeCoherentSampleInputProofSet(sample, boundary, proofs);
            }
            catch (ArgumentException error)
            {
                throw new FormatException("Input proof metadata has invalid identities or completed assignments.", error);
            }
        }

        public static string CalculateHash(RuntimeCoherentSampleInputProofSet value)
        {
            using var writer = new CanonicalPatchBinaryWriter();
            WriteBody(writer, value);
            return RuntimeCoherentSampleCanonical.Hash(writer);
        }

        public static int CompareBindings(RuntimeTickInputBindingIdentity first, RuntimeTickInputBindingIdentity second)
        {
            var result = first.SessionId.CompareTo(second.SessionId);
            if (result == 0)
                result = first.StreamId.CompareTo(second.StreamId);
            if (result == 0)
                result = first.StreamEpoch.CompareTo(second.StreamEpoch);
            if (result == 0)
                result = first.RegistrationEpoch.CompareTo(second.RegistrationEpoch);
            if (result == 0)
                result = RuntimeCoherentSampleCanonical.CompareStores(first.Actor.Store, second.Actor.Store);
            if (result == 0)
                result = first.Actor.ObjectId.CompareTo(second.Actor.ObjectId);
            return result != 0 ? result : first.ActorIncarnation.CompareTo(second.ActorIncarnation);
        }

        private static void WriteBody(CanonicalPatchBinaryWriter writer, RuntimeCoherentSampleInputProofSet value)
        {
            writer.WriteUInt32(FORMAT_VERSION);
            RuntimeCoherentSampleCanonical.WriteSample(writer, value.Sample);
            writer.WriteUInt64(value.Boundary.ClockId);
            writer.WriteUInt64(value.Boundary.ClockIncarnation);
            writer.WriteUInt32(value.Boundary.ConfigurationVersion);
            writer.WriteUInt64(value.Boundary.CompletedTick);
            writer.WriteInt32(value.Proofs.Count);
            foreach (var proof in value.Proofs)
            {
                RuntimeTickInputCanonical.WriteBinding(writer, proof.Binding);
                writer.WriteUInt64(proof.CoveredThrough);
                writer.WriteInt32(proof.SparseStatuses.Count);
                foreach (var status in proof.SparseStatuses)
                {
                    writer.WriteUInt64(status.Unit.Sequence);
                    writer.WriteByte((byte)status.Disposition);
                    writer.WriteByte((byte)status.RejectCode);
                    if (status.Disposition == RuntimeTickInputUnitDisposition.Consumed)
                    {
                        writer.WriteUInt64(status.Assignment.ClockId);
                        writer.WriteUInt64(status.Assignment.ClockIncarnation);
                        writer.WriteUInt32(status.Assignment.ConfigurationVersion);
                        writer.WriteUInt64(status.Assignment.ServerTick);
                    }
                }
            }
        }

        private static int ReadCount(CanonicalPatchBinaryReader reader, int maximum, int minimumBytes)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > maximum || count > (reader.Length - reader.Position) / minimumBytes)
                throw new FormatException("Input proof count exceeds its bounded remaining metadata.");
            return count;
        }
    }
}
