using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>A registered input producer lifetime. Actor incarnation also fences reuse of the same network object.</summary>
    public readonly struct RuntimeTickInputBindingIdentity : IEquatable<RuntimeTickInputBindingIdentity>
    {
        public readonly ulong SessionId;
        public readonly ulong StreamId;
        public readonly ulong StreamEpoch;
        public readonly ulong RegistrationEpoch;
        public readonly NetObjectRef Actor;
        public readonly ulong ActorIncarnation;
        public bool IsValid => SessionId != 0 && StreamId != 0 && StreamEpoch != 0 && RegistrationEpoch != 0 && Actor.IsValid && ActorIncarnation != 0;

        public RuntimeTickInputBindingIdentity(ulong sessionId, ulong streamId, ulong streamEpoch, ulong registrationEpoch, NetObjectRef actor, ulong actorIncarnation)
        {
            if (sessionId == 0 || streamId == 0 || streamEpoch == 0 || registrationEpoch == 0 || !actor.IsValid || actorIncarnation == 0)
                throw new ArgumentException("A tick input binding requires the exact session, stream, registration and actor lifetimes.");
            SessionId = sessionId;
            StreamId = streamId;
            StreamEpoch = streamEpoch;
            RegistrationEpoch = registrationEpoch;
            Actor = actor;
            ActorIncarnation = actorIncarnation;
        }

        public bool Equals(RuntimeTickInputBindingIdentity other) => SessionId == other.SessionId && StreamId == other.StreamId && StreamEpoch == other.StreamEpoch && RegistrationEpoch == other.RegistrationEpoch && Actor.Equals(other.Actor) && ActorIncarnation == other.ActorIncarnation;
        public override bool Equals(object obj) => obj is RuntimeTickInputBindingIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SessionId, StreamId, StreamEpoch, RegistrationEpoch, Actor, ActorIncarnation);
    }

    /// <summary>Transport packet identity. Repair changes this sequence without changing the origin or unit identities.</summary>
    public readonly struct RuntimeTickInputPacketIdentity : IEquatable<RuntimeTickInputPacketIdentity>
    {
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly ulong Sequence;
        public bool IsValid => Binding.IsValid && Sequence != 0;

        public RuntimeTickInputPacketIdentity(RuntimeTickInputBindingIdentity binding, ulong sequence)
        {
            if (!binding.IsValid || sequence == 0)
                throw new ArgumentException("A tick input packet requires a binding and non-zero packet sequence.");
            Binding = binding;
            Sequence = sequence;
        }

        public bool Equals(RuntimeTickInputPacketIdentity other) => Binding.Equals(other.Binding) && Sequence == other.Sequence;
        public override bool Equals(object obj) => obj is RuntimeTickInputPacketIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Binding, Sequence);
    }

    /// <summary>The original typed command snapshot. Repetition never creates a new origin or changes its freshness.</summary>
    public readonly struct RuntimeTickInputOriginIdentity : IEquatable<RuntimeTickInputOriginIdentity>
    {
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly ulong Sequence;
        public bool IsValid => Binding.IsValid && Sequence != 0;

        public RuntimeTickInputOriginIdentity(RuntimeTickInputBindingIdentity binding, ulong sequence)
        {
            if (!binding.IsValid || sequence == 0)
                throw new ArgumentException("A tick input origin requires a binding and non-zero origin sequence.");
            Binding = binding;
            Sequence = sequence;
        }

        public bool Equals(RuntimeTickInputOriginIdentity other) => Binding.Equals(other.Binding) && Sequence == other.Sequence;
        public override bool Equals(object obj) => obj is RuntimeTickInputOriginIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Binding, Sequence);
    }

    /// <summary>An independently correlated consumption unit. Its sequence is global within this binding, across groups and origins.</summary>
    public readonly struct RuntimeTickInputUnitIdentity : IEquatable<RuntimeTickInputUnitIdentity>
    {
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly ulong Sequence;
        public bool IsValid => Binding.IsValid && Sequence != 0;

        public RuntimeTickInputUnitIdentity(RuntimeTickInputBindingIdentity binding, ulong sequence)
        {
            if (!binding.IsValid || sequence == 0)
                throw new ArgumentException("A tick input unit requires a binding and non-zero unit sequence.");
            Binding = binding;
            Sequence = sequence;
        }

        public bool Equals(RuntimeTickInputUnitIdentity other) => Binding.Equals(other.Binding) && Sequence == other.Sequence;
        public override bool Equals(object obj) => obj is RuntimeTickInputUnitIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Binding, Sequence);
    }

    /// <summary>GroupId is generated RuntimeInputUnitSchema.UnitId. The typed GRC remains the sole command data representation.</summary>
    public readonly struct RuntimeTickInputUnitDescriptor
    {
        public readonly RuntimeTickInputUnitIdentity Unit;
        public readonly RuntimeTickInputOriginIdentity Origin;
        public readonly uint GroupId;
        public readonly ulong ClientTick;
        public bool IsValid => Unit.IsValid && Origin.IsValid && Unit.Binding.Equals(Origin.Binding) && GroupId != 0;

        public RuntimeTickInputUnitDescriptor(RuntimeTickInputUnitIdentity unit, RuntimeTickInputOriginIdentity origin, uint groupId, ulong clientTick)
        {
            if (!unit.IsValid || !origin.IsValid || !unit.Binding.Equals(origin.Binding) || groupId == 0)
                throw new ArgumentException("An input unit must refer to an origin and generated group from its exact binding.");
            Unit = unit;
            Origin = origin;
            GroupId = groupId;
            ClientTick = clientTick;
        }
    }

    /// <summary>The server assigns an admitted unit to an open domain tick. This does not claim that the tick has completed.</summary>
    public readonly struct RuntimeTickInputServerAssignment
    {
        public readonly RuntimeTickInputUnitIdentity Unit;
        public readonly ulong ClockId;
        public readonly ulong ClockIncarnation;
        public readonly uint ConfigurationVersion;
        public readonly ulong ServerTick;
        public bool IsValid => Unit.IsValid && ClockId != 0 && ClockIncarnation != 0 && ConfigurationVersion != 0;

        public RuntimeTickInputServerAssignment(RuntimeTickInputUnitIdentity unit, ulong clockId, ulong clockIncarnation, uint configurationVersion, ulong serverTick)
        {
            if (!unit.IsValid || clockId == 0 || clockIncarnation == 0 || configurationVersion == 0)
                throw new ArgumentException("A server assignment requires an exact unit, clock lifetime and configuration.");
            Unit = unit;
            ClockId = clockId;
            ClockIncarnation = clockIncarnation;
            ConfigurationVersion = configurationVersion;
            ServerTick = serverTick;
        }

        public bool IsCoveredBy(RuntimeCoherentSampleBoundary boundary) => IsValid && boundary.IsValid && ClockId == boundary.ClockId && ClockIncarnation == boundary.ClockIncarnation && ConfigurationVersion == boundary.ConfigurationVersion && ServerTick <= boundary.CompletedTick;
    }

    /// <summary>Only transport custody: retained units may stop repeating. Custody never proves terminal execution or retires prediction.</summary>
    public class RuntimeTickInputOwnershipAck
    {
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly ulong RetainedThrough;
        public readonly IReadOnlyList<ulong> SparseRetainedSequences;

        public RuntimeTickInputOwnershipAck(RuntimeTickInputBindingIdentity binding, ulong retainedThrough, IReadOnlyList<ulong> sparseRetainedSequences = null)
        {
            if (!binding.IsValid)
                throw new ArgumentException("An input ownership ACK requires an exact binding.", nameof(binding));
            Binding = binding;
            RetainedThrough = retainedThrough;
            var copy = new ulong[sparseRetainedSequences?.Count ?? 0];
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = sparseRetainedSequences[i];
            }
            Array.Sort(copy);
            for (var i = 0; i < copy.Length; i++)
            {
                if (copy[i] <= retainedThrough || (i > 0 && copy[i - 1] == copy[i]))
                    throw new ArgumentException("Sparse retained sequences must be unique and above the custody prefix.", nameof(sparseRetainedSequences));
            }
            SparseRetainedSequences = Array.AsReadOnly(copy);
        }

        public bool Retains(RuntimeTickInputUnitIdentity unit)
        {
            if (!unit.IsValid || !Binding.Equals(unit.Binding))
                return false;
            if (unit.Sequence <= RetainedThrough)
                return true;
            return RuntimeTickInputCanonical.FindSequence(SparseRetainedSequences, unit.Sequence) >= 0;
        }
    }

    public enum RuntimeTickInputUnitDisposition : byte { Consumed = 1, Rejected = 2 }

    /// <summary>A terminal unit fact reflected by a sample. Consumed includes a processed no-op; rejected has no assigned effect.</summary>
    public readonly struct RuntimeTickInputUnitConsumption
    {
        public readonly RuntimeTickInputUnitIdentity Unit;
        public readonly RuntimeTickInputUnitDisposition Disposition;
        public readonly RuntimeTickInputServerAssignment Assignment;
        public readonly RuntimeCommandRejectCode RejectCode;
        public bool IsValid => Unit.IsValid && (Disposition == RuntimeTickInputUnitDisposition.Consumed ? Assignment.IsValid && Assignment.Unit.Equals(Unit) && RejectCode == RuntimeCommandRejectCode.None : Disposition == RuntimeTickInputUnitDisposition.Rejected && !Assignment.IsValid && RuntimeTickInputCanonical.IsRejectCode(RejectCode));

        private RuntimeTickInputUnitConsumption(RuntimeTickInputUnitIdentity unit, RuntimeTickInputUnitDisposition disposition, RuntimeTickInputServerAssignment assignment, RuntimeCommandRejectCode rejectCode)
        {
            Unit = unit;
            Disposition = disposition;
            Assignment = assignment;
            RejectCode = rejectCode;
        }

        public static RuntimeTickInputUnitConsumption Consumed(RuntimeTickInputServerAssignment assignment)
        {
            if (!assignment.IsValid)
                throw new ArgumentException("Consumed input requires a valid server assignment.", nameof(assignment));
            return new RuntimeTickInputUnitConsumption(assignment.Unit, RuntimeTickInputUnitDisposition.Consumed, assignment, RuntimeCommandRejectCode.None);
        }

        public static RuntimeTickInputUnitConsumption Rejected(RuntimeTickInputUnitIdentity unit, RuntimeCommandRejectCode rejectCode)
        {
            if (!unit.IsValid || !RuntimeTickInputCanonical.IsRejectCode(rejectCode))
                throw new ArgumentException("Rejected input requires an exact unit and known non-success rejection code.");
            return new RuntimeTickInputUnitConsumption(unit, RuntimeTickInputUnitDisposition.Rejected, default, rejectCode);
        }
    }

    /// <summary>Coverage reflected by this completed sample, not permission to retire prediction before the sample is applied.</summary>
    public class RuntimeTickInputConsumptionProof
    {
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly RuntimeCoherentSampleBoundary Boundary;
        public readonly ulong CoveredThrough;
        public readonly IReadOnlyList<RuntimeTickInputUnitConsumption> SparseStatuses;
        public readonly string ProofHash;

        public RuntimeTickInputConsumptionProof(RuntimeTickInputBindingIdentity binding, RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, ulong coveredThrough, IReadOnlyList<RuntimeTickInputUnitConsumption> sparseStatuses = null)
        {
            if (!binding.IsValid || !sample.IsValid || !boundary.IsValid || binding.SessionId != sample.Stream.SessionId)
                throw new ArgumentException("Input consumption proof requires a binding and completed sample from the same session.");
            Binding = binding;
            Sample = sample;
            Boundary = boundary;
            CoveredThrough = coveredThrough;
            var copy = new RuntimeTickInputUnitConsumption[sparseStatuses?.Count ?? 0];
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = sparseStatuses[i];
            }
            Array.Sort(copy, (first, second) => first.Unit.Sequence.CompareTo(second.Unit.Sequence));
            for (var i = 0; i < copy.Length; i++)
            {
                var value = copy[i];
                if (!value.IsValid || !value.Unit.Binding.Equals(binding) || value.Unit.Sequence <= coveredThrough || (i > 0 && copy[i - 1].Unit.Sequence == value.Unit.Sequence))
                    throw new ArgumentException("Sparse consumption statuses require unique exact-binding units above the covered prefix.", nameof(sparseStatuses));
                if (value.Disposition == RuntimeTickInputUnitDisposition.Consumed && !value.Assignment.IsCoveredBy(boundary))
                    throw new ArgumentException("Consumed input assignment is not covered by the sample's clock and completed boundary.", nameof(sparseStatuses));
            }
            SparseStatuses = Array.AsReadOnly(copy);
            ProofHash = RuntimeTickInputCanonical.Hash(this);
        }

        public bool Covers(RuntimeTickInputUnitIdentity unit)
        {
            if (!unit.IsValid || !Binding.Equals(unit.Binding))
                return false;
            return unit.Sequence <= CoveredThrough || TryGetSparseStatus(unit, out _);
        }

        public bool TryGetSparseStatus(RuntimeTickInputUnitIdentity unit, out RuntimeTickInputUnitConsumption status)
        {
            status = default;
            if (!unit.IsValid || !Binding.Equals(unit.Binding))
                return false;
            var low = 0;
            var high = SparseStatuses.Count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var candidate = SparseStatuses[middle];
                if (candidate.Unit.Sequence == unit.Sequence)
                {
                    status = candidate;
                    return true;
                }
                if (candidate.Unit.Sequence < unit.Sequence)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return false;
        }
    }

    /// <summary>Routes the existing final receipt to one unit lifetime. Receipt success and its Store revisions are not sample application.</summary>
    public class RuntimeTickInputReceiptEnvelope
    {
        private readonly RuntimeInputReceipt _receipt;
        public readonly RuntimeTickInputUnitIdentity Unit;
        public bool Accepted => _receipt.Accepted;
        public RuntimeCommandRejectCode RejectCode => _receipt.RejectCode;
        public RuntimeInputReceipt Receipt => new(_receipt.InputSequence, _receipt.CommittedThrough, _receipt.RejectCode, _receipt.Stores);

        public RuntimeTickInputReceiptEnvelope(RuntimeTickInputUnitIdentity unit, RuntimeInputReceipt receipt)
        {
            if (!unit.IsValid || receipt.InputSequence != unit.Sequence || (receipt.RejectCode != RuntimeCommandRejectCode.None && !RuntimeTickInputCanonical.IsRejectCode(receipt.RejectCode)))
                throw new ArgumentException("A final receipt envelope requires a matching exact unit sequence and valid receipt.");
            Unit = unit;
            _receipt = new RuntimeInputReceipt(receipt.InputSequence, receipt.CommittedThrough, receipt.RejectCode, receipt.Stores);
        }
    }

    public static class RuntimeTickInputCanonical
    {
        public const uint PROOF_FORMAT_VERSION = 1;

        public static bool IsRejectCode(RuntimeCommandRejectCode code) => code >= RuntimeCommandRejectCode.SessionNotReady && code <= RuntimeCommandRejectCode.HandlerFailed;

        public static int FindSequence(IReadOnlyList<ulong> values, ulong sequence)
        {
            var low = 0;
            var high = values.Count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                if (values[middle] == sequence)
                    return middle;
                if (values[middle] < sequence)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return -1;
        }

        public static string Hash(RuntimeTickInputConsumptionProof proof)
        {
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(PROOF_FORMAT_VERSION);
            WriteBinding(writer, proof.Binding);
            RuntimeCoherentSampleCanonical.WriteSample(writer, proof.Sample);
            writer.WriteUInt64(proof.Boundary.ClockId);
            writer.WriteUInt64(proof.Boundary.ClockIncarnation);
            writer.WriteUInt32(proof.Boundary.ConfigurationVersion);
            writer.WriteUInt64(proof.Boundary.CompletedTick);
            writer.WriteUInt64(proof.CoveredThrough);
            writer.WriteUInt32((uint)proof.SparseStatuses.Count);
            for (var i = 0; i < proof.SparseStatuses.Count; i++)
            {
                var status = proof.SparseStatuses[i];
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
            return RuntimeCoherentSampleCanonical.Hash(writer);
        }

        public static void WriteBinding(CanonicalPatchBinaryWriter writer, RuntimeTickInputBindingIdentity binding)
        {
            writer.WriteUInt64(binding.SessionId);
            writer.WriteUInt64(binding.StreamId);
            writer.WriteUInt64(binding.StreamEpoch);
            writer.WriteUInt64(binding.RegistrationEpoch);
            RuntimeCoherentSampleCanonical.WriteStore(writer, binding.Actor.Store);
            writer.WriteInt64(binding.Actor.ObjectId);
            writer.WriteUInt64(binding.ActorIncarnation);
        }
    }
}
