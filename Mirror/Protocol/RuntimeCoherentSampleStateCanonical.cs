using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Unity.Profiling;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Canonical decoded values and explicit presence; transport identity, tick and dependency revisions belong to the manifest.</summary>
    public static class RuntimeCoherentSampleStateCanonical
    {
        public const uint FORMAT_VERSION = 1;
        private static readonly ProfilerMarker HASH_MARKER = new("DingoCMS.CoherentSample.CanonicalHash");

        /// <summary>Declared conservative working graph for schema copies, canonical buffers and hashing, not measured GC bytes.</summary>
        public static long EstimateWorkspace(IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            var bytes = checked(4096L + objects.Count * 128L + values.Count * 128L);
            foreach (var value in values)
            {
                bytes = checked(bytes + (value.Values?.EstimatedBytes ?? 0) * 8L);
            }
            return bytes;
        }

        public static string CalculateHash(RuntimePatchCodecRegistry registry, RuntimePatchCodecContext context, RuntimeCoherentSampleManifest manifest, IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            using var marker = HASH_MARKER.Auto();
            if (manifest == null || values == null || manifest.Components.Count != values.Count)
                throw new ArgumentException("Canonical sample values must cover every explicit selected component slot.");
            if (registry == null || context == null)
                throw new ArgumentNullException("Canonical sample hashing requires codecs and reference interpretation.");
            var sorted = CopyValues(values);
            for (var i = 0; i < sorted.Length; i++)
            {
                if (!SamePresence(sorted[i].Slot, manifest.Components[i]))
                    throw new ArgumentException("Canonical sample values differ from the manifest's exact component presence.");
            }
            // The immutable manifest already owns canonical object ordering. Values are sorted once above.
            return CalculateSortedHash(registry, context, manifest.Objects, sorted);
        }

        public static string CalculateHash(RuntimePatchCodecRegistry registry, RuntimePatchCodecContext context, IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            using var marker = HASH_MARKER.Auto();
            if (registry == null || context == null || objects == null || values == null)
                throw new ArgumentNullException("Canonical sample hashing requires codecs, reference interpretation and explicit immutable values.");
            var sortedObjects = new RuntimeCoherentObjectPresence[objects.Count];
            var ordered = true;
            for (var i = 0; i < sortedObjects.Length; i++)
            {
                sortedObjects[i] = objects[i];
                if (i > 0 && CompareObjects(sortedObjects[i - 1], sortedObjects[i]) > 0)
                    ordered = false;
            }
            if (!ordered)
                Array.Sort(sortedObjects, CompareObjects);
            return CalculateSortedHash(registry, context, sortedObjects, CopyValues(values));
        }

        private static string CalculateSortedHash(RuntimePatchCodecRegistry registry, RuntimePatchCodecContext context, IReadOnlyList<RuntimeCoherentObjectPresence> sortedObjects, RuntimeCoherentSampleValue[] sortedValues)
        {
            var objectSlots = new Dictionary<(NetStoreRef, long), RuntimeCoherentObjectPresence>(sortedObjects.Count);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(FORMAT_VERSION);
            writer.WriteString(registry.SchemaHash);
            writer.WriteInt32(sortedObjects.Count);
            foreach (var value in sortedObjects)
            {
                if (!value.IsValid || !objectSlots.TryAdd((value.Store, value.ObjectId), value))
                    throw new ArgumentException("Canonical sample has an invalid or duplicate object slot.");
                RuntimeCoherentSampleCanonical.WriteStore(writer, value.Store);
                writer.WriteInt64(value.ObjectId);
                writer.WriteUInt64(value.Incarnation);
                writer.WriteByte((byte)value.Presence);
            }
            writer.WriteInt32(sortedValues.Length);
            for (var i = 0; i < sortedValues.Length; i++)
            {
                var value = sortedValues[i];
                var slot = value.Slot;
                if (!slot.IsValid || !objectSlots.TryGetValue((slot.Store, slot.ObjectId), out var owner) || owner.Presence == RuntimeCoherentPresence.Absent && slot.Presence == RuntimeCoherentPresence.Present || i > 0 && CompareSlots(sortedValues[i - 1].Slot, slot) == 0)
                    throw new ArgumentException("Canonical sample has an invalid, unbound or duplicate component slot.");
                var present = slot.Presence == RuntimeCoherentPresence.Present;
                if (present ? value.Values == null || !value.Values.IsOwnedBy(registry) || value.Values.ComponentTypeId != slot.ComponentTypeId : value.Values != null)
                    throw new ArgumentException("Canonical sample component values do not match their schema, registry or presence.");
                RuntimeCoherentSampleCanonical.WriteStore(writer, slot.Store);
                writer.WriteInt64(slot.ObjectId);
                writer.WriteUInt32(slot.ComponentTypeId);
                writer.WriteUInt64(slot.Incarnation);
                writer.WriteByte((byte)slot.Presence);
                if (present)
                {
                    var block = writer.BeginLengthPrefixedBlock();
                    registry.Get(slot.ComponentTypeId).WriteCanonicalTo(writer, value.Values.Copy(), context);
                    writer.EndLengthPrefixedBlock(block);
                }
            }
            return RuntimeCoherentSampleCanonical.Hash(writer);
        }

        public static int CompareObjects(RuntimeCoherentObjectPresence first, RuntimeCoherentObjectPresence second)
        {
            var comparison = RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store);
            return comparison != 0 ? comparison : first.ObjectId.CompareTo(second.ObjectId);
        }

        public static int CompareSlots(RuntimeCoherentComponentPresence first, RuntimeCoherentComponentPresence second)
        {
            var comparison = RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store);
            if (comparison == 0)
                comparison = first.ObjectId.CompareTo(second.ObjectId);
            return comparison != 0 ? comparison : first.ComponentTypeId.CompareTo(second.ComponentTypeId);
        }

        public static bool SamePresence(RuntimeCoherentComponentPresence first, RuntimeCoherentComponentPresence second) => CompareSlots(first, second) == 0 && first.Incarnation == second.Incarnation && first.Presence == second.Presence;

        private static RuntimeCoherentSampleValue[] CopyValues(IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            var copy = new RuntimeCoherentSampleValue[values.Count];
            var ordered = true;
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = values[i];
                if (i > 0 && CompareSlots(copy[i - 1].Slot, copy[i].Slot) > 0)
                    ordered = false;
            }
            if (!ordered)
                Array.Sort(copy, (first, second) => CompareSlots(first.Slot, second.Slot));
            return copy;
        }
    }
}
