using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using Unity.Profiling;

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
        private static readonly ProfilerMarker ENCODE_MARKER = new("DingoCMS.CoherentSample.Encode");
        private static readonly ProfilerMarker DECODE_MARKER = new("DingoCMS.CoherentSample.Decode");
        private static readonly ProfilerMarker READ_MARKER = new("DingoCMS.CoherentSample.OpenRead");
        private static readonly ProfilerMarker PREPARE_MARKER = new("DingoCMS.CoherentSample.PrepareRead");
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
            return _manifests.ReadHeader(new CanonicalPatchBinaryReader(blocks.Manifest));
        }

        public RuntimeCoherentSampleManifest ReadManifest(byte[] encoded, RuntimeCoherentSampleLease exactBase = null)
        {
            var blocks = ReadBlocks(encoded);
            return _manifests.Decode(new CanonicalPatchBinaryReader(blocks.Manifest), exactBase?.Frame.Manifest);
        }

        public RuntimeCoherentSampleInputProofSet ReadInputProofs(byte[] encoded)
        {
            var blocks = ReadBlocks(encoded);
            return blocks.InputProofs.HasValue ? RuntimeCoherentSampleInputProofCodec.Decode(blocks.InputProofs.Value) : null;
        }

        /// <summary>Freezes caller bytes once; the returned operation-scoped session owns its bounded parsing workspace.</summary>
        public RuntimeTemporalHistoryResult TryOpenRead(byte[] encoded, out ReadSession session) => ReadSession.TryCreate(this, encoded, null, out session);

        public RuntimeTemporalHistoryResult TryOpenRead(RuntimeCoherentSampleAssemblyLease completed, out ReadSession session) => ReadSession.TryCreate(this, null, completed, out session);

        public class ReadSession : IDisposable
        {
            private readonly RuntimeCoherentSampleCodec _owner;
            private RuntimeCoherentSampleManifestCodec.ReadSession _metadata;
            private ReadOnlyMemory<byte> _values;
            private ReadOnlyMemory<byte>? _proofs;
            private readonly int _encodedBytes;
            private RuntimeCoherentSampleLease _baseline;
            private long _reservation;
            private bool _busy;
            private bool _disposed;
            public RuntimeCoherentSampleEnvelopeHeader Header => _metadata?.Header ?? default;
            public RuntimeCoherentSampleManifest Manifest { get; private set; }
            public RuntimeCoherentSampleInputProofSet InputProofs { get; private set; }
            public bool IsDisposed => _disposed;

            private ReadSession(RuntimeCoherentSampleCodec owner, byte[] owned, long reservation)
            {
                _owner = owner;
                _encodedBytes = owned.Length;
                _reservation = reservation;
                var blocks = ReadBlocks(owned);
                _metadata = owner._manifests.BeginRead(new CanonicalPatchBinaryReader(blocks.Manifest));
                _values = blocks.Values;
                _proofs = blocks.InputProofs;
            }

            public static RuntimeTemporalHistoryResult TryCreate(RuntimeCoherentSampleCodec owner, byte[] encoded, RuntimeCoherentSampleAssemblyLease completed, out ReadSession session)
            {
                using var marker = READ_MARKER.Auto();
                session = null;
                if (owner == null)
                    throw new ArgumentNullException(nameof(owner));
                if (owner._cache.IsDisposed)
                    return RuntimeTemporalHistoryResult.StaleOwner;
                if (completed != null && completed.IsReleased)
                    return RuntimeTemporalHistoryResult.HistoryUnavailable;
                if (encoded != null && completed != null)
                    throw new ArgumentException("An envelope read has exactly one source.");
                var length = completed?.EncodedBytes ?? encoded?.Length ?? -1;
                if (length < 0 || length > MAX_ENCODED_BYTES)
                    throw new FormatException("Coherent sample exceeds its bounded protocol frame.");
                var reservation = checked(DECODE_HEADER_WORKSPACE_BYTES + 64L + length);
                if (!owner._cache.Budget.TryReserve(reservation))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                try
                {
                    var owned = completed == null ? (byte[])encoded.Clone() : completed.CopyPayload();
                    var prepared = new ReadSession(owner, owned, reservation);
                    if (completed != null && (!prepared.Header.Sample.Equals(completed.Sample) || prepared.Header.ManifestHash != completed.ManifestHash))
                        return RuntimeTemporalHistoryResult.BaselineMismatch;
                    session = prepared;
                    reservation = 0;
                    return RuntimeTemporalHistoryResult.Success;
                }
                finally { owner._cache.Budget.Release(reservation); }
            }

            /// <summary>Retains the exact base and materializes immutable metadata once; no values are admitted yet.</summary>
            public RuntimeTemporalHistoryResult TryPrepare(RuntimeCoherentSampleLease exactBase = null)
            {
                using var marker = PREPARE_MARKER.Auto();
                if (_disposed || _owner._cache.IsDisposed)
                    return RuntimeTemporalHistoryResult.StaleOwner;
                if (_busy)
                    return RuntimeTemporalHistoryResult.Busy;
                if (!Header.Sample.Stream.Equals(_owner._cache.Stream))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                if (Header.ProfileHash != _owner._cache.Profile.ProfileHash)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                if (exactBase != null && exactBase.IsReleased)
                    return RuntimeTemporalHistoryResult.HistoryUnavailable;
                try { RuntimeCoherentSampleManifestCodec.ValidateBase(Header.Sample, Header.Boundary, Header.SampleBase, Header.Profile, exactBase?.Frame.Manifest); }
                catch (ArgumentException) { return RuntimeTemporalHistoryResult.BaselineMismatch; }
                if (Manifest != null)
                    return RuntimeTemporalHistoryResult.Success;
                _busy = true;
                RuntimeCoherentSampleLease baseline = null;
                try
                {
                    if (exactBase != null && exactBase.TryRetain(out baseline) != RuntimeTemporalHistoryResult.Success)
                        return RuntimeTemporalHistoryResult.HistoryUnavailable;
                    var before = baseline?.Frame;
                    var staging = checked(_encodedBytes * 16L);
                    if (before != null)
                        staging = checked(staging + RuntimeCoherentSampleStateCanonical.EstimateWorkspace(before.Manifest.Objects, Values(before)));
                    if (_disposed || _owner._cache.IsDisposed)
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (!_owner._cache.Budget.TryReserve(staging))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    _reservation = checked(_reservation + staging);
                    var manifest = _metadata.ReadManifest(before?.Manifest);
                    var proofs = _proofs.HasValue ? RuntimeCoherentSampleInputProofCodec.Decode(_proofs.Value) : null;
                    if (proofs != null && !proofs.Matches(manifest))
                        throw new FormatException("Input evidence does not match the coherent sample commitment.");
                    Manifest = manifest;
                    InputProofs = proofs;
                    _baseline = baseline;
                    baseline = null;
                    return RuntimeTemporalHistoryResult.Success;
                }
                catch { _disposed = true; throw; }
                finally
                {
                    baseline?.Dispose();
                    _busy = false;
                    if (_disposed)
                        Release();
                }
            }

            public RuntimeTemporalHistoryResult Decode(RuntimeCoherentSampleReferenceMap references, out RuntimeCoherentSampleLease lease)
            {
                using var marker = DECODE_MARKER.Auto();
                lease = null;
                if (_disposed || _owner._cache.IsDisposed)
                    return RuntimeTemporalHistoryResult.StaleOwner;
                if (_busy)
                    return RuntimeTemporalHistoryResult.Busy;
                if (Manifest == null)
                    throw new InvalidOperationException("Prepare the exact coherent envelope before decoding its values.");
                _busy = true;
                try { return _owner.DecodePrepared(Manifest, _baseline?.Frame, new CanonicalPatchBinaryReader(_values), references, out lease); }
                finally
                {
                    _busy = false;
                    if (_disposed)
                        Release();
                }
            }

            /// <summary>Closes new operations immediately; an active synchronous operation retains its workspace until it returns.</summary>
            public void Dispose()
            {
                _disposed = true;
                if (!_busy)
                    Release();
            }

            private void Release()
            {
                _baseline?.Dispose();
                _baseline = null;
                _metadata = null;
                _values = default;
                _proofs = null;
                Manifest = null;
                InputProofs = null;
                _owner._cache.Budget.Release(_reservation);
                _reservation = 0;
            }
        }

        public byte[] Encode(RuntimeCoherentSampleLease current, RuntimeCoherentSampleLease exactBase = null, RuntimeCoherentSampleInputProofSet inputProofs = null)
        {
            using var marker = ENCODE_MARKER.Auto();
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
                var stores = frame.Manifest.Stores.Select((value, index) => (value.Store, index)).ToDictionary(value => value.Store, value => value.index);
                var oldObjects = before?.Manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                var currentObjects = frame.Manifest.Objects.ToDictionary(value => (value.Store, value.ObjectId));
                using var writer = new CanonicalPatchBinaryWriter();
                writer.WriteUInt32(FORMAT_MAGIC); writer.WriteUInt32(FORMAT_VERSION); writer.WriteBytes(manifestBytes);
                var valuesBlock = writer.BeginLengthPrefixedBlock();
                var countOffset = writer.Length;
                writer.WriteInt32(0);
                var recordCount = 0;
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
                    writer.WriteInt32(stores[value.Slot.Store]); writer.WriteInt64(value.Slot.ObjectId); writer.WriteUInt32(value.Slot.ComponentTypeId);
                    var patchBlock = writer.BeginLengthPrefixedBlock();
                    // Freeze this custom patch before another codec callback may reuse its payload buffers.
                    _patches.WriteTo(writer, objectPatch);
                    if (writer.Length - patchBlock - sizeof(int) > MAX_COMPONENT_BYTES)
                        throw new InvalidOperationException("A coherent component patch exceeds its bounded payload.");
                    writer.EndLengthPrefixedBlock(patchBlock);
                    recordCount++;
                    if (writer.Length - valuesBlock - sizeof(int) > MAX_ENCODED_BYTES)
                        throw new InvalidOperationException("Coherent sample values exceed the bounded protocol frame.");
                }
                writer.WriteInt32At(countOffset, recordCount);
                writer.EndLengthPrefixedBlock(valuesBlock);
                writer.WriteBytes(inputProofs == null ? null : RuntimeCoherentSampleInputProofCodec.Encode(inputProofs));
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
            var opened = TryOpenRead(completed, out var session);
            if (opened == RuntimeTemporalHistoryResult.BaselineMismatch)
                throw new FormatException("Assembled sample identity differs from its encoded manifest.");
            if (opened != RuntimeTemporalHistoryResult.Success)
                return opened;
            using (session)
            {
                var prepared = session.TryPrepare(exactBase);
                return prepared == RuntimeTemporalHistoryResult.Success ? session.Decode(references, out lease) : prepared;
            }
        }

        public RuntimeTemporalHistoryResult Decode(byte[] encoded, RuntimeCoherentSampleReferenceMap references, RuntimeCoherentSampleLease exactBase, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (references == null)
                throw new ArgumentNullException(nameof(references));
            var opened = TryOpenRead(encoded, out var session);
            if (opened != RuntimeTemporalHistoryResult.Success)
                return opened;
            using (session)
            {
                var prepared = session.TryPrepare(exactBase);
                return prepared == RuntimeTemporalHistoryResult.Success ? session.Decode(references, out lease) : prepared;
            }
        }

        private RuntimeTemporalHistoryResult DecodePrepared(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleFrame before, CanonicalPatchBinaryReader reader, RuntimeCoherentSampleReferenceMap references, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (references == null)
                throw new ArgumentNullException(nameof(references));
            long reservation = 0;
            try
            {
                references.ValidateStores(manifest.Stores);
                var scoped = references.WithScope(manifest.Objects, manifest.Dependencies);
                var context = before == null ? scoped.Context : RuntimeCoherentSampleReferenceMap.CreateComparisonContext(before.ReferenceMap, scoped);
                var patches = ReadPatches(reader, manifest);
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
                // Admission owns the one target-scope canonical check, including inherited references to removed bodies.
                var admitted = _cache.TryStoreDecoded(manifest, scoped, values, out lease, out var canonicalMismatch);
                if (canonicalMismatch)
                    throw new FormatException("Decoded coherent values do not match their canonical state commitment.");
                return admitted;
            }
            catch (ArgumentException error) { throw new FormatException("Coherent sample scope or canonical references are malformed.", error); }
            catch (InvalidOperationException error) { throw new FormatException("Coherent sample canonical references are invalid.", error); }
            catch (KeyNotFoundException error) { throw new FormatException("Coherent sample selects an unknown component schema.", error); }
            finally { _cache.Budget.Release(reservation); }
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

        private static GameRuntimeComponent Remap(RuntimeComponentPatchCodec codec, RuntimeComponentValueSnapshot values, RuntimePatchCodecContext original, RuntimePatchCodecContext comparison) => codec.RemapCanonicalOwnedValues(values.Copy(), original, comparison);

        private static RuntimeCoherentSampleValue[] Values(RuntimeCoherentSampleFrame frame)
        {
            var result = new RuntimeCoherentSampleValue[frame.Count];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = frame.ComponentAt(i);
            }
            return result;
        }

        private static (ReadOnlyMemory<byte> Manifest, ReadOnlyMemory<byte> Values, ReadOnlyMemory<byte>? InputProofs) ReadBlocks(byte[] encoded)
        {
            if (encoded == null || encoded.Length > MAX_ENCODED_BYTES)
                throw new FormatException("Coherent sample exceeds its bounded protocol frame.");
            var reader = new CanonicalPatchBinaryReader(encoded);
            if (reader.ReadUInt32() != FORMAT_MAGIC || reader.ReadUInt32() != FORMAT_VERSION)
                throw new FormatException("Unsupported coherent sample framing.");
            var hasManifest = reader.TryReadBytesMemory(out var manifest);
            var hasValues = reader.TryReadBytesMemory(out var values);
            if (manifest.Length > RuntimeCoherentSampleManifestCodec.MAX_MANIFEST_BYTES || values.Length > MAX_ENCODED_BYTES)
                throw new FormatException("Coherent sample blocks exceed their bounded byte budgets.");
            var hasProofs = reader.TryReadBytesMemory(out var proofs);
            if (hasProofs && proofs.Length > RuntimeCoherentSampleInputProofCodec.MAX_BYTES)
                throw new FormatException("Input proof body exceeds its bounded metadata budget.");
            reader.RequireEnd();
            if (!hasManifest || !hasValues)
                throw new FormatException("Coherent sample requires both manifest and values blocks.");
            return (manifest, values, hasProofs ? proofs : (ReadOnlyMemory<byte>?)null);
        }
    }
}
