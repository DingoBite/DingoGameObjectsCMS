using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Selected existing component schemas and canonical encoding identity; declaring a profile does not enable delivery.</summary>
    public class RuntimeCoherentSampleProfile
    {
        public readonly string StableKey;
        public readonly uint Version;
        public readonly string ComponentSchemaHash;
        public readonly string EncodingProfileKey;
        public readonly uint EncodingProfileVersion;
        public readonly string EncodingProfileHash;
        public readonly string ProfileHash;
        public readonly IReadOnlyList<uint> ComponentTypeIds;

        public RuntimeCoherentSampleProfile(string stableKey, uint version, string componentSchemaHash, string encodingProfileKey, uint encodingProfileVersion, string encodingProfileHash, params uint[] componentTypeIds)
        {
            RuntimeCoherentSampleCanonical.RequireKey(stableKey, nameof(stableKey));
            RuntimeCoherentSampleCanonical.RequireKey(encodingProfileKey, nameof(encodingProfileKey));
            if (version == 0 || encodingProfileVersion == 0)
                throw new ArgumentOutOfRangeException(nameof(version), "Coherent profile and encoding versions must be non-zero.");
            if (componentTypeIds == null || componentTypeIds.Length == 0)
                throw new ArgumentException("A coherent profile selects at least one existing component schema.", nameof(componentTypeIds));
            var owned = (uint[])componentTypeIds.Clone();
            Array.Sort(owned);
            for (var i = 0; i < owned.Length; i++)
            {
                if (owned[i] == 0 || (i > 0 && owned[i - 1] == owned[i]))
                    throw new ArgumentException("Selected component type IDs must be non-zero and unique.", nameof(componentTypeIds));
            }
            StableKey = stableKey;
            Version = version;
            ComponentSchemaHash = RuntimeCoherentSampleCanonical.RequireHash(componentSchemaHash, nameof(componentSchemaHash));
            EncodingProfileKey = encodingProfileKey;
            EncodingProfileVersion = encodingProfileVersion;
            EncodingProfileHash = RuntimeCoherentSampleCanonical.RequireHash(encodingProfileHash, nameof(encodingProfileHash));
            ComponentTypeIds = Array.AsReadOnly(owned);
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCanonical.FORMAT_VERSION);
            writer.WriteString(StableKey);
            writer.WriteUInt32(Version);
            writer.WriteString(ComponentSchemaHash);
            writer.WriteString(EncodingProfileKey);
            writer.WriteUInt32(EncodingProfileVersion);
            writer.WriteString(EncodingProfileHash);
            writer.WriteInt32(owned.Length);
            for (var i = 0; i < owned.Length; i++)
            {
                writer.WriteUInt32(owned[i]);
            }
            ProfileHash = RuntimeCoherentSampleCanonical.Hash(writer);
        }

        public void ValidateComponentSchema(RuntimePatchCodecRegistry codecs)
        {
            if (codecs == null)
                throw new ArgumentNullException(nameof(codecs));
            if (!string.Equals(ComponentSchemaHash, codecs.SchemaHash, StringComparison.Ordinal))
                throw new InvalidOperationException($"Coherent profile '{StableKey}' does not match the component schema.");
            for (var i = 0; i < ComponentTypeIds.Count; i++)
            {
                if (!codecs.TryGet(ComponentTypeIds[i], out _))
                    throw new InvalidOperationException($"Coherent profile '{StableKey}' selects unknown component schema {ComponentTypeIds[i]}.");
            }
        }
    }

    public class RuntimeCoherentSampleProfileRegistry
    {
        private readonly Dictionary<string, RuntimeCoherentSampleProfile> _profiles = new(StringComparer.Ordinal);
        public bool IsSealed { get; private set; }
        public string CatalogHash { get; private set; }
        public int Count => _profiles.Count;

        public void Register(RuntimeCoherentSampleProfile profile)
        {
            if (IsSealed)
                throw new InvalidOperationException("A sealed coherent profile registry cannot change.");
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            if (!_profiles.TryAdd(profile.StableKey, profile))
                throw new InvalidOperationException($"Coherent profile '{profile.StableKey}' is already registered.");
        }

        public bool TryGet(string stableKey, out RuntimeCoherentSampleProfile profile) => _profiles.TryGetValue(stableKey, out profile);

        public string Seal()
        {
            if (IsSealed)
                return CatalogHash;
            var ordered = new List<RuntimeCoherentSampleProfile>(_profiles.Values);
            ordered.Sort((first, second) => string.Compare(first.StableKey, second.StableKey, StringComparison.Ordinal));
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCanonical.FORMAT_VERSION);
            writer.WriteInt32(ordered.Count);
            for (var i = 0; i < ordered.Count; i++)
            {
                writer.WriteString(ordered[i].StableKey);
                writer.WriteString(ordered[i].ProfileHash);
            }
            CatalogHash = RuntimeCoherentSampleCanonical.Hash(writer);
            IsSealed = true;
            return CatalogHash;
        }

        public void ValidateComponentSchema(RuntimePatchCodecRegistry codecs)
        {
            foreach (var profile in _profiles.Values)
            {
                profile.ValidateComponentSchema(codecs);
            }
        }

        public static RuntimeCoherentSampleProfileRegistry CreateEmptySealed()
        {
            var registry = new RuntimeCoherentSampleProfileRegistry();
            registry.Seal();
            return registry;
        }
    }

    public static class RuntimeCoherentSampleCanonical
    {
        public const uint FORMAT_VERSION = 1;

        public static void RequireKey(string key, string parameter)
        {
            if (string.IsNullOrWhiteSpace(key) || !string.Equals(key, key.Trim(), StringComparison.Ordinal))
                throw new ArgumentException("A coherent identity requires a non-empty stable key without surrounding whitespace.", parameter);
        }

        public static string RequireHash(string hash, string parameter)
        {
            if (!RuntimeReplayHash.IsSha256Hex(hash))
                throw new ArgumentException("A coherent identity requires a SHA-256 hex hash.", parameter);
            return hash.ToLowerInvariant();
        }

        public static string Hash(CanonicalPatchBinaryWriter writer) => RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(writer.ToArray()));

        public static int CompareStores(NetStoreRef first, NetStoreRef second)
        {
            if (first.StoreId.Equals(second.StoreId))
                return first.StoreGeneration.CompareTo(second.StoreGeneration);
            var result = string.Compare(first.StoreId.ToString(), second.StoreId.ToString(), StringComparison.Ordinal);
            return result != 0 ? result : first.StoreGeneration.CompareTo(second.StoreGeneration);
        }

        public static void WriteStore(CanonicalPatchBinaryWriter writer, NetStoreRef store)
        {
            writer.WriteString(store.StoreId.ToString());
            writer.WriteUInt32(store.StoreGeneration);
        }

        public static void WriteStream(CanonicalPatchBinaryWriter writer, RuntimeCoherentStreamIdentity stream)
        {
            writer.WriteUInt64(stream.SessionId);
            writer.WriteUInt64(stream.CohortId);
            writer.WriteUInt64(stream.Incarnation);
            writer.WriteUInt64(stream.SubscriptionEpoch);
        }

        public static void WriteSample(CanonicalPatchBinaryWriter writer, RuntimeCoherentSampleIdentity sample)
        {
            WriteStream(writer, sample.Stream);
            writer.WriteUInt64(sample.Sequence);
        }
    }
}
