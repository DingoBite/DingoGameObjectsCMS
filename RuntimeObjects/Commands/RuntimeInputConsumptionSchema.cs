using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.RuntimeObjects.Commands
{
    public enum RuntimeInputConsumptionKind : byte { Continuous = 1, OrderedTransition = 2 }

    /// <summary>A numeric path in the exact generated command layout. Collections are atomic path leaves.</summary>
    public class RuntimeInputFieldPath
    {
        public readonly IReadOnlyList<uint> Segments;

        public RuntimeInputFieldPath(params uint[] segments)
        {
            if (segments == null || segments.Length == 0)
                throw new ArgumentException("An input field path requires at least one segment.", nameof(segments));
            Segments = Array.AsReadOnly((uint[])segments.Clone());
        }

        public static int Compare(RuntimeInputFieldPath first, RuntimeInputFieldPath second)
        {
            var count = Math.Min(first.Segments.Count, second.Segments.Count);
            for (var i = 0; i < count; i++)
            {
                var comparison = first.Segments[i].CompareTo(second.Segments[i]);
                if (comparison != 0)
                    return comparison;
            }
            return first.Segments.Count.CompareTo(second.Segments.Count);
        }

        public static bool Overlaps(RuntimeInputFieldPath first, RuntimeInputFieldPath second)
        {
            var count = Math.Min(first.Segments.Count, second.Segments.Count);
            for (var i = 0; i < count; i++)
            {
                if (first.Segments[i] != second.Segments[i])
                    return false;
            }
            return true;
        }
    }

    /// <summary>One atomic, independently correlated unit. An ordered collection retains all original elements.</summary>
    public class RuntimeInputUnitSchema
    {
        // Schema group identity within the exact consumption catalog, distinct from a submitted request sequence.
        public readonly uint UnitId;
        public readonly RuntimeInputConsumptionKind Kind;
        public readonly IReadOnlyList<RuntimeInputFieldPath> Fields;

        public RuntimeInputUnitSchema(uint unitId, RuntimeInputConsumptionKind kind, params RuntimeInputFieldPath[] fields)
        {
            if (unitId == 0)
                throw new ArgumentOutOfRangeException(nameof(unitId));
            if (kind != RuntimeInputConsumptionKind.Continuous && kind != RuntimeInputConsumptionKind.OrderedTransition)
                throw new ArgumentOutOfRangeException(nameof(kind));
            UnitId = unitId;
            Kind = kind;
            Fields = RuntimeInputConsumptionSchema.OwnFields(fields, requireFields: kind == RuntimeInputConsumptionKind.Continuous);
        }
    }

    /// <summary>Consumption semantics alongside one existing command codec; contains no live requests or executors.</summary>
    public class RuntimeInputConsumptionSchema
    {
        public readonly uint TypeId;
        public readonly int CommandVersion;
        public readonly string CommandLayoutHash;
        public readonly IReadOnlyList<RuntimeInputFieldPath> SharedFields;
        public readonly IReadOnlyList<RuntimeInputUnitSchema> Units;

        public RuntimeInputConsumptionSchema(uint typeId, int commandVersion, string commandLayoutHash, RuntimeInputFieldPath[] sharedFields, params RuntimeInputUnitSchema[] units)
        {
            var command = new RuntimeCommandSchemaDescriptor(typeId, commandVersion, commandLayoutHash);
            if (units == null || units.Length == 0 || units.Any(value => value == null))
                throw new ArgumentException("An input consumption schema requires non-null executable units.", nameof(units));
            var ordered = units.OrderBy(value => value.UnitId).ToArray();
            for (var i = 1; i < ordered.Length; i++)
            {
                if (ordered[i - 1].UnitId == ordered[i].UnitId)
                    throw new ArgumentException("Input unit identities must be unique within a command schema.", nameof(units));
            }
            if (ordered.Count(value => value.Fields.Count == 0) > 1)
                throw new ArgumentException("A command can declare only one fieldless ordered occurrence.", nameof(units));
            SharedFields = OwnFields(sharedFields, requireFields: false);
            var allFields = SharedFields.Concat(ordered.SelectMany(value => value.Fields)).ToArray();
            OwnFields(allFields, requireFields: false);
            TypeId = command.TypeId;
            CommandVersion = command.Version;
            CommandLayoutHash = command.LayoutHash;
            Units = Array.AsReadOnly(ordered);
        }

        public static IReadOnlyList<RuntimeInputFieldPath> OwnFields(RuntimeInputFieldPath[] fields, bool requireFields)
        {
            if (fields == null || requireFields && fields.Length == 0 || fields.Any(value => value == null))
                throw new ArgumentException("Input fields must contain valid non-overlapping paths.", nameof(fields));
            var ordered = fields.Select(value => new RuntimeInputFieldPath(value.Segments.ToArray())).ToArray();
            Array.Sort(ordered, RuntimeInputFieldPath.Compare);
            for (var i = 1; i < ordered.Length; i++)
            {
                if (RuntimeInputFieldPath.Overlaps(ordered[i - 1], ordered[i]))
                    throw new ArgumentException("Input fields cannot overlap or select both a value and its descendant.", nameof(fields));
            }
            return Array.AsReadOnly(ordered);
        }
    }

    public static class RuntimeInputConsumptionCatalog
    {
        public const uint FORMAT_VERSION = 1;

        public static string CalculateHash(IEnumerable<RuntimeInputConsumptionSchema> schemas)
        {
            if (schemas == null)
                throw new ArgumentNullException(nameof(schemas));
            var entries = schemas.ToArray();
            if (entries.Any(value => value == null))
                throw new ArgumentException("An input consumption catalog cannot contain null schemas.", nameof(schemas));
            Array.Sort(entries, (first, second) => first.TypeId.CompareTo(second.TypeId));
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(FORMAT_VERSION);
            writer.WriteInt32(entries.Length);
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (i > 0 && entries[i - 1].TypeId == entry.TypeId)
                    throw new ArgumentException("An input consumption catalog contains duplicate command identities.", nameof(schemas));
                writer.WriteUInt32(entry.TypeId);
                writer.WriteInt32(entry.CommandVersion);
                writer.WriteString(entry.CommandLayoutHash);
                WriteFields(writer, entry.SharedFields);
                writer.WriteInt32(entry.Units.Count);
                foreach (var unit in entry.Units)
                {
                    writer.WriteUInt32(unit.UnitId);
                    writer.WriteByte((byte)unit.Kind);
                    WriteFields(writer, unit.Fields);
                }
            }
            return RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(writer.ToArray()));
        }

        private static void WriteFields(CanonicalPatchBinaryWriter writer, IReadOnlyList<RuntimeInputFieldPath> fields)
        {
            writer.WriteInt32(fields.Count);
            foreach (var field in fields)
            {
                writer.WriteInt32(field.Segments.Count);
                foreach (var segment in field.Segments)
                {
                    writer.WriteUInt32(segment);
                }
            }
        }
    }

    /// <summary>Cold registration validation over the codec's frozen numeric schema; no CLR member discovery.</summary>
    public static class RuntimeInputConsumptionValidation
    {
        public static void Validate(RuntimeComponentPatchCodec codec, RuntimeInputConsumptionSchema consumption)
        {
            if (codec == null)
                throw new ArgumentNullException(nameof(codec));
            if (consumption == null)
                throw new ArgumentNullException(nameof(consumption));
            var schema = codec.FieldSchema;
            if (schema == null || schema.ComponentRuntimeType != codec.ComponentRuntimeType || (uint)schema.RootFieldIds.Count != codec.FieldCount)
                throw new ArgumentException("Input consumption requires a complete exact numeric field schema from its command codec.", nameof(codec));
            for (var i = 0; i < schema.RootFieldIds.Count; i++)
            {
                // Command field paths retain the existing dense canonical root ordinals.
                if (schema.RootFieldIds[i] != (uint)i || !codec.HasField(schema.RootFieldIds[i]))
                    throw new ArgumentException("Input consumption requires the command's complete canonical root field identities.", nameof(codec));
            }
            ValidateSelections(consumption.SharedFields, schema.LeafPaths, nameof(consumption));
            for (var i = 0; i < consumption.Units.Count; i++)
            {
                ValidateSelections(consumption.Units[i].Fields, schema.LeafPaths, nameof(consumption));
            }
            for (var i = 0; i < schema.LeafPaths.Count; i++)
            {
                var leaf = schema.LeafPaths[i];
                var covered = HasCoveringField(consumption.SharedFields, leaf);
                for (var unit = 0; !covered && unit < consumption.Units.Count; unit++)
                {
                    covered = HasCoveringField(consumption.Units[unit].Fields, leaf);
                }
                if (!covered)
                    throw new ArgumentException("Input consumption must cover every serialized command field with shared or executable semantics.", nameof(consumption));
            }
        }

        private static void ValidateSelections(IReadOnlyList<RuntimeInputFieldPath> fields, IReadOnlyList<IReadOnlyList<uint>> leaves, string parameterName)
        {
            for (var field = 0; field < fields.Count; field++)
            {
                var known = false;
                for (var leaf = 0; !known && leaf < leaves.Count; leaf++)
                {
                    known = Covers(fields[field].Segments, leaves[leaf]);
                }
                if (!known)
                    throw new ArgumentException("Input consumption selects a path outside its command's exact serialized schema.", parameterName);
            }
        }

        private static bool HasCoveringField(IReadOnlyList<RuntimeInputFieldPath> fields, IReadOnlyList<uint> leaf)
        {
            for (var field = 0; field < fields.Count; field++)
            {
                if (Covers(fields[field].Segments, leaf))
                    return true;
            }
            return false;
        }

        private static bool Covers(IReadOnlyList<uint> path, IReadOnlyList<uint> leaf)
        {
            if (path.Count > leaf.Count)
                return false;
            for (var i = 0; i < path.Count; i++)
            {
                if (path[i] != leaf[i])
                    return false;
            }
            return true;
        }
    }
}
