using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using Unity.Profiling;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Bounded immutable decoded bases. Index eviction never releases bytes still owned by a read lease.</summary>
    public class RuntimeCoherentSampleCache : IDisposable
    {
        public const long OWNER_BYTES = 512;
        public const long ENTRY_BYTES = 768;
        public const long STORE_BYTES = 192;
        public const long OBJECT_BYTES = 192;
        public const long COMPONENT_BYTES = 256;
        public const long DEPENDENCY_BYTES = 384;
        private static readonly ProfilerMarker ADMISSION_MARKER = new("DingoCMS.CoherentSample.CacheAdmission");
        private static readonly ProfilerMarker CAPTURE_MARKER = new("DingoCMS.CoherentSample.CaptureCompleted");
        private readonly Dictionary<RuntimeCoherentSampleIdentity, RuntimeCoherentSampleCacheEntry> _indexed = new();
        private readonly Dictionary<RuntimeCoherentSampleIdentity, RuntimeCoherentSampleCacheEntry> _retainedEntries = new();
        private readonly LinkedList<RuntimeCoherentSampleIdentity> _order = new();
        private readonly int _maxIndexedEntries;
        private readonly int _maxRetainedEntries;
        private int _retained;
        private bool _disposed;
        private bool _ownerReleased;
        private bool _admitting;
        public readonly RuntimePatchCodecRegistry Codecs;
        public readonly RuntimeCoherentSampleProfile Profile;
        public readonly RuntimeCoherentStreamIdentity Stream;
        public readonly RuntimeTemporalHistoryBudget Budget;
        public int IndexedCount => _indexed.Count;
        public int RetainedCount => _retained;
        public bool IsDisposed => _disposed;
        public ulong RetiredThrough { get; private set; }

        public RuntimeCoherentSampleCache(RuntimePatchCodecRegistry codecs, RuntimeCoherentSampleProfile profile, RuntimeCoherentStreamIdentity stream, RuntimeTemporalHistoryBudget budget, int maxIndexedEntries, int maxRetainedEntries)
        {
            Codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            Budget = budget ?? throw new ArgumentNullException(nameof(budget));
            profile.ValidateComponentSchema(codecs);
            if (!stream.IsValid || maxIndexedEntries <= 0 || maxRetainedEntries < maxIndexedEntries)
                throw new ArgumentException("A coherent cache requires a valid stream and bounded indexed/retained entry counts.");
            if (!budget.TryReserve(OWNER_BYTES))
                throw new InvalidOperationException("The shared temporal budget cannot retain a coherent sample cache owner.");
            Stream = stream;
            _maxIndexedEntries = maxIndexedEntries;
            _maxRetainedEntries = maxRetainedEntries;
        }

        public RuntimeTemporalHistoryResult TryRead(RuntimeCoherentSampleIdentity sample, string manifestHash, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (!sample.Stream.Equals(Stream))
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (sample.Sequence <= RetiredThrough)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (!_indexed.TryGetValue(sample, out var entry))
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (!string.Equals(entry.Frame.Manifest.ManifestHash, manifestHash, StringComparison.Ordinal))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            return entry.TryAcquire(out lease);
        }

        public RuntimeTemporalHistoryResult TryStoreDecoded(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleReferenceMap references, IReadOnlyList<RuntimeCoherentSampleValue> values, out RuntimeCoherentSampleLease lease)
        {
            return TryStoreDecoded(manifest, references, values, out lease, out _);
        }

        /// <summary>Fully validates incoming values. The mismatch flag distinguishes invalid content from an existing identity conflict.</summary>
        public RuntimeTemporalHistoryResult TryStoreDecoded(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleReferenceMap references, IReadOnlyList<RuntimeCoherentSampleValue> values, out RuntimeCoherentSampleLease lease, out bool canonicalStateMismatch)
        {
            using var marker = ADMISSION_MARKER.Auto();
            lease = null;
            canonicalStateMismatch = false;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_admitting)
                return RuntimeTemporalHistoryResult.Busy;
            _admitting = true;
            try
            {
                return StoreDecoded(manifest, references, values, null, null, out lease, out canonicalStateMismatch);
            }
            finally
            {
                _admitting = false;
            }
        }

        private RuntimeTemporalHistoryResult StoreDecoded(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleReferenceMap references, IReadOnlyList<RuntimeCoherentSampleValue> values, string capturedStateHash, Func<bool> sourceIsCurrent, out RuntimeCoherentSampleLease lease, out bool canonicalStateMismatch)
        {
            lease = null;
            canonicalStateMismatch = false;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (manifest == null || references == null || values == null)
                throw new ArgumentNullException("Coherent admission requires an exact manifest, frozen references and complete values.");
            if (!manifest.Sample.Stream.Equals(Stream))
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (manifest.Sample.Sequence <= RetiredThrough)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (!string.Equals(manifest.Profile.ProfileHash, Profile.ProfileHash, StringComparison.Ordinal))
                return RuntimeTemporalHistoryResult.SchemaMismatch;
            references.ValidateStores(manifest.Stores);
            var scoped = references.WithScope(manifest.Objects, manifest.Dependencies);
            if (!HasCompleteCohort(manifest))
                return RuntimeTemporalHistoryResult.IncompleteState;
            // Reserve the slot copy before consulting custom codec estimators or canonical writers.
            // It is part of the existing canonical workspace charge, not an additional retained allocation.
            var reservation = checked(64L + values.Count * 128L);
            if (!Budget.TryReserve(reservation))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            long retainedBytes = 0;
            try
            {
                var frozen = new RuntimeCoherentSampleValue[values.Count];
                for (var i = 0; i < frozen.Length; i++)
                {
                    frozen[i] = values[i];
                }
                var bytes = EstimateBytes(manifest, frozen);
                var workspace = RuntimeCoherentSampleStateCanonical.EstimateWorkspace(manifest.Objects, frozen);
                if (_disposed || sourceIsCurrent != null && !sourceIsCurrent())
                    return RuntimeTemporalHistoryResult.StaleOwner;
                var additional = checked(bytes + workspace - reservation);
                if (!Budget.TryReserve(additional))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                reservation = checked(reservation + additional);
                // Only this owner's immutable history capture can supply the already computed hash.
                // Public callers always take the canonical validation path.
                var hash = capturedStateHash ?? RuntimeCoherentSampleStateCanonical.CalculateHash(Codecs, scoped.Context, manifest, frozen);
                if (_disposed || sourceIsCurrent != null && !sourceIsCurrent())
                    return RuntimeTemporalHistoryResult.StaleOwner;
                if (manifest.Sample.Sequence <= RetiredThrough)
                    return RuntimeTemporalHistoryResult.HistoryUnavailable;
                if (!string.Equals(hash, manifest.CanonicalStateHash, StringComparison.Ordinal))
                {
                    canonicalStateMismatch = true;
                    return RuntimeTemporalHistoryResult.BaselineMismatch;
                }
                if (_retainedEntries.TryGetValue(manifest.Sample, out var existing))
                {
                    if (!string.Equals(existing.Frame.Manifest.ManifestHash, manifest.ManifestHash, StringComparison.Ordinal))
                        return RuntimeTemporalHistoryResult.BaselineMismatch;
                    return existing.TryAcquire(out lease);
                }
                var reclaimable = _indexed.Count >= _maxIndexedEntries && _indexed[_order.First.Value].Readers == 0 ? 1 : 0;
                if (_retained - reclaimable >= _maxRetainedEntries)
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                var frame = new RuntimeCoherentSampleFrame(Codecs, manifest, scoped, frozen);
                var prepared = new RuntimeCoherentSampleCacheEntry(frame, Budget, bytes, () => ReleaseEntry(manifest.Sample), () => !_disposed);
                var result = prepared.TryAcquire(out lease);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                _retained++;
                _retainedEntries.Add(manifest.Sample, prepared);
                retainedBytes = bytes;
                while (_indexed.Count >= _maxIndexedEntries)
                {
                    var first = _order.First.Value;
                    var evicted = _indexed[first];
                    _order.RemoveFirst();
                    _indexed.Remove(first);
                    evicted.DropIndex();
                }
                _indexed.Add(manifest.Sample, prepared);
                _order.AddLast(manifest.Sample);
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                Budget.Release(reservation - retainedBytes);
            }
        }

        /// <summary>One trusted server history capture supplies the entire cohort; neither latest state nor predicted heads are sampled.</summary>
        public RuntimeTemporalHistoryResult TryCaptureCompleted(RuntimeTemporalHistory history, RuntimeTemporalCaptureHandle capture, RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, RuntimeCoherentSampleBase sampleBase, IReadOnlyList<RuntimeCoherentDependency> dependencies, string inputProofHash, out RuntimeCoherentSampleLease lease)
        {
            using var marker = CAPTURE_MARKER.Auto();
            lease = null;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_admitting)
                return RuntimeTemporalHistoryResult.Busy;
            _admitting = true;
            try
            {
                return CaptureCompleted(history, capture, sample, boundary, sampleBase, dependencies, inputProofHash, out lease);
            }
            finally
            {
                _admitting = false;
            }
        }

        private RuntimeTemporalHistoryResult CaptureCompleted(RuntimeTemporalHistory history, RuntimeTemporalCaptureHandle capture, RuntimeCoherentSampleIdentity sample, RuntimeCoherentSampleBoundary boundary, RuntimeCoherentSampleBase sampleBase, IReadOnlyList<RuntimeCoherentDependency> dependencies, string inputProofHash, out RuntimeCoherentSampleLease lease)
        {
            lease = null;
            if (_disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (history == null || dependencies == null)
                throw new ArgumentNullException("An authoritative sample requires its history owner and explicit dependency list.");
            if (!sample.Stream.Equals(Stream))
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (sample.Sequence <= RetiredThrough)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            if (!boundary.IsValid || capture.Boundary != boundary.CompletedTick || !history.OwnsCapture(capture))
                return RuntimeTemporalHistoryResult.StaleOperation;
            var result = history.TryRead(capture, out var source);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (source)
            {
                // Freeze external dependencies before any custom codec can reenter and mutate the caller's list.
                var dependencyBytes = checked(64L + DEPENDENCY_BYTES * dependencies.Count);
                if (!Budget.TryReserve(dependencyBytes))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                var stagingBytes = dependencyBytes;
                try
                {
                    var frozenDependencies = new RuntimeCoherentDependency[dependencies.Count];
                    for (var i = 0; i < frozenDependencies.Length; i++)
                    {
                        frozenDependencies[i] = dependencies[i];
                    }
                    var additional = checked(ENTRY_BYTES - 64L + STORE_BYTES * source.StoreCount + OBJECT_BYTES * source.ObjectCount + COMPONENT_BYTES * source.ComponentCount);
                    for (var i = 0; i < source.ComponentCount; i++)
                    {
                        additional = checked(additional + (source.SnapshotAt(i)?.EstimatedBytes ?? 0));
                    }
                    if (!Budget.TryReserve(additional))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    stagingBytes = checked(stagingBytes + additional);
                    var stores = new RuntimeTemporalCapturedStore[source.StoreCount];
                    var storeDependencies = new RuntimeCoherentStoreDependency[stores.Length];
                    for (var i = 0; i < stores.Length; i++)
                    {
                        stores[i] = source.TakeStore(i);
                        if (stores[i].Realm != StoreRealm.Server)
                            return RuntimeTemporalHistoryResult.StaleBinding;
                        storeDependencies[i] = new RuntimeCoherentStoreDependency(new NetStoreRef(stores[i].StoreId, stores[i].StoreGeneration), stores[i].StoreRevision);
                    }
                    var objects = new RuntimeCoherentObjectPresence[source.ObjectCount];
                    for (var i = 0; i < objects.Length; i++)
                    {
                        var captured = source.TakeObject(i);
                        var handle = captured.Handle;
                        objects[i] = new RuntimeCoherentObjectPresence(new NetStoreRef(handle.StoreId, handle.StoreGeneration), handle.ObjectId, captured.Incarnation, captured.IsPresent ? RuntimeCoherentPresence.Present : RuntimeCoherentPresence.Absent);
                    }
                    var components = new RuntimeCoherentComponentPresence[source.ComponentCount];
                    var values = new RuntimeCoherentSampleValue[components.Length];
                    for (var i = 0; i < components.Length; i++)
                    {
                        var value = source.ComponentAt(i);
                        var handle = value.Handle;
                        if (!ContainsType(handle.ComponentTypeId) || value.Values != null && !value.Values.IsOwnedBy(Codecs))
                            return RuntimeTemporalHistoryResult.SchemaMismatch;
                        components[i] = new RuntimeCoherentComponentPresence(new NetStoreRef(handle.StoreId, handle.StoreGeneration), handle.ObjectId, handle.ComponentTypeId, value.Incarnation, value.IsPresent ? RuntimeCoherentPresence.Present : RuntimeCoherentPresence.Absent);
                        values[i] = new RuntimeCoherentSampleValue(components[i], value.Values);
                    }
                    if (!HasCompleteSlots(objects, components))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                    var references = RuntimeCoherentSampleReferenceMap.FromCapture(stores, objects, frozenDependencies);
                    var workspace = RuntimeCoherentSampleStateCanonical.EstimateWorkspace(objects, values);
                    if (!Budget.TryReserve(workspace))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    string hash;
                    try
                    {
                        hash = RuntimeCoherentSampleStateCanonical.CalculateHash(Codecs, references.Context, objects, values);
                    }
                    finally
                    {
                        Budget.Release(workspace);
                    }
                    if (history.State != RuntimeTemporalHistoryState.Active || history.HistoryGeneration != capture.HistoryGeneration)
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    var manifest = new RuntimeCoherentSampleManifest(sample, boundary, sampleBase, Profile, hash, inputProofHash, storeDependencies, objects, components, frozenDependencies);
                    return StoreDecoded(manifest, references, values, hash, () => history.State == RuntimeTemporalHistoryState.Active && history.HistoryGeneration == capture.HistoryGeneration, out lease, out _);
                }
                finally
                {
                    Budget.Release(stagingBytes);
                }
            }
        }

        /// <summary>Retires network discoverability and admission. Existing read pins retain immutable values and their charges.</summary>
        public int RetireThrough(ulong sequence)
        {
            if (_disposed || sequence <= RetiredThrough)
                return 0;
            RetiredThrough = sequence;
            var retired = 0;
            var node = _order.First;
            while (node != null)
            {
                var next = node.Next;
                if (node.Value.Sequence <= sequence)
                {
                    var entry = _indexed[node.Value];
                    _indexed.Remove(node.Value);
                    _order.Remove(node);
                    entry.DropIndex();
                    retired++;
                }
                node = next;
            }
            return retired;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var value in _indexed.Values)
            {
                value.DropIndex();
            }
            _indexed.Clear();
            _order.Clear();
            ReleaseOwnerIfRetired();
        }

        private void ReleaseEntry(RuntimeCoherentSampleIdentity sample)
        {
            _retainedEntries.Remove(sample);
            _retained--;
            ReleaseOwnerIfRetired();
        }

        private void ReleaseOwnerIfRetired()
        {
            if (!_disposed || _retained != 0 || _ownerReleased)
                return;
            _ownerReleased = true;
            Budget.Release(OWNER_BYTES);
        }

        private bool HasCompleteCohort(RuntimeCoherentSampleManifest manifest)
        {
            return HasCompleteSlots(manifest.Objects, manifest.Components);
        }

        private bool HasCompleteSlots(IReadOnlyList<RuntimeCoherentObjectPresence> objects, IReadOnlyList<RuntimeCoherentComponentPresence> components)
        {
            if ((long)objects.Count * Profile.ComponentTypeIds.Count != components.Count)
                return false;
            var slots = new HashSet<(NetStoreRef, long, uint)>();
            foreach (var value in components)
            {
                slots.Add((value.Store, value.ObjectId, value.ComponentTypeId));
            }
            foreach (var value in objects)
            {
                foreach (var type in Profile.ComponentTypeIds)
                {
                    if (!slots.Contains((value.Store, value.ObjectId, type)))
                        return false;
                }
            }
            return true;
        }

        private bool ContainsType(uint type)
        {
            foreach (var value in Profile.ComponentTypeIds)
            {
                if (value == type)
                    return true;
            }
            return false;
        }

        private static long EstimateBytes(RuntimeCoherentSampleManifest manifest, IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            var bytes = checked(ENTRY_BYTES + STORE_BYTES * manifest.Stores.Count + OBJECT_BYTES * manifest.Objects.Count + COMPONENT_BYTES * values.Count + DEPENDENCY_BYTES * manifest.Dependencies.Count);
            foreach (var value in values)
            {
                bytes = checked(bytes + (value.Values?.EstimatedBytes ?? 0));
            }
            return bytes;
        }
    }
}
