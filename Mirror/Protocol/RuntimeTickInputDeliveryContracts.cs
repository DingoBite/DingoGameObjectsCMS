using System;
using System.Collections.Generic;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Unity.Collections;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>One produced unit and its required causal predecessor. Continuous units have no required predecessor.</summary>
    public readonly struct RuntimeTickInputWireUnit
    {
        public readonly RuntimeTickInputUnitDescriptor Descriptor;
        public readonly ulong PreviousRequiredUnitSequence;

        public RuntimeTickInputWireUnit(RuntimeTickInputUnitDescriptor descriptor, ulong previousRequiredUnitSequence)
        {
            if (!descriptor.IsValid || previousRequiredUnitSequence >= descriptor.Unit.Sequence)
                throw new ArgumentException("An input unit requires valid provenance and an earlier required predecessor.");
            Descriptor = descriptor;
            PreviousRequiredUnitSequence = previousRequiredUnitSequence;
        }
    }

    /// <summary>Freezes the single generated command encoding across retransmissions. Only Units are eligible for execution.</summary>
    public class RuntimeTickInputOriginBundle
    {
        private readonly byte[] _payload;
        public readonly RuntimeTickInputOriginIdentity Origin;
        public readonly ulong ClientTick;
        public readonly ulong FirstUnitSequence;
        public readonly ulong LastUnitSequence;
        public readonly IReadOnlyList<RuntimeTickInputWireUnit> Units;
        public byte[] Payload => (byte[])_payload.Clone();
        public int PayloadLength => _payload.Length;

        public RuntimeTickInputOriginBundle(RuntimeTickInputOriginIdentity origin, ulong clientTick, byte[] commandPayload, IReadOnlyList<RuntimeTickInputWireUnit> units, ulong firstUnitSequence = 0, ulong lastUnitSequence = 0) : this(origin, clientTick, commandPayload, units, firstUnitSequence, lastUnitSequence, true) { }

        private RuntimeTickInputOriginBundle(RuntimeTickInputOriginIdentity origin, ulong clientTick, byte[] commandPayload, IReadOnlyList<RuntimeTickInputWireUnit> units, ulong firstUnitSequence, ulong lastUnitSequence, bool copyPayload)
        {
            if (!origin.IsValid || commandPayload == null || commandPayload.Length > RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES || units == null || units.Count == 0 || units.Count > RuntimeTickInputPacketCodec.MAX_UNITS)
                throw new ArgumentException("A command origin requires bounded canonical data and produced units.");
            var copy = new RuntimeTickInputWireUnit[units.Count];
            var sequences = copy.Length > 1 ? new HashSet<ulong>() : null;
            var groups = copy.Length > 1 ? new HashSet<uint>() : null;
            var minimum = ulong.MaxValue;
            ulong maximum = 0;
            for (var i = 0; i < copy.Length; i++)
            {
                var unit = units[i];
                if (!unit.Descriptor.IsValid || !unit.Descriptor.Origin.Equals(origin) || unit.Descriptor.ClientTick != clientTick || sequences != null && !sequences.Add(unit.Descriptor.Unit.Sequence) || groups != null && !groups.Add(unit.Descriptor.GroupId))
                    throw new ArgumentException("Origin units must have unique identities/groups and exactly match the original command provenance.");
                copy[i] = unit;
                minimum = Math.Min(minimum, unit.Descriptor.Unit.Sequence);
                maximum = Math.Max(maximum, unit.Descriptor.Unit.Sequence);
            }
            if (firstUnitSequence == 0 && lastUnitSequence == 0)
            {
                firstUnitSequence = minimum;
                lastUnitSequence = maximum;
            }
            if (firstUnitSequence == 0 || firstUnitSequence > minimum || lastUnitSequence < maximum || lastUnitSequence < firstUnitSequence || lastUnitSequence - firstUnitSequence >= RuntimeTickInputPacketCodec.MAX_UNITS)
                throw new ArgumentException("Origin units must belong to the bounded exact range issued by the original submission.");
            Origin = origin;
            ClientTick = clientTick;
            FirstUnitSequence = firstUnitSequence;
            LastUnitSequence = lastUnitSequence;
            _payload = copyPayload ? (byte[])commandPayload.Clone() : commandPayload;
            Units = Array.AsReadOnly(copy);
        }

        /// <summary>Freezes another validated carried-unit selection over this immutable original payload and issued range.</summary>
        public RuntimeTickInputOriginBundle WithUnits(IReadOnlyList<RuntimeTickInputWireUnit> units) => new(Origin, ClientTick, _payload, units, FirstUnitSequence, LastUnitSequence, false);

        /// <summary>Writes the length-prefixed canonical payload without exposing its owned bytes.</summary>
        public void WritePayloadTo(CanonicalPatchBinaryWriter writer)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));
            writer.WriteBytes(_payload);
        }
    }

    /// <summary>A bounded carrier. Packet order is not logical input order and never proves consumption.</summary>
    public class RuntimeTickInputPacket
    {
        private readonly int _encodedBytes;
        public readonly RuntimeTickInputPacketIdentity Identity;
        public readonly uint CommandTypeId;
        public readonly ulong ProducedThrough;
        public readonly ulong RequiredFrontier;
        public readonly IReadOnlyList<RuntimeTickInputOriginBundle> Origins;
        public int EncodedBytes => _encodedBytes;

        public RuntimeTickInputPacket(RuntimeTickInputPacketIdentity identity, uint commandTypeId, ulong producedThrough, ulong requiredFrontier, IReadOnlyList<RuntimeTickInputOriginBundle> origins)
        {
            if (!identity.IsValid || commandTypeId == 0 || producedThrough == 0 || requiredFrontier > producedThrough || origins == null || origins.Count == 0 || origins.Count > RuntimeTickInputPacketCodec.MAX_ORIGINS)
                throw new ArgumentException("An input packet requires a binding, produced frontier and bounded origins.");
            var copy = new RuntimeTickInputOriginBundle[origins.Count];
            var originIds = copy.Length > 1 ? new HashSet<ulong>() : null;
            var unitIds = copy.Length > 1 ? new HashSet<ulong>() : null;
            var unitCount = 0;
            for (var i = 0; i < copy.Length; i++)
            {
                var origin = origins[i];
                if (origin == null || !origin.Origin.Binding.Equals(identity.Binding) || originIds != null && !originIds.Add(origin.Origin.Sequence))
                    throw new ArgumentException("Packet origins require unique identities in the exact binding.");
                if (origin.LastUnitSequence > producedThrough)
                    throw new ArgumentException("An origin range cannot exceed the produced frontier.");
                for (var previous = 0; previous < i; previous++)
                {
                    if ((copy[previous].Origin.Sequence < origin.Origin.Sequence && copy[previous].LastUnitSequence >= origin.FirstUnitSequence) || (copy[previous].Origin.Sequence > origin.Origin.Sequence && copy[previous].FirstUnitSequence <= origin.LastUnitSequence))
                        throw new ArgumentException("Original submissions require disjoint unit ranges in origin order.");
                }
                foreach (var unit in origin.Units)
                {
                    // A single immutable origin already owns a validated unique unit set.
                    if (unit.Descriptor.Unit.Sequence > producedThrough || unitIds != null && !unitIds.Add(unit.Descriptor.Unit.Sequence) || ++unitCount > RuntimeTickInputPacketCodec.MAX_UNITS)
                        throw new ArgumentException("Packet units exceed the produced frontier or bounded unique unit count.");
                }
                copy[i] = origin;
            }
            Identity = identity;
            CommandTypeId = commandTypeId;
            ProducedThrough = producedThrough;
            RequiredFrontier = requiredFrontier;
            Origins = Array.AsReadOnly(copy);
            _encodedBytes = RuntimeTickInputPacketCodec.Measure(this);
            if (EncodedBytes > RuntimeTickInputPacketCodec.MAX_BYTES)
                throw new ArgumentException("Input packet exceeds the protocol framing budget.");
        }
    }

    /// <summary>SDK framing around generated GRC bytes. Counts are checked before allocation, including malformed datagrams.</summary>
    public static class RuntimeTickInputPacketCodec
    {
        public const uint FORMAT_VERSION = 1;
        public const int MAX_ORIGINS = 256;
        public const int MAX_UNITS = 1024;
        public const int MAX_BYTES = 64 * 1024;
        private const int UNIT_BYTES = 20;

        public static int Measure(RuntimeTickInputPacket packet)
        {
            var bytes = MeasureHeader(packet.Identity.Binding);
            foreach (var origin in packet.Origins)
            {
                bytes = checked(bytes + MeasureOrigin(origin.PayloadLength, origin.Units.Count));
            }
            return bytes;
        }

        /// <summary>Exact framing size for one additional carried unit. Packet constructors still validate provenance, ranges and limits.</summary>
        public static int MeasureWithAdditionalUnit(RuntimeTickInputPacket packet, RuntimeTickInputOriginIdentity origin, int payloadLength)
        {
            if (!origin.IsValid || payloadLength < 0 || payloadLength > RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES || packet != null && !packet.Identity.Binding.Equals(origin.Binding))
                throw new ArgumentException("Prospective input sizing requires an exact binding and bounded original payload.");
            if (packet == null)
                return checked(MeasureHeader(origin.Binding) + MeasureOrigin(payloadLength, 1));
            foreach (var existing in packet.Origins)
            {
                if (!existing.Origin.Equals(origin))
                    continue;
                if (existing.PayloadLength != payloadLength)
                    throw new ArgumentException("A carried origin cannot change its original payload size.");
                return checked(packet.EncodedBytes + UNIT_BYTES);
            }
            return checked(packet.EncodedBytes + MeasureOrigin(payloadLength, 1));
        }

        private static int MeasureHeader(RuntimeTickInputBindingIdentity binding) => 4 + 32 + 4 + Encoding.UTF8.GetByteCount(binding.Actor.Store.StoreId.ToString()) + 4 + 8 + 8 + 8 + 4 + 8 + 8 + 4;
        private static int MeasureOrigin(int payloadLength, int unitCount) => checked(8 + 8 + 8 + 8 + 4 + payloadLength + 4 + unitCount * UNIT_BYTES);

        public static byte[] Encode(RuntimeTickInputPacket packet)
        {
            if (packet == null)
                throw new ArgumentNullException(nameof(packet));
            using var writer = new CanonicalPatchBinaryWriter(packet.EncodedBytes);
            writer.WriteUInt32(FORMAT_VERSION);
            RuntimeTickInputCanonical.WriteBinding(writer, packet.Identity.Binding);
            writer.WriteUInt64(packet.Identity.Sequence);
            writer.WriteUInt32(packet.CommandTypeId);
            writer.WriteUInt64(packet.ProducedThrough);
            writer.WriteUInt64(packet.RequiredFrontier);
            writer.WriteInt32(packet.Origins.Count);
            foreach (var origin in packet.Origins)
            {
                writer.WriteUInt64(origin.Origin.Sequence);
                writer.WriteUInt64(origin.ClientTick);
                writer.WriteUInt64(origin.FirstUnitSequence);
                writer.WriteUInt64(origin.LastUnitSequence);
                origin.WritePayloadTo(writer);
                writer.WriteInt32(origin.Units.Count);
                foreach (var unit in origin.Units)
                {
                    writer.WriteUInt64(unit.Descriptor.Unit.Sequence);
                    writer.WriteUInt32(unit.Descriptor.GroupId);
                    writer.WriteUInt64(unit.PreviousRequiredUnitSequence);
                }
            }
            return writer.ToArray();
        }

        public static RuntimeTickInputPacket Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length > MAX_BYTES)
                throw new FormatException("Input packet exceeds the protocol framing budget.");
            var reader = new CanonicalPatchBinaryReader(bytes);
            if (reader.ReadUInt32() != FORMAT_VERSION)
                throw new FormatException("Unknown tick input packet format.");
            var binding = ReadBinding(reader);
            var identity = new RuntimeTickInputPacketIdentity(binding, reader.ReadUInt64());
            var typeId = reader.ReadUInt32();
            var produced = reader.ReadUInt64();
            var required = reader.ReadUInt64();
            var originCount = ReadCount(reader, MAX_ORIGINS, 40);
            var origins = new RuntimeTickInputOriginBundle[originCount];
            var totalUnits = 0;
            for (var i = 0; i < origins.Length; i++)
            {
                var origin = new RuntimeTickInputOriginIdentity(binding, reader.ReadUInt64());
                var tick = reader.ReadUInt64();
                var first = reader.ReadUInt64();
                var last = reader.ReadUInt64();
                if (first == 0 || last < first)
                    throw new FormatException("Wire origin requires its explicit original unit range.");
                var payload = reader.ReadBytes(RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES, "tick input command");
                var unitCount = ReadCount(reader, MAX_UNITS - totalUnits, UNIT_BYTES);
                totalUnits += unitCount;
                var units = new RuntimeTickInputWireUnit[unitCount];
                for (var j = 0; j < units.Length; j++)
                {
                    var sequence = reader.ReadUInt64();
                    var group = reader.ReadUInt32();
                    var previous = reader.ReadUInt64();
                    units[j] = new RuntimeTickInputWireUnit(new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(binding, sequence), origin, group, tick), previous);
                }
                origins[i] = new RuntimeTickInputOriginBundle(origin, tick, payload, units, first, last);
            }
            reader.RequireEnd();
            return new RuntimeTickInputPacket(identity, typeId, produced, required, origins);
        }

        public static RuntimeTickInputBindingIdentity ReadBinding(CanonicalPatchBinaryReader reader)
        {
            var session = reader.ReadUInt64();
            var stream = reader.ReadUInt64();
            var epoch = reader.ReadUInt64();
            var registration = reader.ReadUInt64();
            var nameBytes = reader.ReadBytes(29, "Store identity");
            if (nameBytes == null)
                throw new FormatException("Input binding requires a Store identity.");
            var storeId = new FixedString32Bytes(new UTF8Encoding(false, true).GetString(nameBytes));
            var store = new NetStoreRef(storeId, reader.ReadUInt32());
            var actor = new NetObjectRef(store, reader.ReadInt64());
            return new RuntimeTickInputBindingIdentity(session, stream, epoch, registration, actor, reader.ReadUInt64());
        }

        public static int ReadCount(CanonicalPatchBinaryReader reader, int maximum, int minimumElementBytes)
        {
            var count = reader.ReadInt32();
            if (count <= 0 || count > maximum || count > (reader.Length - reader.Position) / minimumElementBytes)
                throw new FormatException("Input framing count exceeds the bounded available content.");
            return count;
        }
    }
}
