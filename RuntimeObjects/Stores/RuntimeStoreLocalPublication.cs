using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using Unity.Collections;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    /// <summary>A preallocated local-only notification. It never drains ordinary dirty queues or commits authority.</summary>
    public class RuntimeStoreLocalPublication : IDisposable
    {
        private RuntimeStore _store;
        private NativeArray<ObjectComponentDirty> _changes;
        private bool _advanced;
        private bool _notified;
        private RuntimeStoreTemporalOwnership _ownership;
        private readonly uint _epoch;
        private readonly uint _generation;

        public int Count => _changes.IsCreated ? _changes.Length : 0;
        public bool IsCurrent => _store != null && !_ownership.Retired && !_store.Retired && _store.Epoch == _epoch && _store.StoreGeneration == _generation;
        public bool CanAdvance => IsCurrent && !_advanced && (Count == 0 || _store.DirtyPublishVersion != ulong.MaxValue);

        public RuntimeStoreLocalPublication(RuntimeStore store, ObjectComponentDirty[] changes)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _ownership = store.TemporalOwnership;
            _epoch = store.Epoch;
            _generation = store.StoreGeneration;
            if (changes.Length != 0 && store.DirtyPublishVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal local publication exhausted the dirty version range.");
            _changes = new NativeArray<ObjectComponentDirty>(changes, Allocator.Persistent);
        }

        public void Advance()
        {
            if (!CanAdvance)
                throw new InvalidOperationException("A local publication can advance once.");
            _advanced = true;
            if (Count != 0)
                _store.AdvanceLocalPublication();
        }

        public void Notify()
        {
            if (_store == null || !_advanced || _notified)
                throw new InvalidOperationException("A local publication must advance before its single notification.");
            _notified = true;
            if (!IsCurrent)
                return;
            if (Count != 0)
                _store.NotifyLocalPublication(_changes);
        }

        public void Dispose()
        {
            _store = null;
            _ownership = null;
            if (_changes.IsCreated)
                _changes.Dispose();
        }
    }

    public partial class RuntimeStore
    {
        /// <summary>SDK cohort owner calls this only after every selected value has been installed.</summary>
        public void AdvanceLocalPublication()
        {
            if (DirtyPublishVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal local publication exhausted the dirty version range.");
            DirtyPublishVersion++;
        }

        public void NotifyLocalPublication(NativeArray<ObjectComponentDirty> changes)
        {
            var ownership = _temporalOwnership;
            var epoch = Epoch;
            var generation = StoreGeneration;
            var version = DirtyPublishVersion;
            _componentChangesDispatcher.Invoke(changes);
            if (Retired || !ReferenceEquals(_temporalOwnership, ownership) || ownership?.Retired == true || Epoch != epoch || StoreGeneration != generation)
                return;
            _dirtyPublishCompletedDispatcher.Invoke(new RuntimeStoreDirtyPublish(generation, version, RuntimeStoreDirtyKinds.ComponentData | RuntimeStoreDirtyKinds.Presentation));
        }
    }
}
