using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Immutable sample framing and generated value deltas. Does not ingest Stores, simulate, publish or acknowledge a sample.</summary>
    public class RuntimeCoherentSampleCodec
    {
        public const uint FORMAT_MAGIC = 0x33565343;
        public const uint FORMAT_VERSION = 2;
        public const int MAX_ENCODED_BYTES = 16 * 1024 * 1024;
        public const int MAX_COMPONENT_BYTES = 4 * 1024 * 1024;
        private const long DECODE_HEADER_WORKSPACE_BYTES = 4096;
        private readonly RuntimePatchCodecRegistry _registry;
        private readonly RuntimeCoherentSampleCache _cache;
        private readonly RuntimeCoherentSampleManifestCodec _manifests;
        private readonly RuntimeObjectPatchNetworkCodec _patches;
        public RuntimeCoherentSampleCache Cache => _cache;

        public RuntimeCoherentSampleCodec(RuntimePatchCodecRegistry registry, RuntimeCoherentSampleProfileRegistry profiles, RuntimeCoherentSampleCache cache)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            if (!ReferenceEquals(registry, cache.Codecs))
                throw new ArgumentException("A coherent codec stages values in its exact schema registry's cache.", nameof(cache));
            _manifests = new RuntimeCoherentSampleManifestCodec(registry, profiles);
            _patches = new RuntimeObjectPatchNetworkCodec(registry);
        }

        public RuntimeCoherentSampleEnvelopeHeader ReadHeader(byte[] encoded)
        {
            var blocks = ReadBlocks(encoded);
            return _manifests.ReadHeader(blocks.Manifest);
        }

        public RuntimeCoherentSampleManifest ReadManifest(byte[] encoded, RuntimeCoherentSampleLease exactBase = null)
        {
            var blocks = ReadBlocks(encoded);
            return _manifests.Decode(blocks.Manifest, exactBase?.Frame.Manifest);
        }

        public RuntimeCoherentSampleInputProofSet ReadInputProofs(byte[] encoded)
        {
            var blocks = ReadBlocks(encoded);
            return blocks.InputProofs.HasValue ? RuntimeCoherentSampleInputProofCodec.Decode(blocks.InputProofs.Value) : null;
        }

        public byte[] Encode(RuntimeCoherentSampleLease current, RuntimeCoherentSampleLease exactBase = null, RuntimeCoherentSampleInputProofSet inputProofs = null)
        {
            if (_cache.IsDisposed)
                throw new ObjectDisposedException(nameof(RuntimeCoherentSampleCache));
            if (current == null || current.IsReleased || current.TryRetain(out var retained) != RuntimeTemporalHistoryResult.Success)
                throw new ArgumentException("Encoding requires an owned current sample pin.", nameof(current));
            RuntimeCoherentSampleLease baseline = null;
            long workspace = 0;
            try
            {
                if (exactBase != null && (exactBase.IsReleased || exactBase.TryRetain(out baseline) != RuntimeTemporalHistoryResult.Success))
                    throw new ArgumentException("Encoding requires an independently retained exact baseline.", nameof(exactBase));
                var frame = retained.Frame;
                if (inputProofs != null && !inputProofs.Matches(frame.Manifest))
                    throw new ArgumentException("Input evidence must match this exact sample's canonical manifest.", nameof(inputProofs));
                var before = baseline?.Frame;
                RuntimeCoherentSampleManifestCodec.ValidateBase(frame.Manifest.Sample, frame.Manifest.Boundary, frame.Manifest.Base, frame.Manifest.Profile, before?.Manifest);
                var values = Values(frame);
                workspace = RuntimeCoherentSampleStateCanonical.EstimateWorkspace(frame.Manifest.Objects, values);
                if (inputProofs != null)
                    workspace = checked(workspace + inputProofs.EstimatedBytes * 2L);
                if (before != null)
                    workspace = checked(workspace + RuntimeCoherentSampleStateCanonical.EstimateWorkspace(before.Manifest.Objects, Values(before)));
                if (!_cache.Budget.TryReserve(workspace))
                {
                    workspace = 0;
                    throw new InvalidOperationException("Coherent sample encoding cannot reserve its bounded working graph.");
                }
                var manifestBytes = _manifests.Encode(frame.Manifest, before?.Manifest);
                var context = before == null ? frame.ReferenceMap.Context : RuntimeCoherentSampleReferenceMap.CreateComparisonContext(before.ReferenceMap, frame.ReferenceMap);
                var records = new List<(int Store, long Object, uint Type, byte[] Patch)>();
                var stores = frame.Manifest.Stores.Select((value, index) => (value.Store, index)).ToDictionary(value => value.Store, value => value.index);
                var oldObjects = before?.Manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                var currentObjects = frame.Manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                foreach (var value in values)
                {
                    if (value.Slot.Presence == RuntimeCoherentPresence.Absent)
                        continue;
                    var codec = _registry.Get(value.Slot.ComponentTypeId);
                    var baselineValue = CanInherit(before, oldObjects, currentObjects, value.Slot, out var inherited) ? Remap(codec, inherited.Values, before.ReferenceMap.Context, context) : null;
                    var patch = codec.BuildPatch(baselineValue, value.Values.Copy(), context);
                    if (patch == null)
                        continue;
                    var objectPatch = new RuntimeObjectPatch(_registry.SchemaHash);
                    objectPatch.Components.Add(patch);
                    var packed = _patches.Encode(objectPatch);
                    if (packed.Length > MAX_COMPONENT_BYTES)
                        throw new InvalidOperationException("A coherent component patch exceeds its bounded payload.");
                    records.Add((stores[value.Slot.Store], value.Slot.ObjectId, value.Slot.ComponentTypeId, packed));
                }
                using var valueWriter = new CanonicalPatchBinaryWriter();
                valueWriter.WriteInt32(records.Count);
                foreach (var record in records)
                {
                    valueWriter.WriteInt32(record.Store); valueWriter.WriteInt64(record.Object); valueWriter.WriteUInt32(record.Type); valueWriter.WriteBytes(record.Patch);
                    if (valueWriter.Length > MAX_ENCODED_BYTES)
                        throw new InvalidOperationException("Coherent sample values exceed the bounded protocol frame.");
                }
                using var writer = new CanonicalPatchBinaryWriter();
                writer.WriteUInt32(FORMAT_MAGIC); writer.WriteUInt32(FORMAT_VERSION); writer.WriteBytes(manifestBytes); writer.WriteBytes(valueWriter.ToArray()); writer.WriteBytes(inputProofs == null ? null : RuntimeCoherentSampleInputProofCodec.Encode(inputProofs));
                if (writer.Length > MAX_ENCODED_BYTES)
                    throw new InvalidOperationException("Coherent sample exceeds the bounded protocol frame.");
                if (_cache.IsDisposed)
                    throw new ObjectDisposedException(nameof(RuntimeCoherentSampleCache));
                return writer.ToArray();
            }
            finally
            {
                if (workspace != 0)
                    _cache.Budget.Release(workspace);
                baseline?.Dispose();
                retained.Dispose();
            }
        }

        public RuntimeTemporalHistoryResult Decode(RuntimeCoherentSampleAssemblyLease completed, RuntimeCoherentSampleReferenceMap references, RuntimeCoherentSampleLease exactBase, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (completed == null || completed.IsReleased)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (_cache.IsDisposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            var bytes = checked(DECODE_HEADER_WORKSPACE_BYTES + 64L + completed.EncodedBytes);
            if (!_cache.Budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            try
            {
                var encoded = completed.CopyPayload();
                var header = ReadHeader(encoded);
                if (!header.Sample.Equals(completed.Sample) || header.ManifestHash != completed.ManifestHash)
                    throw new FormatException("Assembled sample identity differs from its encoded manifest.");
                return Decode(encoded, references, exactBase, out lease);
            }
            finally { _cache.Budget.Release(bytes); }
        }

        public RuntimeTemporalHistoryResult Decode(byte[] encoded, RuntimeCoherentSampleReferenceMap references, RuntimeCoherentSampleLease exactBase, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (references == null)
                throw new ArgumentNullException(nameof(references));
            if (_cache.IsDisposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            RuntimeCoherentSampleLease baseline = null;
            if (!_cache.Budget.TryReserve(DECODE_HEADER_WORKSPACE_BYTES))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            long reservation = DECODE_HEADER_WORKSPACE_BYTES;
            try
            {
                var blocks = ReadBlocks(encoded);
                var header = _manifests.ReadHeader(blocks.Manifest);
                if (!header.Sample.Stream.Equals(_cache.Stream))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                if (header.ProfileHash != _cache.Profile.ProfileHash)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                if (exactBase != null && (exactBase.IsReleased || exactBase.TryRetain(out baseline) != RuntimeTemporalHistoryResult.Success))
                    return RuntimeTemporalHistoryResult.HistoryUnavailable;
                var before = baseline?.Frame;
                try { RuntimeCoherentSampleManifestCodec.ValidateBase(header.Sample, header.Boundary, header.SampleBase, header.Profile, before?.Manifest); }
                catch (ArgumentException) { return RuntimeTemporalHistoryResult.BaselineMismatch; }
                var staging = checked(encoded.Length * 16L);
                if (before != null)
                    staging = checked(staging + RuntimeCoherentSampleStateCanonical.EstimateWorkspace(before.Manifest.Objects, Values(before)));
                if (!_cache.Budget.TryReserve(staging))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                reservation = checked(reservation + staging);
                var manifest = _manifests.Decode(ReadBlocks(encoded).Manifest, before?.Manifest);
                if (blocks.InputProofs.HasValue && !RuntimeCoherentSampleInputProofCodec.Decode(blocks.InputProofs.Value).Matches(manifest))
                    throw new FormatException("Input evidence does not match the coherent sample commitment.");
                references.ValidateStores(manifest.Stores);
                var scoped = references.WithScope(manifest.Objects, manifest.Dependencies);
                var context = before == null ? scoped.Context : RuntimeCoherentSampleReferenceMap.CreateComparisonContext(before.ReferenceMap, scoped);
                var patches = ReadPatches(blocks.Values, manifest);
                var oldObjects = before?.Manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                var currentObjects = manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                var values = new RuntimeCoherentSampleValue[manifest.Components.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    var slot = manifest.Components[i];
                    if (slot.Presence == RuntimeCoherentPresence.Absent)
                    {
                        values[i] = new RuntimeCoherentSampleValue(slot, null);
                        continue;
                    }
                    var codec = _registry.Get(slot.ComponentTypeId);
                    var inherited = CanInherit(before, oldObjects, currentObjects, slot, out var inheritedValue);
                    var oldValue = inherited ? Remap(codec, inheritedValue.Values, before.ReferenceMap.Context, context) : null;
                    patches.TryGetValue((slot.Store, slot.ObjectId, slot.ComponentTypeId), out var patch);
                    if (patch == null && oldValue == null || patch != null && (oldValue == null ? patch.Kind != ComponentPatchKind.Add : patch.Kind != ComponentPatchKind.Fields && patch.Kind != ComponentPatchKind.Custom))
                        throw new FormatException("Coherent value patch does not match its exact presence and incarnation baseline.");
                    GameRuntimeComponent decoded;
                    try { decoded = patch == null ? oldValue : codec.ApplyPatch(oldValue, patch, context); }
                    catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is KeyNotFoundException) { throw new FormatException("Coherent generated component patch is malformed.", error); }
                    var ownedBytes = checked(codec.EstimateSchemaValueBytes(decoded) * 8L);
                    if (!_cache.Budget.TryReserve(ownedBytes))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    reservation = checked(reservation + ownedBytes);
                    values[i] = new RuntimeCoherentSampleValue(slot, new RuntimeComponentValueSnapshot(_registry, decoded));
                }
                // The target scope rejects inherited references to removed bodies even when a transient patch context allowed them.
                if (RuntimeCoherentSampleStateCanonical.CalculateHash(_registry, scoped.Context, manifest, values) != manifest.CanonicalStateHash)
                    throw new FormatException("Decoded coherent values do not match their canonical state commitment.");
                return _cache.TryStoreDecoded(manifest, scoped, values, out lease);
            }
            catch (ArgumentException error) { throw new FormatException("Coherent sample scope or canonical references are malformed.", error); }
            catch (InvalidOperationException error) { throw new FormatException("Coherent sample canonical references are invalid.", error); }
            catch (KeyNotFoundException error) { throw new FormatException("Coherent sample selects an unknown component schema.", error); }
            finally
            {
                if (reservation != 0)
                    _cache.Budget.Release(reservation);
                baseline?.Dispose();
            }
        }

        private Dictionary<(NetStoreRef, long, uint), ComponentPatch> ReadPatches(CanonicalPatchBinaryReader reader, RuntimeCoherentSampleManifest manifest)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > RuntimeCoherentSampleManifestCodec.MAX_COMPONENTS || count > (reader.Length - reader.Position) / 20)
                throw new FormatException("Coherent value record count exceeds its bounded available content.");
            var selected = manifest.Components.ToDictionary(value => (value.Store, value.ObjectId, value.ComponentTypeId));
            var result = new Dictionary<(NetStoreRef, long, uint), ComponentPatch>();
            for (var i = 0; i < count; i++)
            {
                var storeIndex = reader.ReadInt32();
                if (storeIndex < 0 || storeIndex >= manifest.Stores.Count)
                    throw new FormatException("Coherent values refer to an undeclared Store.");
                var store = manifest.Stores[storeIndex].Store; var objectId = reader.ReadInt64(); var type = reader.ReadUInt32();
                var key = (store, objectId, type);
                if (!selected.TryGetValue(key, out var slot) || slot.Presence != RuntimeCoherentPresence.Present || result.ContainsKey(key))
                    throw new FormatException("Coherent values contain an unknown, absent or duplicate component slot.");
                var patchReader = reader.ReadBytesReader(MAX_COMPONENT_BYTES, "coherent component patch");
                if (patchReader == null)
                    throw new FormatException("Coherent values contain a null component patch.");
                var patch = _patches.Decode(patchReader);
                if (patch.Components.Count != 1 || patch.Components[0].ComponentTypeId != type)
                    throw new FormatException("A coherent value record must contain exactly its declared generated component patch.");
                result.Add(key, patch.Components[0]);
            }
            reader.RequireEnd();
            return result;
        }

        private static bool CanInherit(RuntimeCoherentSampleFrame baseline, IReadOnlyDictionary<(NetStoreRef, long), RuntimeCoherentObjectPresence> beforeObjects, IReadOnlyDictionary<(NetStoreRef, long), RuntimeCoherentObjectPresence> currentObjects, RuntimeCoherentComponentPresence slot, out RuntimeCoherentSampleValue value)
        {
            value = default;
            if (baseline == null || !baseline.TryGet(slot.Store, slot.ObjectId, slot.ComponentTypeId, out value) || value.Slot.Presence != RuntimeCoherentPresence.Present || value.Slot.Incarnation != slot.Incarnation)
                return false;
            return beforeObjects.TryGetValue((slot.Store, slot.ObjectId), out var before) && currentObjects.TryGetValue((slot.Store, slot.ObjectId), out var after) && before.Presence == RuntimeCoherentPresence.Present && after.Presence == RuntimeCoherentPresence.Present && before.Incarnation == after.Incarnation;
        }

        private static GameRuntimeComponent Remap(RuntimeComponentPatchCodec codec, RuntimeComponentValueSnapshot values, RuntimePatchCodecContext original, RuntimePatchCodecContext comparison) => codec.DecodeCanonical(codec.EncodeCanonical(values.Copy(), original), comparison);

        private static RuntimeCoherentSampleValue[] Values(RuntimeCoherentSampleFrame frame)
        {
            var result = new RuntimeCoherentSampleValue[frame.Count];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = frame.ComponentAt(i);
            }
            return result;
        }

        private static (CanonicalPatchBinaryReader Manifest, CanonicalPatchBinaryReader Values, ReadOnlyMemory<byte>? InputProofs) ReadBlocks(byte[] encoded)
        {
            if (encoded == null || encoded.Length > MAX_ENCODED_BYTES)
                throw new FormatException("Coherent sample exceeds its bounded protocol frame.");
            var reader = new CanonicalPatchBinaryReader(encoded);
            if (reader.ReadUInt32() != FORMAT_MAGIC || reader.ReadUInt32() != FORMAT_VERSION)
                throw new FormatException("Unsupported coherent sample framing.");
            var manifest = reader.ReadBytesReader(RuntimeCoherentSampleManifestCodec.MAX_MANIFEST_BYTES, "coherent manifest");
            var values = reader.ReadBytesReader(MAX_ENCODED_BYTES, "coherent values");
            var hasProofs = reader.TryReadBytesMemory(out var proofs);
            if (hasProofs && proofs.Length > RuntimeCoherentSampleInputProofCodec.MAX_BYTES)
                throw new FormatException("Input proof body exceeds its bounded metadata budget.");
            reader.RequireEnd();
            if (manifest == null || values == null)
                throw new FormatException("Coherent sample requires both manifest and values blocks.");
            return (manifest, values, hasProofs ? proofs : (ReadOnlyMemory<byte>?)null);
        }
    }
}
