using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>One immutable selected schema value. Absence is explicit and never reuses the preceding value.</summary>
    public readonly struct RuntimeCoherentSampleValue
    {
        public readonly RuntimeCoherentComponentPresence Slot;
        public readonly RuntimeComponentValueSnapshot Values;

        public RuntimeCoherentSampleValue(RuntimeCoherentComponentPresence slot, RuntimeComponentValueSnapshot values)
        {
            if (!slot.IsValid || (slot.Presence == RuntimeCoherentPresence.Present ? values == null || values.ComponentTypeId != slot.ComponentTypeId : values != null))
                throw new ArgumentException("Canonical values must match the explicit schema slot and presence.");
            Slot = slot;
            Values = values;
        }
    }

    /// <summary>Borrowed immutable frame. Keep its lease alive; Copy returns independently owned component values.</summary>
    public class RuntimeCoherentSampleFrame
    {
        private RuntimeCoherentSampleManifest _manifest;
        private RuntimeCoherentSampleReferenceMap _references;
        private RuntimeCoherentSampleValue[] _values;
        private Dictionary<(NetStoreRef Store, long Object, uint Type), int> _index;
        private readonly RuntimePatchCodecRegistry _codecs;
        public RuntimeCoherentSampleManifest Manifest => RequireManifest();
        public RuntimeCoherentSampleReferenceMap ReferenceMap => _references ?? throw new ObjectDisposedException(nameof(RuntimeCoherentSampleFrame));
        public int Count => RequireValues().Length;

        public RuntimeCoherentSampleFrame(RuntimePatchCodecRegistry codecs, RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleReferenceMap references, IReadOnlyList<RuntimeCoherentSampleValue> values)
        {
            _codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
            _manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            _references = references ?? throw new ArgumentNullException(nameof(references));
            _values = new RuntimeCoherentSampleValue[values.Count];
            _index = new Dictionary<(NetStoreRef, long, uint), int>(values.Count);
            var ordered = true;
            for (var i = 0; i < _values.Length; i++)
            {
                _values[i] = values[i];
                if (i > 0 && RuntimeCoherentSampleStateCanonical.CompareSlots(_values[i - 1].Slot, _values[i].Slot) > 0)
                    ordered = false;
            }
            if (!ordered)
                Array.Sort(_values, (first, second) => RuntimeCoherentSampleStateCanonical.CompareSlots(first.Slot, second.Slot));
            for (var i = 0; i < _values.Length; i++)
            {
                var slot = _values[i].Slot;
                _index.Add((slot.Store, slot.ObjectId, slot.ComponentTypeId), i);
            }
        }

        public RuntimeCoherentSampleValue ComponentAt(int index) => RequireValues()[index];

        public bool TryGet(NetStoreRef store, long objectId, uint componentTypeId, out RuntimeCoherentSampleValue value)
        {
            var values = RequireValues();
            var found = _index.TryGetValue((store, objectId, componentTypeId), out var index);
            value = found ? values[index] : default;
            return found;
        }

        public T Copy<T>(NetStoreRef store, long objectId) where T : GameRuntimeComponent
        {
            RequireValues();
            var type = _codecs.Get(typeof(T)).ComponentTypeId;
            if (!TryGet(store, objectId, type, out var value))
                throw new KeyNotFoundException("The selected component slot is outside this coherent sample.");
            return value.Values?.Copy<T>();
        }

        /// <summary>Cache backend only: invalidates borrowed views before releasing the reservation.</summary>
        public void ReleaseStorage()
        {
            _values = null;
            _index = null;
            _manifest = null;
            _references = null;
        }

        private RuntimeCoherentSampleValue[] RequireValues() => _values ?? throw new ObjectDisposedException(nameof(RuntimeCoherentSampleFrame));
        private RuntimeCoherentSampleManifest RequireManifest() => _manifest ?? throw new ObjectDisposedException(nameof(RuntimeCoherentSampleFrame));
    }

    /// <summary>One independently releasable owner-thread pin. Decoding is not evidence of confirmed application.</summary>
    public class RuntimeCoherentSampleLease : IDisposable
    {
        private RuntimeCoherentSampleCacheEntry _entry;
        private Action _release;
        public bool IsReleased => _entry == null;
        public RuntimeCoherentSampleFrame Frame => RequireEntry().Frame;

        private RuntimeCoherentSampleLease(RuntimeCoherentSampleCacheEntry entry)
        {
            _entry = entry ?? throw new ArgumentNullException(nameof(entry));
        }

        public RuntimeTemporalHistoryResult TryRetain(out RuntimeCoherentSampleLease lease) => TryAcquire(RequireEntry(), out lease, true);

        public static RuntimeTemporalHistoryResult TryAcquire(RuntimeCoherentSampleCacheEntry entry, out RuntimeCoherentSampleLease lease, bool retainedReader = false)
        {
            lease = null;
            var result = entry.TryAcquirePin(out var release, retainedReader);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                lease = new RuntimeCoherentSampleLease(entry);
                lease._release = release;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                release();
                throw;
            }
        }

        public void Dispose()
        {
            var entry = _entry;
            if (entry == null)
                return;
            _entry = null;
            var release = _release;
            _release = null;
            release();
        }

        private RuntimeCoherentSampleCacheEntry RequireEntry() => _entry ?? throw new ObjectDisposedException(nameof(RuntimeCoherentSampleLease));
    }

    /// <summary>Cache backend; eviction removes discoverability, while outstanding pins retain bytes and values.</summary>
    public class RuntimeCoherentSampleCacheEntry
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly long _bytes;
        private readonly Func<bool> _isOwnerCurrent;
        private Action _released;
        private bool _indexed = true;
        private int _readers;
        public readonly RuntimeCoherentSampleFrame Frame;
        public int Readers => _readers;

        public RuntimeCoherentSampleCacheEntry(RuntimeCoherentSampleFrame frame, RuntimeTemporalHistoryBudget budget, long bytes, Action released, Func<bool> isOwnerCurrent)
        {
            Frame = frame;
            _budget = budget;
            _bytes = bytes;
            _released = released;
            _isOwnerCurrent = isOwnerCurrent;
        }

        public RuntimeTemporalHistoryResult TryAcquire(out RuntimeCoherentSampleLease lease)
        {
            return RuntimeCoherentSampleLease.TryAcquire(this, out lease);
        }

        public RuntimeTemporalHistoryResult TryAcquirePin(out Action release, bool retainedReader = false)
        {
            release = null;
            if (!_isOwnerCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (!_indexed && (!retainedReader || _readers == 0))
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            var result = _budget.TryAcquireLease();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var released = false;
                release = () =>
                {
                    if (released)
                        return;
                    released = true;
                    ReleaseReader();
                };
                _readers++;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                _budget.ReleaseLease();
                throw;
            }
        }

        public void DropIndex()
        {
            if (!_indexed)
                return;
            _indexed = false;
            if (_readers == 0)
                ReleaseStorage();
        }

        private void ReleaseReader()
        {
            if (_readers <= 0)
                throw new InvalidOperationException("A coherent sample pin has already been released.");
            _readers--;
            _budget.ReleaseLease();
            if (!_indexed && _readers == 0)
                ReleaseStorage();
        }

        private void ReleaseStorage()
        {
            Frame.ReleaseStorage();
            _budget.Release(_bytes);
            var released = _released;
            _released = null;
            released?.Invoke();
        }
    }
}
