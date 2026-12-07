using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    [Serializable, Preserve]
    public struct GameAssetReference
    {
        public GameAssetKey RequestedKey;

        public GameAssetReference(GameAssetKey requestedKey)
        {
            RequestedKey = requestedKey;
        }
    }

    [Serializable, Preserve]
    public struct ResolvedGameAssetReference
    {
        public GameAssetKey ExactKey;
        public Hash128 AssetGuid;
        public string MaterializedContentHash;

        public ResolvedGameAssetReference(GameAssetKey exactKey, Hash128 assetGuid, string materializedContentHash)
        {
            ExactKey = exactKey;
            AssetGuid = assetGuid;
            MaterializedContentHash = materializedContentHash;
        }
    }

    [Serializable, Preserve]
    public struct GameAssetInstance
    {
        public Hash128 InstanceGuid;
        public GameAssetReference Asset;

        public GameAssetOverrides Overrides;

        [SerializeReference]
        public RuntimeObjectPatch Patch;

        public GameAssetInstance(Hash128 instanceGuid, GameAssetReference asset, RuntimeObjectPatch patch)
        {
            InstanceGuid = instanceGuid;
            Asset = asset;
            Overrides = null;
            Patch = patch;
        }

        public GameAssetInstance WithOverrides(GameAssetOverrides overrides)
        {
            var result = this;
            result.Overrides = overrides;
            return result;
        }
    }

    public static class GameAssetInstanceFactory
    {
        public static GameAssetInstance Create(
            GameAssetReference asset,
            Hash128 instanceGuid = default,
            RuntimeObjectPatch patch = null)
        {
            return new GameAssetInstance(instanceGuid.isValid ? instanceGuid : IdUtils.NewHash128FromGuid(), asset, patch);
        }

        public static GameAssetInstance Create(
            GameAssetScriptableObject asset,
            Hash128 instanceGuid = default,
            RuntimeObjectPatch patch = null)
        {
            if (asset == null)
                throw new ArgumentNullException(nameof(asset));

            return Create(new GameAssetReference(asset.Key), instanceGuid, patch);
        }

        public static GameAssetInstance CreateForStore(RuntimeStore store, GameAssetReference asset, Hash128 instanceGuid = default, RuntimeObjectPatch patch = null)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));

            var context = store.Context;
            var identity = context.Identity;
            if (context.IsDisposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));
            if (store.Retired || context.CurrentLife?.IsCurrent != true)
                throw new InvalidOperationException($"RuntimeStore '{store.Id}' cannot allocate an instance outside its current session life.");

            return new GameAssetInstance(instanceGuid.isValid ? instanceGuid : identity.Next(), asset, patch);
        }

        public static GameAssetInstance CreateForStore(RuntimeStore store, GameAssetScriptableObject asset, Hash128 instanceGuid = default, RuntimeObjectPatch patch = null)
        {
            if (asset == null)
                throw new ArgumentNullException(nameof(asset));

            return CreateForStore(store, new GameAssetReference(asset.Key), instanceGuid, patch);
        }

    }

    [Serializable, Preserve]
    public struct RuntimeObjectOrigin
    {
        public ResolvedGameAssetReference Asset;
        public Hash128 InstanceGuid;

        public RuntimeObjectOrigin(ResolvedGameAssetReference asset, Hash128 instanceGuid)
        {
            Asset = asset;
            InstanceGuid = instanceGuid;
        }
    }

    public enum ComponentPatchKind : byte
    {
        None = 0,
        Add = 1,
        Remove = 2,
        Fields = 3,
        Custom = 4,
        AddPresence = 5,
    }

    public enum FieldPatchKind : byte
    {
        Set = 1,
        Remove = 2,
    }

    public enum RuntimeObjectPatchRepresentation : byte
    {
        RuntimeBinary = 1,
        AuthoringCanonicalJson = 2,
    }

    [Serializable, Preserve]
    public class FieldPatch
    {
        public uint FieldId;
        public FieldPatchKind Kind;
        [NonSerialized, JsonIgnore] public byte[] Payload;
        public string CanonicalJson;

        public FieldPatch() { }

        public FieldPatch(uint fieldId, FieldPatchKind kind, byte[] payload = null)
        {
            FieldId = fieldId;
            Kind = kind;
            Payload = payload;
        }

        public static FieldPatch Authoring(uint fieldId, FieldPatchKind kind, string canonicalJson = null)
        {
            return new FieldPatch
            {
                FieldId = fieldId,
                Kind = kind,
                CanonicalJson = canonicalJson,
            };
        }
    }

    [Serializable, Preserve]
    public class ComponentPatch
    {
        public uint ComponentTypeId;
        public ComponentPatchKind Kind;
        [NonSerialized, JsonIgnore] public byte[] Payload;
        public string CanonicalJson;
        public List<FieldPatch> Fields = new();

        public ComponentPatch() { }

        public ComponentPatch(uint componentTypeId, ComponentPatchKind kind, byte[] payload = null)
        {
            ComponentTypeId = componentTypeId;
            Kind = kind;
            Payload = payload;
        }

        public static ComponentPatch Authoring(
            uint componentTypeId,
            ComponentPatchKind kind,
            string canonicalJson = null)
        {
            return new ComponentPatch
            {
                ComponentTypeId = componentTypeId,
                Kind = kind,
                CanonicalJson = canonicalJson,
            };
        }
    }

    [Serializable, Preserve]
    public class RuntimeObjectPatch
    {
        public RuntimeObjectPatchRepresentation Representation = RuntimeObjectPatchRepresentation.RuntimeBinary;
        public string SchemaHash;
        public List<ComponentPatch> Components = new();

        [JsonIgnore]
        public bool IsEmpty => Components == null || Components.Count == 0;

        public RuntimeObjectPatch() { }

        public RuntimeObjectPatch(string schemaHash)
        {
            if (string.IsNullOrWhiteSpace(schemaHash))
                throw new ArgumentException("Runtime object patch schema hash is required.", nameof(schemaHash));
            SchemaHash = schemaHash;
        }

        public RuntimeObjectPatch(string schemaHash, RuntimeObjectPatchRepresentation representation)
            : this(schemaHash)
        {
            if (representation != RuntimeObjectPatchRepresentation.RuntimeBinary
                && representation != RuntimeObjectPatchRepresentation.AuthoringCanonicalJson)
            {
                throw new ArgumentOutOfRangeException(nameof(representation), representation, "Unsupported runtime object patch representation.");
            }
            Representation = representation;
        }
    }
}
