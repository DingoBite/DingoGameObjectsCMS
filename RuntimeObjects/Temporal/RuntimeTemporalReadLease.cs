using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public readonly struct RuntimeTemporalCapturedComponent
    {
        public readonly RuntimeTemporalComponentHandle Handle;
        public readonly RuntimeComponentValueSnapshot Values;

        public RuntimeTemporalCapturedComponent(RuntimeTemporalComponentHandle handle, RuntimeComponentValueSnapshot values)
        {
            Handle = handle;
            Values = values;
        }
    }

    /// <summary>Private arrays stay owned by the entry. A retained entry has no live Store/GRO/GRC references.</summary>
    public class RuntimeTemporalHistoryEntry
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly long _bytes;
        private RuntimeTemporalCapturedStore[] _stores;
        private RuntimeTemporalCapturedComponent[] _components;
        private bool _indexed = true;
        private int _readers;

        public readonly RuntimeTemporalCaptureHandle Capture;
        public int StoreCount => RequireStores().Length;
        public int ComponentCount => RequireComponents().Length;

        private RuntimeTemporalHistoryEntry(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeTemporalCaptureHandle capture, RuntimeTemporalCapturedStore[] stores, RuntimeTemporalCapturedComponent[] components)
        {
            _budget = budget;
            _bytes = bytes;
            Capture = capture;
            _stores = (RuntimeTemporalCapturedStore[])stores.Clone();
            _components = (RuntimeTemporalCapturedComponent[])components.Clone();
        }

        /// <summary>Backend factory; the history owner has already reserved bytes for this complete staged graph.</summary>
        public static RuntimeTemporalHistoryEntry CreatePrepared(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeTemporalCaptureHandle capture, RuntimeTemporalCapturedStore[] stores, RuntimeTemporalCapturedComponent[] components) => new(budget, bytes, capture, stores, components);

        public RuntimeTemporalHistoryResult TryAcquire(out RuntimeTemporalReadLease lease)
        {
            return RuntimeTemporalReadLease.TryAcquire(this, out lease);
        }

        /// <summary>Reserves an independently releasable pin. Its one-use release cannot consume another reader's pin.</summary>
        public RuntimeTemporalHistoryResult TryAcquirePin(out Action release)
        {
            release = null;
            if (!_indexed)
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
                throw new InvalidOperationException("A temporal entry has no reader to release.");
            _readers--;
            _budget.ReleaseLease();
            if (!_indexed && _readers == 0)
                ReleaseStorage();
        }

        private void ReleaseStorage()
        {
            _stores = null;
            _components = null;
            _budget.Release(_bytes);
        }

        private RuntimeTemporalCapturedStore[] RequireStores() => _stores ?? throw new ObjectDisposedException(nameof(RuntimeTemporalHistoryEntry));
        private RuntimeTemporalCapturedComponent[] RequireComponents() => _components ?? throw new ObjectDisposedException(nameof(RuntimeTemporalHistoryEntry));

        public RuntimeTemporalCapturedStore TakeStore(int index) => RequireStores()[index];
        public RuntimeTemporalComponentHandle TakeComponent(int index) => RequireComponents()[index].Handle;
        public GameRuntimeComponent CopyComponent(int index) => RequireComponents()[index].Values.Copy();

        /// <summary>SDK frame composition primitive. The snapshot is immutable; retaining it requires its own accounting.</summary>
        public RuntimeComponentValueSnapshot SnapshotAt(int index) => RequireComponents()[index].Values;

        public T Copy<T>(RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent
        {
            foreach (var captured in RequireComponents())
            {
                if (captured.Handle.Equals(component))
                    return captured.Values.Copy<T>();
            }
            throw new KeyNotFoundException("The component enrolment is absent from this captured boundary.");
        }
    }

    /// <summary>Owner-thread read pin. Returned components are caller-owned copies, never borrowed historical values.</summary>
    public class RuntimeTemporalReadLease : IDisposable
    {
        private RuntimeTemporalHistoryEntry _entry;
        private Action _release;
        public bool IsReleased => _entry == null;
        public RuntimeTemporalCaptureHandle Capture => RequireEntry().Capture;
        public int StoreCount => RequireEntry().StoreCount;
        public int ComponentCount => RequireEntry().ComponentCount;

        private RuntimeTemporalReadLease(RuntimeTemporalHistoryEntry entry, Action release)
        {
            _entry = entry;
            _release = release;
        }

        public static RuntimeTemporalHistoryResult TryAcquire(RuntimeTemporalHistoryEntry entry, out RuntimeTemporalReadLease lease)
        {
            if (entry == null)
                throw new ArgumentNullException(nameof(entry));
            lease = null;
            var result = entry.TryAcquirePin(out var release);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                lease = new RuntimeTemporalReadLease(entry, release);
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                release();
                throw;
            }
        }

        public RuntimeTemporalCapturedStore TakeStore(int index) => RequireEntry().TakeStore(index);
        public RuntimeTemporalComponentHandle TakeComponent(int index) => RequireEntry().TakeComponent(index);
        public GameRuntimeComponent CopyComponent(int index) => RequireEntry().CopyComponent(index);
        /// <summary>SDK immutable frame composition; normal readers consume independently owned Copy results.</summary>
        public RuntimeComponentValueSnapshot SnapshotAt(int index) => RequireEntry().SnapshotAt(index);
        public T Copy<T>(RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent => RequireEntry().Copy<T>(component);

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

        private RuntimeTemporalHistoryEntry RequireEntry()
        {
            return _entry ?? throw new ObjectDisposedException(nameof(RuntimeTemporalReadLease));
        }
    }
}
