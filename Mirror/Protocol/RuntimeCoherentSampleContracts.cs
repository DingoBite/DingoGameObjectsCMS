using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public enum RuntimeCoherentSampleEncoding : byte { Absolute = 1, Delta = 2 }
    public enum RuntimeCoherentPresence : byte { Present = 1, Absent = 2 }
    public enum RuntimeCoherentDependencyStage : byte { Decode = 1, Apply = 2, DecodeAndApply = 3 }

    /// <summary>Network cohort lifetime. Local temporal handles, CLR owners and operation fences are not wire identities.</summary>
    public readonly struct RuntimeCoherentStreamIdentity : IEquatable<RuntimeCoherentStreamIdentity>
    {
        public readonly ulong SessionId;
        public readonly ulong CohortId;
        public readonly ulong Incarnation;
        public readonly ulong SubscriptionEpoch;
        public bool IsValid => SessionId != 0 && CohortId != 0 && Incarnation != 0 && SubscriptionEpoch != 0;

        public RuntimeCoherentStreamIdentity(ulong sessionId, ulong cohortId, ulong incarnation, ulong subscriptionEpoch)
        {
            if (sessionId == 0 || cohortId == 0 || incarnation == 0 || subscriptionEpoch == 0)
                throw new ArgumentOutOfRangeException(nameof(sessionId), "Coherent stream session, cohort, incarnation and authorization epoch must be non-zero.");
            SessionId = sessionId;
            CohortId = cohortId;
            Incarnation = incarnation;
            SubscriptionEpoch = subscriptionEpoch;
        }

        public bool Equals(RuntimeCoherentStreamIdentity other) => SessionId == other.SessionId && CohortId == other.CohortId && Incarnation == other.Incarnation && SubscriptionEpoch == other.SubscriptionEpoch;
        public override bool Equals(object obj) => obj is RuntimeCoherentStreamIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SessionId, CohortId, Incarnation, SubscriptionEpoch);
    }

    public readonly struct RuntimeCoherentSampleIdentity : IEquatable<RuntimeCoherentSampleIdentity>
    {
        public readonly RuntimeCoherentStreamIdentity Stream;
        public readonly ulong Sequence;
        public bool IsValid => Stream.IsValid && Sequence != 0;

        public RuntimeCoherentSampleIdentity(RuntimeCoherentStreamIdentity stream, ulong sequence)
        {
            if (!stream.IsValid || sequence == 0)
                throw new ArgumentException("A coherent sample requires a valid stream and a non-zero sample sequence.");
            Stream = stream;
            Sequence = sequence;
        }

        public bool Equals(RuntimeCoherentSampleIdentity other) => Stream.Equals(other.Stream) && Sequence == other.Sequence;
        public override bool Equals(object obj) => obj is RuntimeCoherentSampleIdentity other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Stream, Sequence);
    }

    /// <summary>Completed domain boundary; transport sequence and Store revisions use independent namespaces. Tick zero is valid.</summary>
    public readonly struct RuntimeCoherentSampleBoundary : IEquatable<RuntimeCoherentSampleBoundary>
    {
        public readonly ulong ClockId;
        public readonly ulong ClockIncarnation;
        public readonly uint ConfigurationVersion;
        public readonly ulong CompletedTick;
        public bool IsValid => ClockId != 0 && ClockIncarnation != 0 && ConfigurationVersion != 0;

        public RuntimeCoherentSampleBoundary(ulong clockId, ulong clockIncarnation, uint configurationVersion, ulong completedTick)
        {
            if (clockId == 0 || clockIncarnation == 0 || configurationVersion == 0)
                throw new ArgumentOutOfRangeException(nameof(clockId), "A completed boundary requires a clock lifetime and configuration version.");
            ClockId = clockId;
            ClockIncarnation = clockIncarnation;
            ConfigurationVersion = configurationVersion;
            CompletedTick = completedTick;
        }

        public bool Equals(RuntimeCoherentSampleBoundary other) => ClockId == other.ClockId && ClockIncarnation == other.ClockIncarnation && ConfigurationVersion == other.ConfigurationVersion && CompletedTick == other.CompletedTick;
        public override bool Equals(object obj) => obj is RuntimeCoherentSampleBoundary other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(ClockId, ClockIncarnation, ConfigurationVersion, CompletedTick);
    }

    public readonly struct RuntimeCoherentSampleBase
    {
        public readonly RuntimeCoherentSampleEncoding Encoding;
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public bool IsValid => Encoding == RuntimeCoherentSampleEncoding.Absolute ? !Sample.IsValid && ManifestHash == string.Empty : Encoding == RuntimeCoherentSampleEncoding.Delta && Sample.IsValid && ManifestHash != null && ManifestHash.Length == 64;

        public RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding encoding, RuntimeCoherentSampleIdentity sample = default, string manifestHash = null)
        {
            if (encoding == RuntimeCoherentSampleEncoding.Absolute)
            {
                if (!sample.Equals(default(RuntimeCoherentSampleIdentity)) || !string.IsNullOrEmpty(manifestHash))
                    throw new ArgumentException("An absolute sample cannot depend on an earlier value base.");
                ManifestHash = string.Empty;
            }
            else if (encoding == RuntimeCoherentSampleEncoding.Delta)
            {
                if (!sample.IsValid)
                    throw new ArgumentException("A delta requires an exact retained canonical decoded base.", nameof(sample));
                ManifestHash = RuntimeCoherentSampleCanonical.RequireHash(manifestHash, nameof(manifestHash));
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(encoding));
            }
            Encoding = encoding;
            Sample = sample;
        }
    }

    public readonly struct RuntimeCoherentStoreDependency
    {
        public readonly NetStoreRef Store;
        public readonly ulong Revision;
        public bool IsValid => Store.IsValid;

        public RuntimeCoherentStoreDependency(NetStoreRef store, ulong revision)
        {
            if (!store.IsValid)
                throw new ArgumentException("A coherent dependency requires a valid Store generation.", nameof(store));
            Store = store;
            Revision = revision;
        }
    }

    /// <summary>Explicit object presence. An absent reservation may have incarnation zero; a tombstone retains the retired incarnation.</summary>
    public readonly struct RuntimeCoherentObjectPresence
    {
        public readonly NetStoreRef Store;
        public readonly long ObjectId;
        public readonly ulong Incarnation;
        public readonly RuntimeCoherentPresence Presence;
        public bool IsValid => Store.IsValid && ObjectId >= 0 && (Presence == RuntimeCoherentPresence.Absent || (Presence == RuntimeCoherentPresence.Present && Incarnation != 0));

        public RuntimeCoherentObjectPresence(NetStoreRef store, long objectId, ulong incarnation, RuntimeCoherentPresence presence)
        {
            Store = store;
            ObjectId = objectId;
            Incarnation = incarnation;
            Presence = presence;
            if (!IsValid)
                throw new ArgumentException("Object presence requires a valid Store, non-negative slot and an incarnation for present objects.");
        }
    }

    public readonly struct RuntimeCoherentComponentPresence
    {
        public readonly NetStoreRef Store;
        public readonly long ObjectId;
        public readonly uint ComponentTypeId;
        public readonly ulong Incarnation;
        public readonly RuntimeCoherentPresence Presence;
        public bool IsValid => Store.IsValid && ObjectId >= 0 && ComponentTypeId != 0 && (Presence == RuntimeCoherentPresence.Absent || (Presence == RuntimeCoherentPresence.Present && Incarnation != 0));

        public RuntimeCoherentComponentPresence(NetStoreRef store, long objectId, uint componentTypeId, ulong incarnation, RuntimeCoherentPresence presence)
        {
            Store = store;
            ObjectId = objectId;
            ComponentTypeId = componentTypeId;
            Incarnation = incarnation;
            Presence = presence;
            if (!IsValid)
                throw new ArgumentException("Component presence requires an existing schema ID and an incarnation for present components.");
        }
    }

    /// <summary>A versioned domain dependency is identified by an existing CMS component, never a parallel physics schema or opaque payload.</summary>
    public readonly struct RuntimeCoherentDependency
    {
        public readonly NetStoreRef Store;
        public readonly long ObjectId;
        public readonly uint ComponentTypeId;
        public readonly ulong Version;
        public readonly string ContentHash;
        public readonly RuntimeCoherentDependencyStage Stage;
        public bool IsValid => Store.IsValid && ObjectId >= 0 && ComponentTypeId != 0 && ContentHash != null && ContentHash.Length == 64 && (Stage == RuntimeCoherentDependencyStage.Decode || Stage == RuntimeCoherentDependencyStage.Apply || Stage == RuntimeCoherentDependencyStage.DecodeAndApply);

        public RuntimeCoherentDependency(NetStoreRef store, long objectId, uint componentTypeId, ulong version, string contentHash, RuntimeCoherentDependencyStage stage)
        {
            Store = store;
            ObjectId = objectId;
            ComponentTypeId = componentTypeId;
            Version = version;
            ContentHash = RuntimeCoherentSampleCanonical.RequireHash(contentHash, nameof(contentHash));
            Stage = stage;
            if (!IsValid)
                throw new ArgumentException("A domain dependency requires an existing CMS component reference and an explicit decode/apply stage.");
        }
    }

    /// <summary>Metadata for one logical cohort capture. This is not a values container, delivery assembler or evidence of native application.</summary>
    public class RuntimeCoherentSampleManifest
    {
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly RuntimeCoherentSampleBoundary Boundary;
        public readonly RuntimeCoherentSampleBase Base;
        public readonly RuntimeCoherentSampleProfile Profile;
        public readonly string CanonicalStateHash;
        public readonly string InputProofHash;
        public readonly string ManifestHash;
        public readonly IReadOnlyList<RuntimeCoherentStoreDependency> Stores;
        public readonly IReadOnlyList<RuntimeCoherentObjectPresence> Objects;
        public readonly IReadOnlyList<RuntimeCoherentComponentPresence> Components;
        public readonly IReadOnlyList<RuntimeCoherentDependency> Dependencies;

        public RuntimeCoherentSampleManifest(RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, RuntimeCoherentSampleBase sampleBase, RuntimeCoherentSampleProfile profile, string canonicalStateHash, string inputProofHash, IReadOnlyList<RuntimeCoherentStoreDependency> stores, IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentComponentPresence> components, IReadOnlyList<RuntimeCoherentDependency> dependencies)
        {
            if (!sample.IsValid || !boundary.IsValid || !sampleBase.IsValid)
                throw new ArgumentException("A manifest requires valid sample, completed boundary and absolute/delta base identities.");
            if (sampleBase.Encoding == RuntimeCoherentSampleEncoding.Delta && (!sample.Stream.Equals(sampleBase.Sample.Stream) || sampleBase.Sample.Sequence >= sample.Sequence))
                throw new ArgumentException("A delta base must be an earlier sample of the exact stream lifetime.", nameof(sampleBase));
            Sample = sample;
            Boundary = boundary;
            Base = sampleBase;
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            CanonicalStateHash = RuntimeCoherentSampleCanonical.RequireHash(canonicalStateHash, nameof(canonicalStateHash));
            InputProofHash = RuntimeCoherentSampleCanonical.RequireHash(inputProofHash, nameof(inputProofHash));
            var ownedStores = Copy(stores, nameof(stores));
            var ownedObjects = Copy(objects, nameof(objects));
            var ownedComponents = Copy(components, nameof(components));
            var ownedDependencies = Copy(dependencies, nameof(dependencies));
            Array.Sort(ownedStores, (first, second) => RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store));
            Array.Sort(ownedObjects, CompareObjects);
            Array.Sort(ownedComponents, CompareComponents);
            Array.Sort(ownedDependencies, CompareDependencies);
            ValidateScope(ownedStores, ownedObjects, ownedComponents, ownedDependencies);
            Stores = Array.AsReadOnly(ownedStores);
            Objects = Array.AsReadOnly(ownedObjects);
            Components = Array.AsReadOnly(ownedComponents);
            Dependencies = Array.AsReadOnly(ownedDependencies);
            ManifestHash = CalculateHash();
        }

        private void ValidateScope(RuntimeCoherentStoreDependency[] stores, RuntimeCoherentObjectPresence[] objects, RuntimeCoherentComponentPresence[] components, RuntimeCoherentDependency[] dependencies)
        {
            if (stores.Length == 0)
                throw new ArgumentException("A coherent cohort requires its domain Store dependencies.");
            var storeSlots = new HashSet<NetStoreRef>();
            var storeIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < stores.Length; i++)
            {
                if (!stores[i].IsValid || !storeSlots.Add(stores[i].Store) || !storeIds.Add(stores[i].Store.StoreId.ToString()))
                    throw new ArgumentException("A manifest contains an invalid or duplicate Store slot/generation.");
            }
            var objectSlots = new Dictionary<(NetStoreRef, long), RuntimeCoherentPresence>();
            for (var i = 0; i < objects.Length; i++)
            {
                var value = objects[i];
                if (!value.IsValid || !storeSlots.Contains(value.Store) || !objectSlots.TryAdd((value.Store, value.ObjectId), value.Presence))
                    throw new ArgumentException("A manifest contains an invalid, unbound or duplicate object slot.");
            }
            var selected = new HashSet<uint>(Profile.ComponentTypeIds);
            for (var i = 0; i < components.Length; i++)
            {
                var value = components[i];
                if (!value.IsValid || !selected.Contains(value.ComponentTypeId) || !objectSlots.TryGetValue((value.Store, value.ObjectId), out var objectPresence) || (objectPresence == RuntimeCoherentPresence.Absent && value.Presence == RuntimeCoherentPresence.Present) || (i > 0 && CompareComponents(components[i - 1], value) == 0))
                    throw new ArgumentException("A manifest contains an invalid, contradictory or duplicate selected component slot.");
            }
            for (var i = 0; i < dependencies.Length; i++)
            {
                if (!dependencies[i].IsValid || !storeSlots.Contains(dependencies[i].Store) || (i > 0 && CompareDependencies(dependencies[i - 1], dependencies[i]) == 0))
                    throw new ArgumentException("A manifest contains an invalid, unbound or duplicate domain dependency.");
            }
        }

        private string CalculateHash()
        {
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(RuntimeCoherentSampleCanonical.FORMAT_VERSION);
            RuntimeCoherentSampleCanonical.WriteSample(writer, Sample);
            writer.WriteUInt64(Boundary.ClockId);
            writer.WriteUInt64(Boundary.ClockIncarnation);
            writer.WriteUInt32(Boundary.ConfigurationVersion);
            writer.WriteUInt64(Boundary.CompletedTick);
            writer.WriteByte((byte)Base.Encoding);
            if (Base.Encoding == RuntimeCoherentSampleEncoding.Delta)
            {
                RuntimeCoherentSampleCanonical.WriteSample(writer, Base.Sample);
                writer.WriteString(Base.ManifestHash);
            }
            writer.WriteString(Profile.ProfileHash);
            writer.WriteString(CanonicalStateHash);
            writer.WriteString(InputProofHash);
            writer.WriteInt32(Stores.Count);
            for (var i = 0; i < Stores.Count; i++)
            {
                RuntimeCoherentSampleCanonical.WriteStore(writer, Stores[i].Store);
                writer.WriteUInt64(Stores[i].Revision);
            }
            writer.WriteInt32(Objects.Count);
            for (var i = 0; i < Objects.Count; i++)
            {
                RuntimeCoherentSampleCanonical.WriteStore(writer, Objects[i].Store);
                writer.WriteInt64(Objects[i].ObjectId);
                writer.WriteUInt64(Objects[i].Incarnation);
                writer.WriteByte((byte)Objects[i].Presence);
            }
            writer.WriteInt32(Components.Count);
            for (var i = 0; i < Components.Count; i++)
            {
                RuntimeCoherentSampleCanonical.WriteStore(writer, Components[i].Store);
                writer.WriteInt64(Components[i].ObjectId);
                writer.WriteUInt32(Components[i].ComponentTypeId);
                writer.WriteUInt64(Components[i].Incarnation);
                writer.WriteByte((byte)Components[i].Presence);
            }
            writer.WriteInt32(Dependencies.Count);
            for (var i = 0; i < Dependencies.Count; i++)
            {
                var value = Dependencies[i];
                RuntimeCoherentSampleCanonical.WriteStore(writer, value.Store);
                writer.WriteInt64(value.ObjectId);
                writer.WriteUInt32(value.ComponentTypeId);
                writer.WriteUInt64(value.Version);
                writer.WriteString(value.ContentHash);
                writer.WriteByte((byte)value.Stage);
            }
            return RuntimeCoherentSampleCanonical.Hash(writer);
        }

        private static T[] Copy<T>(IReadOnlyList<T> source, string parameter)
        {
            if (source == null)
                throw new ArgumentNullException(parameter);
            var owned = new T[source.Count];
            for (var i = 0; i < owned.Length; i++)
            {
                owned[i] = source[i];
            }
            return owned;
        }

        private static int CompareObjects(RuntimeCoherentObjectPresence first, RuntimeCoherentObjectPresence second)
        {
            var result = RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store);
            return result != 0 ? result : first.ObjectId.CompareTo(second.ObjectId);
        }

        private static int CompareComponents(RuntimeCoherentComponentPresence first, RuntimeCoherentComponentPresence second)
        {
            var result = RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store);
            if (result == 0)
                result = first.ObjectId.CompareTo(second.ObjectId);
            return result != 0 ? result : first.ComponentTypeId.CompareTo(second.ComponentTypeId);
        }

        private static int CompareDependencies(RuntimeCoherentDependency first, RuntimeCoherentDependency second)
        {
            var result = RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store);
            if (result == 0)
                result = first.ObjectId.CompareTo(second.ObjectId);
            return result != 0 ? result : first.ComponentTypeId.CompareTo(second.ComponentTypeId);
        }
    }

    /// <summary>Proof metadata only. Its construction does not establish sender authority, retain a base or publish a head.</summary>
    public readonly struct RuntimeCoherentDecodedProof
    {
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public bool IsValid => Sample.IsValid && ManifestHash != null && ManifestHash.Length == 64;

        public RuntimeCoherentDecodedProof(RuntimeCoherentSampleIdentity sample, string manifestHash)
        {
            if (!sample.IsValid)
                throw new ArgumentException("A decoded proof requires an exact valid sample.", nameof(sample));
            Sample = sample;
            ManifestHash = RuntimeCoherentSampleCanonical.RequireHash(manifestHash, nameof(manifestHash));
        }
    }

    public readonly struct RuntimeCoherentAppliedProof
    {
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly string ManifestHash;
        public bool IsValid => Sample.IsValid && ManifestHash != null && ManifestHash.Length == 64;

        public RuntimeCoherentAppliedProof(RuntimeCoherentSampleIdentity sample, string manifestHash)
        {
            if (!sample.IsValid)
                throw new ArgumentException("An applied proof requires an exact valid sample.", nameof(sample));
            Sample = sample;
            ManifestHash = RuntimeCoherentSampleCanonical.RequireHash(manifestHash, nameof(manifestHash));
        }
    }
}
