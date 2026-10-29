using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Unity.Collections;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Independent bounded header permits exact baseline lookup before sparse metadata is materialized.</summary>
    public readonly struct RuntimeCoherentSampleEnvelopeHeader
    {
        public readonly RuntimeCoherentSampleIdentity Sample;
        public readonly RuntimeCoherentSampleBoundary Boundary;
        public readonly RuntimeCoherentSampleBase SampleBase;
        public readonly RuntimeCoherentSampleProfile Profile;
        public readonly string ManifestHash;
        public readonly string CanonicalStateHash;
        public readonly string InputProofHash;
        public string ProfileHash => Profile?.ProfileHash;

        public RuntimeCoherentSampleEnvelopeHeader(RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, RuntimeCoherentSampleBase sampleBase, RuntimeCoherentSampleProfile profile, string manifestHash, string canonicalStateHash, string inputProofHash)
        {
            Sample = sample;
            Boundary = boundary;
            SampleBase = sampleBase;
            Profile = profile;
            ManifestHash = manifestHash;
            CanonicalStateHash = canonicalStateHash;
            InputProofHash = inputProofHash;
        }
    }

    /// <summary>Full logical manifests on cache entries; only changed collection slots travel in a delta.</summary>
    public class RuntimeCoherentSampleManifestCodec
    {
        public const uint FORMAT_MAGIC = 0x334d5343;
        public const uint FORMAT_VERSION = 1;
        public const int MAX_MANIFEST_BYTES = 4 * 1024 * 1024;
        public const int MAX_STORES = 1024;
        public const int MAX_OBJECTS = 65_536;
        public const int MAX_COMPONENTS = 262_144;
        public const int MAX_DEPENDENCIES = 65_536;
        public const int MAX_PROFILE_KEY_BYTES = 512;
        private readonly RuntimePatchCodecRegistry _registry;
        private readonly RuntimeCoherentSampleProfileRegistry _profiles;

        public RuntimeCoherentSampleManifestCodec(RuntimePatchCodecRegistry registry, RuntimeCoherentSampleProfileRegistry profiles)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
            if (!profiles.IsSealed)
                throw new ArgumentException("Coherent profile negotiation must be sealed before decoding.", nameof(profiles));
        }

        public byte[] Encode(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleManifest exactBase = null)
        {
            ValidateManifest(manifest);
            ValidateBase(manifest.Sample, manifest.Boundary, manifest.Base, manifest.Profile, exactBase);
            if (exactBase != null && !SameStores(manifest.Stores, exactBase.Stores))
                throw new ArgumentException("A delta cannot change its domain Store generations; use an absolute sample.");
            using var writer = new CanonicalPatchBinaryWriter();
            WriteHeader(writer, manifest);
            RuntimeCoherentManifestCollections.WriteChanges(writer, manifest.Stores, exactBase?.Stores, value => value.Store, (first, second) => first.Revision == second.Revision, (value, upsert) =>
            {
                RuntimeCoherentSampleCanonical.WriteStore(writer, value.Store);
                if (upsert)
                    writer.WriteUInt64(value.Revision);
            });
            var storeIndices = IndexStores(manifest.Stores);
            RuntimeCoherentManifestCollections.WriteChanges(writer, manifest.Objects, exactBase?.Objects, value => (value.Store, value.ObjectId), (first, second) => first.Incarnation == second.Incarnation && first.Presence == second.Presence, (value, upsert) =>
            {
                writer.WriteInt32(storeIndices[value.Store]); writer.WriteInt64(value.ObjectId);
                if (upsert)
                {
                    writer.WriteUInt64(value.Incarnation); writer.WriteByte((byte)value.Presence);
                }
            });
            RuntimeCoherentManifestCollections.WriteChanges(writer, manifest.Components, exactBase?.Components, value => (value.Store, value.ObjectId, value.ComponentTypeId), RuntimeCoherentSampleStateCanonical.SamePresence, (value, upsert) =>
            {
                writer.WriteInt32(storeIndices[value.Store]); writer.WriteInt64(value.ObjectId); writer.WriteUInt32(value.ComponentTypeId);
                if (upsert)
                {
                    writer.WriteUInt64(value.Incarnation); writer.WriteByte((byte)value.Presence);
                }
            });
            RuntimeCoherentManifestCollections.WriteChanges(writer, manifest.Dependencies, exactBase?.Dependencies, value => (value.Store, value.ObjectId, value.ComponentTypeId), (first, second) => first.Version == second.Version && first.ContentHash == second.ContentHash && first.Stage == second.Stage, (value, upsert) =>
            {
                writer.WriteInt32(storeIndices[value.Store]); writer.WriteInt64(value.ObjectId); writer.WriteUInt32(value.ComponentTypeId);
                if (upsert)
                {
                    writer.WriteUInt64(value.Version); writer.WriteString(value.ContentHash); writer.WriteByte((byte)value.Stage);
                }
            });
            if (writer.Length > MAX_MANIFEST_BYTES)
                throw new InvalidOperationException("Coherent manifest exceeds the bounded protocol frame.");
            return writer.ToArray();
        }

        public RuntimeCoherentSampleEnvelopeHeader ReadHeader(byte[] bytes) => ReadHeader(CreateReader(bytes));

        public RuntimeCoherentSampleEnvelopeHeader ReadHeader(CanonicalPatchBinaryReader reader)
        {
            if (reader == null || reader.Length > MAX_MANIFEST_BYTES)
                throw new FormatException("Coherent manifest framing exceeds its byte budget.");
            try { return ReadHeaderCore(reader); }
            catch (ArgumentException error) { throw new FormatException("Malformed coherent manifest header.", error); }
            catch (InvalidOperationException error) { throw new FormatException("Incompatible coherent manifest profile.", error); }
        }

        public RuntimeCoherentSampleManifest Decode(byte[] bytes, RuntimeCoherentSampleManifest exactBase = null) => Decode(CreateReader(bytes), exactBase);

        public RuntimeCoherentSampleManifest Decode(CanonicalPatchBinaryReader reader, RuntimeCoherentSampleManifest exactBase = null)
        {
            return BeginRead(reader).ReadManifest(exactBase);
        }

        /// <summary>Parses the bounded header once. The caller owns the reader and keeps its bytes unchanged until materialization finishes.</summary>
        public ReadSession BeginRead(CanonicalPatchBinaryReader reader) => new(this, reader);

        public class ReadSession
        {
            private readonly RuntimeCoherentSampleManifestCodec _owner;
            private readonly CanonicalPatchBinaryReader _reader;
            private RuntimeCoherentSampleManifest _manifest;
            private bool _failed;
            public readonly RuntimeCoherentSampleEnvelopeHeader Header;

            public ReadSession(RuntimeCoherentSampleManifestCodec owner, CanonicalPatchBinaryReader reader)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                Header = owner.ReadHeader(reader);
                _reader = reader;
            }

            public RuntimeCoherentSampleManifest ReadManifest(RuntimeCoherentSampleManifest exactBase = null)
            {
                if (_failed)
                    throw new FormatException("A failed manifest read cannot be resumed from partial metadata.");
                try
                {
                    ValidateBase(Header.Sample, Header.Boundary, Header.SampleBase, Header.Profile, exactBase);
                    return _manifest ??= _owner.DecodeCore(_reader, Header, exactBase);
                }
                catch (ArgumentException error) { _failed = true; throw new FormatException("Malformed coherent manifest metadata or exact base.", error); }
                catch (InvalidOperationException error) { _failed = true; throw new FormatException("Incompatible coherent manifest schema.", error); }
                catch { _failed = true; throw; }
            }
        }

        private RuntimeCoherentSampleManifest DecodeCore(CanonicalPatchBinaryReader reader, RuntimeCoherentSampleEnvelopeHeader header, RuntimeCoherentSampleManifest exactBase)
        {
            var stores = RuntimeCoherentManifestCollections.ReadChanges(reader, exactBase?.Stores, value => value.Store, MAX_STORES, 10, upsert =>
            {
                var store = ReadStore(reader);
                return (store, upsert ? new RuntimeCoherentStoreDependency(store, reader.ReadUInt64()) : default);
            });
            Array.Sort(stores, (first, second) => RuntimeCoherentSampleCanonical.CompareStores(first.Store, second.Store));
            if (exactBase != null && !SameStores(stores, exactBase.Stores))
                throw new FormatException("A delta cannot change its domain Store generations.");
            var objects = RuntimeCoherentManifestCollections.ReadChanges(reader, exactBase?.Objects, value => (value.Store, value.ObjectId), MAX_OBJECTS, 13, upsert =>
            {
                var store = ReadStoreIndex(reader, stores); var id = reader.ReadInt64();
                return ((store, id), upsert ? new RuntimeCoherentObjectPresence(store, id, reader.ReadUInt64(), (RuntimeCoherentPresence)reader.ReadByte()) : default);
            });
            var components = RuntimeCoherentManifestCollections.ReadChanges(reader, exactBase?.Components, value => (value.Store, value.ObjectId, value.ComponentTypeId), MAX_COMPONENTS, 17, upsert =>
            {
                var store = ReadStoreIndex(reader, stores); var id = reader.ReadInt64(); var type = reader.ReadUInt32();
                return ((store, id, type), upsert ? new RuntimeCoherentComponentPresence(store, id, type, reader.ReadUInt64(), (RuntimeCoherentPresence)reader.ReadByte()) : default);
            });
            var dependencies = RuntimeCoherentManifestCollections.ReadChanges(reader, exactBase?.Dependencies, value => (value.Store, value.ObjectId, value.ComponentTypeId), MAX_DEPENDENCIES, 17, upsert =>
            {
                var store = ReadStoreIndex(reader, stores); var id = reader.ReadInt64(); var type = reader.ReadUInt32();
                return ((store, id, type), upsert ? new RuntimeCoherentDependency(store, id, type, reader.ReadUInt64(), ReadHash(reader), (RuntimeCoherentDependencyStage)reader.ReadByte()) : default);
            });
            reader.RequireEnd();
            RuntimeCoherentSampleManifest manifest;
            try { manifest = new RuntimeCoherentSampleManifest(header.Sample, header.Boundary, header.SampleBase, header.Profile, header.CanonicalStateHash, header.InputProofHash, stores, objects, components, dependencies); }
            catch (ArgumentException error) { throw new FormatException("Decoded coherent manifest has an invalid scope.", error); }
            ValidateManifest(manifest);
            if (manifest.ManifestHash != header.ManifestHash)
                throw new FormatException("Decoded coherent manifest does not match its committed canonical hash.");
            return manifest;
        }

        public static void ValidateBase(RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, RuntimeCoherentSampleBase sampleBase, RuntimeCoherentSampleProfile profile, RuntimeCoherentSampleManifest exactBase)
        {
            if (sampleBase.Encoding == RuntimeCoherentSampleEncoding.Absolute)
            {
                if (exactBase != null)
                    throw new ArgumentException("An absolute sample must not borrow a value baseline.");
                return;
            }
            if (exactBase == null || !exactBase.Sample.Equals(sampleBase.Sample) || exactBase.ManifestHash != sampleBase.ManifestHash || !sample.Stream.Equals(exactBase.Sample.Stream) || sample.Sequence <= exactBase.Sample.Sequence || profile.ProfileHash != exactBase.Profile.ProfileHash || boundary.ClockId != exactBase.Boundary.ClockId || boundary.ClockIncarnation != exactBase.Boundary.ClockIncarnation || boundary.ConfigurationVersion != exactBase.Boundary.ConfigurationVersion || boundary.CompletedTick < exactBase.Boundary.CompletedTick)
                throw new ArgumentException("A coherent delta requires the exact retained base, profile and monotonic completed clock lifetime.");
        }

        public static bool SameStores(IReadOnlyList<RuntimeCoherentStoreDependency> first, IReadOnlyList<RuntimeCoherentStoreDependency> second)
        {
            if (first.Count != second.Count)
                return false;
            var stores = new HashSet<NetStoreRef>(first.Select(value => value.Store));
            return second.All(value => stores.Contains(value.Store));
        }

        private void ValidateManifest(RuntimeCoherentSampleManifest manifest)
        {
            if (manifest == null || !_profiles.TryGet(manifest.Profile.StableKey, out var profile) || profile.ProfileHash != manifest.Profile.ProfileHash)
                throw new ArgumentException("A sample must use its exact negotiated coherent profile.");
            profile.ValidateComponentSchema(_registry);
            if (manifest.Stores.Count > MAX_STORES || manifest.Objects.Count > MAX_OBJECTS || manifest.Components.Count > MAX_COMPONENTS || manifest.Dependencies.Count > MAX_DEPENDENCIES || Encoding.UTF8.GetByteCount(profile.StableKey) > MAX_PROFILE_KEY_BYTES)
                throw new ArgumentException("Sample metadata exceeds bounded protocol limits.");
            foreach (var dependency in manifest.Dependencies)
            {
                if (!_registry.TryGet(dependency.ComponentTypeId, out _))
                    throw new ArgumentException("A coherent dependency references an unknown CMS component schema.");
            }
        }

        private RuntimeCoherentSampleEnvelopeHeader ReadHeaderCore(CanonicalPatchBinaryReader reader)
        {
            if (reader.ReadUInt32() != FORMAT_MAGIC || reader.ReadUInt32() != FORMAT_VERSION)
                throw new FormatException("Unsupported coherent manifest framing.");
            var sample = ReadSample(reader);
            var boundary = new RuntimeCoherentSampleBoundary(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadUInt64());
            var encoding = (RuntimeCoherentSampleEncoding)reader.ReadByte();
            var sampleBase = encoding == RuntimeCoherentSampleEncoding.Absolute ? new RuntimeCoherentSampleBase(encoding) : new RuntimeCoherentSampleBase(encoding, ReadSample(reader), ReadHash(reader));
            var key = ReadText(reader, MAX_PROFILE_KEY_BYTES, "coherent profile key");
            var profileHash = ReadHash(reader);
            if (!_profiles.TryGet(key, out var profile) || profile.ProfileHash != profileHash)
                throw new FormatException("Sample profile does not match the negotiated catalog.");
            profile.ValidateComponentSchema(_registry);
            return new RuntimeCoherentSampleEnvelopeHeader(sample, boundary, sampleBase, profile, ReadHash(reader), ReadHash(reader), ReadHash(reader));
        }

        private static void WriteHeader(CanonicalPatchBinaryWriter writer, RuntimeCoherentSampleManifest manifest)
        {
            writer.WriteUInt32(FORMAT_MAGIC); writer.WriteUInt32(FORMAT_VERSION);
            RuntimeCoherentSampleCanonical.WriteSample(writer, manifest.Sample);
            writer.WriteUInt64(manifest.Boundary.ClockId); writer.WriteUInt64(manifest.Boundary.ClockIncarnation); writer.WriteUInt32(manifest.Boundary.ConfigurationVersion); writer.WriteUInt64(manifest.Boundary.CompletedTick);
            writer.WriteByte((byte)manifest.Base.Encoding);
            if (manifest.Base.Encoding == RuntimeCoherentSampleEncoding.Delta)
            {
                RuntimeCoherentSampleCanonical.WriteSample(writer, manifest.Base.Sample); writer.WriteString(manifest.Base.ManifestHash);
            }
            writer.WriteString(manifest.Profile.StableKey); writer.WriteString(manifest.Profile.ProfileHash); writer.WriteString(manifest.ManifestHash); writer.WriteString(manifest.CanonicalStateHash); writer.WriteString(manifest.InputProofHash);
        }

        private static CanonicalPatchBinaryReader CreateReader(byte[] bytes)
        {
            if (bytes == null || bytes.Length > MAX_MANIFEST_BYTES)
                throw new FormatException("Coherent manifest framing exceeds its byte budget.");
            return new CanonicalPatchBinaryReader(bytes);
        }

        private static RuntimeCoherentSampleIdentity ReadSample(CanonicalPatchBinaryReader reader) => new(new RuntimeCoherentStreamIdentity(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64()), reader.ReadUInt64());

        private static string ReadText(CanonicalPatchBinaryReader reader, int maximumBytes, string label)
        {
            var bytes = reader.ReadBytes(maximumBytes, label);
            if (bytes == null)
                throw new FormatException("Coherent metadata contains a null identity.");
            return new UTF8Encoding(false, true).GetString(bytes);
        }

        private static string ReadHash(CanonicalPatchBinaryReader reader)
        {
            var hash = ReadText(reader, 64, "SHA-256 hash");
            try { return RuntimeCoherentSampleCanonical.RequireHash(hash, nameof(hash)); }
            catch (ArgumentException error) { throw new FormatException("Coherent metadata hash is malformed.", error); }
        }

        private static NetStoreRef ReadStore(CanonicalPatchBinaryReader reader)
        {
            var store = new NetStoreRef(new FixedString32Bytes(ReadText(reader, 29, "Store identity")), reader.ReadUInt32());
            if (!store.IsValid)
                throw new FormatException("Coherent metadata contains an invalid Store generation.");
            return store;
        }

        private static NetStoreRef ReadStoreIndex(CanonicalPatchBinaryReader reader, RuntimeCoherentStoreDependency[] stores)
        {
            var index = reader.ReadInt32();
            if (index < 0 || index >= stores.Length)
                throw new FormatException("Coherent metadata references an undeclared Store.");
            return stores[index].Store;
        }

        private static Dictionary<NetStoreRef, int> IndexStores(IReadOnlyList<RuntimeCoherentStoreDependency> stores)
        {
            var result = new Dictionary<NetStoreRef, int>();
            for (var i = 0; i < stores.Count; i++)
            {
                result.Add(stores[i].Store, i);
            }
            return result;
        }
    }

    public static class RuntimeCoherentManifestCollections
    {
        public static void WriteChanges<T, TKey>(CanonicalPatchBinaryWriter writer, IReadOnlyList<T> current, IReadOnlyList<T> baseline, Func<T, TKey> key, Func<T, T, bool> same, Action<T, bool> write)
        {
            var previous = baseline == null ? new Dictionary<TKey, T>() : baseline.ToDictionary(key);
            var currentKeys = new HashSet<TKey>();
            var changes = new List<(T Value, bool Upsert)>();
            foreach (var value in current)
            {
                var identity = key(value);
                currentKeys.Add(identity);
                if (!previous.TryGetValue(identity, out var before) || !same(before, value))
                    changes.Add((value, true));
            }
            if (baseline != null)
            {
                foreach (var value in baseline)
                {
                    if (!currentKeys.Contains(key(value)))
                        changes.Add((value, false));
                }
            }
            writer.WriteInt32(changes.Count);
            foreach (var change in changes)
            {
                writer.WriteByte(change.Upsert ? (byte)1 : (byte)2);
                write(change.Value, change.Upsert);
            }
        }

        public static T[] ReadChanges<T, TKey>(CanonicalPatchBinaryReader reader, IReadOnlyList<T> baseline, Func<T, TKey> key, int maximum, int minimumBytes, Func<bool, (TKey Key, T Value)> read)
        {
            var count = reader.ReadInt32();
            var maximumChanges = baseline == null ? maximum : checked(maximum * 2);
            if (count < 0 || count > maximumChanges || count > (reader.Length - reader.Position) / minimumBytes)
                throw new FormatException("Coherent metadata collection exceeds its bounded available content.");
            var result = baseline == null ? new Dictionary<TKey, T>() : baseline.ToDictionary(key);
            var changed = new HashSet<TKey>();
            for (var i = 0; i < count; i++)
            {
                var kind = reader.ReadByte();
                if (kind != 1 && kind != 2 || baseline == null && kind == 2)
                    throw new FormatException("Coherent metadata contains an invalid collection operation.");
                var value = read(kind == 1);
                if (!changed.Add(value.Key))
                    throw new FormatException("Coherent metadata changes one slot more than once.");
                if (kind == 1)
                    result[value.Key] = value.Value;
                else if (!result.Remove(value.Key))
                    throw new FormatException("Coherent metadata removes a slot absent from its exact baseline.");
            }
            if (result.Count > maximum)
                throw new FormatException("Decoded coherent metadata exceeds its bounded scope.");
            return result.Values.ToArray();
        }
    }
}
