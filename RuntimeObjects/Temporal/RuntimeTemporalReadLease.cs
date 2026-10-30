using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public readonly struct RuntimeTemporalCapturedComponent
    {
        public readonly RuntimeTemporalComponentHandle Handle;
        public readonly RuntimeComponentValueSnapshot Values;
        public readonly ulong Incarnation;
        public bool IsPresent => Values != null;

        public RuntimeTemporalCapturedComponent(RuntimeTemporalComponentHandle handle, RuntimeComponentValueSnapshot values, ulong incarnation = 1)
        {
            Handle = handle;
            Values = values;
            Incarnation = values == null ? 0 : incarnation;
        }

        public static RuntimeTemporalCapturedComponent Absent(RuntimeTemporalComponentHandle handle) => new(handle, null, 0);
    }

    /// <summary>Private arrays stay owned by the entry. A retained entry has no live Store/GRO/GRC references.</summary>
    public class RuntimeTemporalHistoryEntry
    {
        private readonly RuntimeTemporalHistoryBudget _budget;
        private readonly long _bytes;
        private RuntimeTemporalCapturedStore[] _stores;
        private RuntimeTemporalCapturedComponent[] _components;
        private RuntimeTemporalCapturedObject[] _objects;
        private RuntimeTemporalResourceLease[] _resources;
        private RuntimeTemporalHandleIndex _componentIndex;
        private RuntimeTemporalHandleIndex _objectIndex;
        private bool _indexed = true;
        private int _readers;

        public readonly RuntimeTemporalCaptureHandle Capture;
        public int StoreCount => RequireStores().Length;
        public int ComponentCount => RequireComponents().Length;
        public int ObjectCount => RequireObjects().Length;

        private RuntimeTemporalHistoryEntry(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeTemporalCaptureHandle capture, RuntimeTemporalCapturedStore[] stores, RuntimeTemporalCapturedComponent[] components, RuntimeTemporalCapturedObject[] objects, RuntimeTemporalResourceLease[] resources)
        {
            _budget = budget;
            _bytes = bytes;
            Capture = capture;
            _stores = (RuntimeTemporalCapturedStore[])stores.Clone();
            _components = (RuntimeTemporalCapturedComponent[])components.Clone();
            _objects = objects == null ? Array.Empty<RuntimeTemporalCapturedObject>() : (RuntimeTemporalCapturedObject[])objects.Clone();
            _resources = resources == null ? Array.Empty<RuntimeTemporalResourceLease>() : (RuntimeTemporalResourceLease[])resources.Clone();
            _componentIndex = RuntimeTemporalHandleIndex.CreateComponents(_components);
            _objectIndex = RuntimeTemporalHandleIndex.CreateObjects(_objects);
        }

        /// <summary>Backend factory; the history owner has already reserved bytes for this complete staged graph.</summary>
        public static RuntimeTemporalHistoryEntry CreatePrepared(RuntimeTemporalHistoryBudget budget, long bytes, RuntimeTemporalCaptureHandle capture, RuntimeTemporalCapturedStore[] stores, RuntimeTemporalCapturedComponent[] components, RuntimeTemporalCapturedObject[] objects = null, RuntimeTemporalResourceLease[] resources = null) => new(budget, bytes, capture, stores, components, objects, resources);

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
            _objects = null;
            _componentIndex = default;
            _objectIndex = default;
            var resources = _resources;
            _resources = null;
            _budget.Release(_bytes);
            RuntimeTemporalResourceLeaseCleanup.Release(resources);
        }

        private RuntimeTemporalCapturedStore[] RequireStores() => _stores ?? throw new ObjectDisposedException(nameof(RuntimeTemporalHistoryEntry));
        private RuntimeTemporalCapturedComponent[] RequireComponents() => _components ?? throw new ObjectDisposedException(nameof(RuntimeTemporalHistoryEntry));
        private RuntimeTemporalCapturedObject[] RequireObjects() => _objects ?? throw new ObjectDisposedException(nameof(RuntimeTemporalHistoryEntry));

        public RuntimeTemporalCapturedStore TakeStore(int index) => RequireStores()[index];
        public RuntimeTemporalComponentHandle TakeComponent(int index) => RequireComponents()[index].Handle;
        public GameRuntimeComponent CopyComponent(int index) => RequireComponents()[index].Values?.Copy();
        public RuntimeTemporalCapturedComponent ComponentAt(int index) => RequireComponents()[index];
        public RuntimeTemporalCapturedObject TakeObject(int index) => RequireObjects()[index];

        public bool TryFind(RuntimeTemporalComponentHandle handle, out RuntimeTemporalCapturedComponent component)
        {
            var values = RequireComponents();
            var row = _componentIndex.Find(handle, values);
            component = row < 0 ? default : values[row];
            return row >= 0;
        }

        public bool TryFind(RuntimeTemporalObjectHandle handle, out RuntimeTemporalCapturedObject value)
        {
            var values = RequireObjects();
            var row = _objectIndex.Find(handle, values);
            value = row < 0 ? default : values[row];
            return row >= 0;
        }

        /// <summary>SDK frame composition primitive. The snapshot is immutable; retaining it requires its own accounting.</summary>
        public RuntimeComponentValueSnapshot SnapshotAt(int index) => RequireComponents()[index].Values;

        public T Copy<T>(RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent
        {
            if (TryFind(component, out var captured))
                return captured.Values?.Copy<T>();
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
        public int ObjectCount => RequireEntry().ObjectCount;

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
        public RuntimeTemporalCapturedComponent ComponentAt(int index) => RequireEntry().ComponentAt(index);
        public RuntimeTemporalCapturedObject TakeObject(int index) => RequireEntry().TakeObject(index);
        public bool TryFind(RuntimeTemporalComponentHandle handle, out RuntimeTemporalCapturedComponent component) => RequireEntry().TryFind(handle, out component);
        public bool TryFind(RuntimeTemporalObjectHandle handle, out RuntimeTemporalCapturedObject value) => RequireEntry().TryFind(handle, out value);
        /// <summary>SDK immutable frame composition; normal readers consume independently owned Copy results.</summary>
        public RuntimeComponentValueSnapshot SnapshotAt(int index) => RequireEntry().SnapshotAt(index);
        public T Copy<T>(RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent => RequireEntry().Copy<T>(component);
        public RuntimeTemporalHistoryResult TryRetain(out RuntimeTemporalReadLease lease) => RequireEntry().TryAcquire(out lease);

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

    public static class RuntimeTemporalResourceLeaseCleanup
    {
        public static void Release(IEnumerable<RuntimeTemporalResourceLease> resources)
        {
            if (resources == null)
                return;
            foreach (var resource in resources)
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }

    /// <summary>Operation-local selection over private immutable frame rows. Outputs remain independent copied readonly lists.</summary>
    public readonly struct RuntimeTemporalFrameResourceSelection
    {
        private readonly RuntimeTemporalCapturedComponent[] _values;
        private readonly bool _ordered;

        public RuntimeTemporalFrameResourceSelection(RuntimeTemporalCapturedComponent[] values, int objectCount)
        {
            _values = values;
            _ordered = objectCount > 1;
            for (var i = 1; _ordered && i < values.Length; i++)
            {
                if (CompareOwners(values[i - 1].Handle, values[i].Handle) <= 0)
                    continue;
                _ordered = false;
                break;
            }
        }

        public IReadOnlyList<RuntimeTemporalCapturedComponent> Select(RuntimeTemporalCapturedObject definition)
        {
            if (!_ordered)
                return RuntimeTemporalFrameResourceComponents.Select(_values, definition);
            var first = 0;
            var end = _values.Length;
            while (first < end)
            {
                var middle = first + (end - first) / 2;
                if (CompareOwner(_values[middle].Handle, definition.Handle) < 0)
                    first = middle + 1;
                else
                    end = middle;
            }
            var selected = new List<RuntimeTemporalCapturedComponent>();
            for (var i = first; i < _values.Length && CompareOwner(_values[i].Handle, definition.Handle) == 0; i++)
            {
                selected.Add(_values[i]);
            }
            return selected.AsReadOnly();
        }

        private static int CompareOwners(RuntimeTemporalComponentHandle first, RuntimeTemporalComponentHandle second)
        {
            var result = first.Realm.CompareTo(second.Realm);
            if (result == 0)
                result = first.StoreId.CompareTo(second.StoreId);
            if (result == 0)
                result = first.Epoch.CompareTo(second.Epoch);
            if (result == 0)
                result = first.StoreGeneration.CompareTo(second.StoreGeneration);
            return result == 0 ? first.ObjectId.CompareTo(second.ObjectId) : result;
        }

        private static int CompareOwner(RuntimeTemporalComponentHandle first, RuntimeTemporalObjectHandle second)
        {
            var result = first.Realm.CompareTo(second.Realm);
            if (result == 0)
                result = first.StoreId.CompareTo(second.StoreId);
            if (result == 0)
                result = first.Epoch.CompareTo(second.Epoch);
            if (result == 0)
                result = first.StoreGeneration.CompareTo(second.StoreGeneration);
            return result == 0 ? first.ObjectId.CompareTo(second.ObjectId) : result;
        }
    }

    public static class RuntimeTemporalFrameResourceComponents
    {
        public static IReadOnlyList<RuntimeTemporalCapturedComponent> Select(RuntimeTemporalCapturedComponent[] values, RuntimeTemporalCapturedObject definition)
        {
            var selected = new List<RuntimeTemporalCapturedComponent>();
            foreach (var value in values)
            {
                var handle = value.Handle;
                var owner = definition.Handle;
                if (handle.StoreId.Equals(owner.StoreId) && handle.Realm == owner.Realm && handle.Epoch == owner.Epoch && handle.StoreGeneration == owner.StoreGeneration && handle.ObjectId == owner.ObjectId)
                    selected.Add(value);
            }
            return selected.AsReadOnly();
        }
    }
}
