using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    /// <summary>
    /// Declared conservative accounting for retained schema graphs, independent of CLR architecture.
    /// Generated inline charges cover all instance field slots, including excluded/private fields,
    /// inherited storage and declared layout extents. Only schema references contribute owned graphs;
    /// excluded references contribute their slots without traversing runtime-owned allocations.
    /// Charges are not measured GC sizes, process memory or temporary allocations during capture.
    /// Shared immutable strings are charged for each schema reference. Lists reserve twice their count,
    /// at least four slots when nonempty, to cover backing-array growth. Callers account the owned clone
    /// after preparation because canonical patch cloning can normalize the original graph.
    /// </summary>
    public static class RuntimeSchemaValueMemory
    {
        public const long OBJECT_BYTES = 64;
        public const long ARRAY_BYTES = 64;
        public const long LIST_BYTES = 64;
        public const long REFERENCE_BYTES = 8;
        public const long ALIGNMENT_BYTES = 8;
        public const long RUNTIME_INSTANCE_BYTES = 64;

        public static long Align(long bytes)
        {
            if (bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            return checked((bytes + ALIGNMENT_BYTES - 1) / ALIGNMENT_BYTES * ALIGNMENT_BYTES);
        }

        public static long StringBytes(string value)
        {
            return value == null ? 0 : checked(OBJECT_BYTES + Align(checked((value.Length + 1L) * sizeof(char))));
        }

        public static long ArrayBytes(long elementCount, long elementBytes)
        {
            if (elementCount < 0)
                throw new ArgumentOutOfRangeException(nameof(elementCount));
            if (elementBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(elementBytes));
            return checked(ARRAY_BYTES + Align(checked(elementCount * elementBytes)));
        }

        public static long ListBytes(int elementCount, long elementBytes)
        {
            if (elementCount < 0)
                throw new ArgumentOutOfRangeException(nameof(elementCount));
            var capacity = elementCount == 0 ? 0 : Math.Max(4L, checked(elementCount * 2L));
            return checked(LIST_BYTES + ArrayBytes(capacity, elementBytes));
        }

        public static long RuntimeObjectPatchBytes(RuntimeObjectPatch value)
        {
            if (value == null)
                return 0;
            var bytes = checked(OBJECT_BYTES + 3L * REFERENCE_BYTES + StringBytes(value.SchemaHash) + ListBytes(value.Components?.Count ?? 0, REFERENCE_BYTES));
            if (value.Components == null)
                return bytes;
            for (var index = 0; index < value.Components.Count; index++)
            {
                bytes = checked(bytes + ComponentPatchBytes(value.Components[index]));
            }
            return bytes;
        }

        private static long ComponentPatchBytes(ComponentPatch value)
        {
            if (value == null)
                return 0;
            var bytes = checked(OBJECT_BYTES + 5L * REFERENCE_BYTES + PayloadBytes(value.Payload) + StringBytes(value.CanonicalJson) + ListBytes(value.Fields?.Count ?? 0, REFERENCE_BYTES));
            if (value.Fields == null)
                return bytes;
            for (var index = 0; index < value.Fields.Count; index++)
            {
                bytes = checked(bytes + FieldPatchBytes(value.Fields[index]));
            }
            return bytes;
        }

        private static long FieldPatchBytes(FieldPatch value)
        {
            return value == null ? 0 : checked(OBJECT_BYTES + 4L * REFERENCE_BYTES + PayloadBytes(value.Payload) + StringBytes(value.CanonicalJson));
        }

        private static long PayloadBytes(byte[] value)
        {
            return value == null ? 0 : ArrayBytes(value.LongLength, sizeof(byte));
        }
    }
}
