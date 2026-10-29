using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using Unity.Mathematics;
using UnityEngine;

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
            if (!Enum.IsDefined(typeof(RuntimeInputConsumptionKind), kind))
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

    /// <summary>Cold registration validation using the same field discovery and codec metadata as canonical schemas.</summary>
    public static class RuntimeInputConsumptionValidation
    {
        public static void Validate(RuntimeComponentPatchCodec codec, RuntimeInputConsumptionSchema consumption)
        {
            var roots = RuntimePatchSerializableFieldDiscovery.Collect(codec.ComponentRuntimeType);
            if (roots.Count != codec.FieldCount)
                throw new ArgumentException("Input consumption requires complete canonical field metadata from its command codec.", nameof(codec));
            var leaves = new List<RuntimeInputFieldPath>();
            for (var i = 0; i < roots.Count; i++)
            {
                if (!codec.TryGetFieldInfo((uint)i, out var field) || field == null || !field.Equals(roots[i]))
                    throw new ArgumentException("Input consumption requires canonical field metadata from its command codec.", nameof(codec));
                CollectLeaves(field.FieldType, new[] { (uint)i }, leaves);
            }
            var selected = consumption.SharedFields.Concat(consumption.Units.SelectMany(value => value.Fields)).ToArray();
            foreach (var path in selected)
            {
                if (!leaves.Any(leaf => Covers(path, leaf)))
                    throw new ArgumentException("Input consumption selects a path outside its command's exact serialized schema.", nameof(consumption));
            }
            foreach (var leaf in leaves)
            {
                if (!selected.Any(path => Covers(path, leaf)))
                    throw new ArgumentException("Input consumption must cover every serialized command field with shared or executable semantics.", nameof(consumption));
            }
        }

        private static bool Covers(RuntimeInputFieldPath path, RuntimeInputFieldPath leaf) => path.Segments.Count <= leaf.Segments.Count && RuntimeInputFieldPath.Overlaps(path, leaf);

        private static void CollectLeaves(Type type, uint[] path, List<RuntimeInputFieldPath> leaves)
        {
            if (!type.IsValueType || type.IsPrimitive || type.IsEnum || type == typeof(int2) || type == typeof(float2) || type == typeof(Vector2Int) || type == typeof(RuntimeInstance) || type == typeof(Hash128))
            {
                leaves.Add(new RuntimeInputFieldPath(path));
                return;
            }
            var fields = RuntimePatchSerializableFieldDiscovery.Collect(type);
            if (fields.Count == 0)
                throw new ArgumentException("An input value struct requires its complete serialized field schema.", nameof(type));
            for (var i = 0; i < fields.Count; i++)
            {
                CollectLeaves(fields[i].FieldType, path.Concat(new[] { (uint)i }).ToArray(), leaves);
            }
        }
    }
}
