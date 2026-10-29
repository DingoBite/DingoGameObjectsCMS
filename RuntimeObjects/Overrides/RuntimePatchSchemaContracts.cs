using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    public enum RuntimePatchFieldEncoding : byte
    {
        Value = 1,
        RuntimeReference = 2,
        CustomListVector2Int = 3,
        CustomList = 4,
    }

    [Serializable, Preserve]
    public class RuntimePatchSchemaManifest
    {
        public int FormatVersion;
        public int CodecVersion;
        public string ComponentRegistryHash;
        public string SchemaHash;
        public List<RuntimePatchComponentSchema> Components = new();
    }

    [Serializable, Preserve]
    public class RuntimePatchComponentSchema
    {
        public int ComponentTypeId;
        [NonSerialized] public Type RuntimeType;
        public List<RuntimePatchFieldSchema> Fields = new();
    }

    [Serializable, Preserve]
    public class RuntimePatchFieldSchema
    {
        public int FieldId;
        public RuntimePatchFieldEncoding Encoding;
    }

    [Serializable, Preserve]
    public struct RuntimePatchObjectReference
    {
        public FixedString32Bytes StoreId;
        public Hash128 ObjectGuid;

        public RuntimePatchObjectReference(FixedString32Bytes storeId, Hash128 objectGuid)
        {
            StoreId = storeId;
            ObjectGuid = objectGuid;
        }
    }

    public abstract class RuntimePatchCodecContext
    {
        /// <summary>True only when reference mappings are independent of stream position and of the order of other reference mappings.</summary>
        public virtual bool SupportsIndependentCanonicalRemap => false;

        public abstract void WriteRuntimeInstance(CanonicalPatchBinaryWriter writer, in RuntimeInstance value);
        public abstract RuntimeInstance ReadRuntimeInstance(CanonicalPatchBinaryReader reader);
        public abstract bool RuntimeInstancesEqual(in RuntimeInstance first, in RuntimeInstance second);

        /// <summary>Preserves this context's canonical reference encoding and the destination's decoding rules.</summary>
        public virtual RuntimeInstance RemapRuntimeInstance(in RuntimeInstance value, RuntimePatchCodecContext targetContext)
        {
            if (targetContext == null)
                throw new ArgumentNullException(nameof(targetContext));
            using var writer = new CanonicalPatchBinaryWriter();
            WriteRuntimeInstance(writer, value);
            var reader = new CanonicalPatchBinaryReader(writer.AsArray());
            var result = targetContext.ReadRuntimeInstance(reader);
            reader.RequireEnd();
            return result;
        }
    }
}
