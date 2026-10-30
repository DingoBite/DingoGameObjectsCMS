using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public class RuntimeTemporalComponentBinding
    {
        public readonly RuntimeTemporalStoreSelection Selection;
        public readonly RuntimeTemporalComponentHandle Handle;
        public readonly RuntimeComponentPatchCodec Codec;
        public readonly bool InitiallyPresent;
        public GameRuntimeObject RuntimeObject { get; private set; }
        public GameRuntimeComponent Component { get; private set; }
        public ulong Incarnation { get; private set; }
        public ulong LastIncarnation { get; private set; }

        public bool IsCurrent => Selection.IsCurrent && (Selection.Store.TryTakeRO(Handle.ObjectId, out var current) ? ReferenceEquals(current, RuntimeObject) && ReferenceEquals(current.GetById(Handle.ComponentTypeId), Component) : RuntimeObject == null && Component == null);

        public RuntimeTemporalComponentBinding(RuntimeTemporalStoreSelection selection, RuntimeTemporalComponentHandle handle, RuntimeComponentPatchCodec codec, GameRuntimeObject runtimeObject, GameRuntimeComponent component)
        {
            Selection = selection;
            Handle = handle;
            Codec = codec;
            InitiallyPresent = component != null;
            RefreshLive(runtimeObject, component, component == null ? 0ul : 1ul);
        }

        public ulong AllocateIncarnation()
        {
            if (LastIncarnation == ulong.MaxValue)
                throw new InvalidOperationException("Temporal component incarnation range is exhausted.");
            return ++LastIncarnation;
        }

        public void RefreshLive(GameRuntimeObject runtimeObject, GameRuntimeComponent component, ulong incarnation)
        {
            Selection.Ownership.InvalidateValidation();
            RuntimeObject = runtimeObject;
            Component = component;
            Incarnation = component == null ? 0 : incarnation;
            LastIncarnation = Math.Max(LastIncarnation, incarnation);
        }
    }

    /// <summary>
    /// Registration and bounded completed-boundary history. The domain owner completes all work before
    /// capture. This owner never flushes Stores, restores live values or supplies simulation clocks.
    /// </summary>
    public class RuntimeTemporalHistory : IDisposable
    {
        public const long OWNER_BYTES = 256;
        public const long STORE_BYTES = 128;
        public const long SCHEMA_BYTES = 128;
        public const long BINDING_BYTES = 192;
        public const long ENTRY_BYTES = 192;
        public const long COMPONENT_RECORD_BYTES = 192;
        public const long OBJECT_RECORD_BYTES = 512;

        private readonly object _identity = new();
        private RuntimePatchCodecRegistry _registry;
        private readonly RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalStoreSelection[] _stores;
        private RuntimeTemporalComponentBinding[] _bindings;
        private readonly List<RuntimeTemporalObjectBinding> _objects = new();
        private RuntimeTemporalHistoryEntry[] _ring;
        private readonly long _ownerBytes;
        private int _first;
        private ulong _lastCaptureId;
        private ulong _lastEnrolmentId;
        private bool _captureInProgress;
        private RuntimeTemporalState _temporalState;

        public RuntimeTemporalHistoryState State { get; private set; }
        public int Count { get; private set; }
        public ulong HistoryGeneration { get; private set; } = 1;

        public RuntimeTemporalHistory(RuntimePatchCodecRegistry registry, RuntimeTemporalHistoryBudget budget, int capacity, int maxBindings, params RuntimeTemporalStoreSelection[] selections)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _budget = budget ?? throw new ArgumentNullException(nameof(budget));
            if (capacity <= 0 || maxBindings <= 0)
                throw new ArgumentOutOfRangeException(capacity <= 0 ? nameof(capacity) : nameof(maxBindings));
            if (selections == null || selections.Length == 0)
                throw new ArgumentException("Temporal history requires selected Stores.", nameof(selections));
            _stores = (RuntimeTemporalStoreSelection[])selections.Clone();
            var unique = new HashSet<RuntimeStore>();
            var schemas = 0;
            foreach (var selection in _stores)
            {
                if (selection == null || !selection.IsCurrent || !unique.Add(selection.Store))
                    throw new ArgumentException("Temporal history requires unique live Store selections.", nameof(selections));
                for (var i = 0; i < selection.Count; i++)
                {
                    var codec = registry.Get(selection.TakeType(i));
                    if (!codec.SupportsPreparedSchemaRestore || !codec.SupportsSchemaValueEstimate)
                        throw new NotSupportedException($"Temporal schema '{codec.ComponentRuntimeType.FullName}' requires owned restore and memory accounting.");
                }
                schemas = checked(schemas + selection.Count);
            }
            Array.Sort(_stores, CompareSelections);
            _ownerBytes = checked(OWNER_BYTES + capacity * 16L + maxBindings * BINDING_BYTES + _stores.Length * STORE_BYTES + schemas * SCHEMA_BYTES);
            if (!budget.TryReserve(_ownerBytes))
                throw new InvalidOperationException("Temporal budget cannot reserve registration metadata.");
            var registered = 0;
            try
            {
                _bindings = new RuntimeTemporalComponentBinding[maxBindings];
                _ring = new RuntimeTemporalHistoryEntry[capacity];
                foreach (var selection in _stores)
                {
                    selection.Ownership.Register(this, RetireFromStore);
                    registered++;
                }
            }
            catch
            {
                for (var i = 0; i < registered; i++)
                {
                    _stores[i].Ownership.Unregister(this);
                }
                budget.Release(_ownerBytes);
                throw;
            }
        }

        public RuntimeTemporalHistoryResult TryEnrol<T>(RuntimeStore store, long objectId, out RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent
        {
            component = default;
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_captureInProgress || _temporalState != null)
                return RuntimeTemporalHistoryResult.Busy;
            var selection = FindSelection(store);
            if (selection == null || !selection.Contains(typeof(T)))
                return RuntimeTemporalHistoryResult.ComponentNotSelected;
            var codec = _registry.Get(typeof(T));
            var free = -1;
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                if (binding == null)
                {
                    free = i;
                    continue;
                }
                if (ReferenceEquals(binding.Selection, selection) && binding.Handle.ObjectId == objectId && binding.Handle.ComponentTypeId == codec.ComponentTypeId)
                {
                    component = binding.Handle;
                    return binding.IsCurrent ? RuntimeTemporalHistoryResult.AlreadyEnrolled : RuntimeTemporalHistoryResult.StaleBinding;
                }
            }
            if (free < 0)
                return RuntimeTemporalHistoryResult.BindingLimitExceeded;
            if (!store.TryTakeRO(objectId, out var runtimeObject) || !runtimeObject.TryGetById(codec.ComponentTypeId, out var value) || value == null || value.GetType() != typeof(T))
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (_lastEnrolmentId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal enrolment identity range is exhausted.");
            var ownsLifecycle = _objects.Exists(item => ReferenceEquals(item.Selection, selection) && item.Handle.ObjectId == objectId);
            if (!(ownsLifecycle ? selection.Ownership.TryClaimPresence(this, objectId, codec.ComponentTypeId) : selection.Ownership.TryClaim(this, objectId, codec.ComponentTypeId)))
                return RuntimeTemporalHistoryResult.WriterConflict;
            try
            {
                component = new RuntimeTemporalComponentHandle(_identity, _lastEnrolmentId + 1, store, objectId, codec.ComponentTypeId);
                _bindings[free] = new RuntimeTemporalComponentBinding(selection, component, codec, runtimeObject, value);
                _lastEnrolmentId++;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                selection.Ownership.Release(this, objectId, codec.ComponentTypeId);
                throw;
            }
        }

        /// <summary>Explicitly reserves an absent component slot, including while an initialized state is idle.</summary>
        public RuntimeTemporalHistoryResult TryReserve<T>(RuntimeStore store, long objectId, out RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent
        {
            component = default;
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_captureInProgress || _temporalState != null && _temporalState.HasOpenOperation)
                return RuntimeTemporalHistoryResult.Busy;
            var selection = FindSelection(store);
            if (selection == null || !selection.Contains(typeof(T)))
                return RuntimeTemporalHistoryResult.ComponentNotSelected;
            var codec = _registry.Get(typeof(T));
            var free = -1;
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                if (binding == null)
                {
                    free = i;
                    continue;
                }
                if (ReferenceEquals(binding.Selection, selection) && binding.Handle.ObjectId == objectId && binding.Handle.ComponentTypeId == codec.ComponentTypeId)
                {
                    component = binding.Handle;
                    return binding.IsCurrent ? RuntimeTemporalHistoryResult.AlreadyEnrolled : RuntimeTemporalHistoryResult.StaleBinding;
                }
            }
            if (free < 0)
                return RuntimeTemporalHistoryResult.BindingLimitExceeded;
            store.TryTakeRO(objectId, out var runtimeObject);
            var value = runtimeObject?.GetById(codec.ComponentTypeId);
            if (_temporalState != null && value != null)
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (_lastEnrolmentId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal enrolment identity range is exhausted.");
            if (!selection.Ownership.TryClaimPresence(this, objectId, codec.ComponentTypeId))
                return RuntimeTemporalHistoryResult.WriterConflict;
            component = new RuntimeTemporalComponentHandle(_identity, _lastEnrolmentId + 1, store, objectId, codec.ComponentTypeId);
            var prepared = new RuntimeTemporalComponentBinding(selection, component, codec, runtimeObject, value);
            var result = _temporalState == null ? RuntimeTemporalHistoryResult.Success : _temporalState.AdoptComponentBinding(prepared);
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                selection.Ownership.ReleaseUnpublishedClaim(this, objectId, codec.ComponentTypeId);
                component = default;
                return result;
            }
            _bindings[free] = prepared;
            _lastEnrolmentId++;
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalHistoryResult TryOwnObject(RuntimeStore store, long objectId, RuntimeTemporalLifecycleOwner owner, out RuntimeTemporalObjectHandle handle) => TryBindObject(store, objectId, owner, true, out handle);
        public RuntimeTemporalHistoryResult TryBindLifecycle(RuntimeStore store, long objectId, RuntimeTemporalLifecycleOwner owner, out RuntimeTemporalObjectHandle handle) => TryBindObject(store, objectId, owner, false, out handle);

        private RuntimeTemporalHistoryResult TryBindObject(RuntimeStore store, long objectId, RuntimeTemporalLifecycleOwner owner, bool ownsStructure, out RuntimeTemporalObjectHandle handle)
        {
            handle = default;
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_captureInProgress || _temporalState != null && _temporalState.HasOpenOperation)
                return RuntimeTemporalHistoryResult.Busy;
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            var selection = FindSelection(store);
            if (selection == null)
                return RuntimeTemporalHistoryResult.ComponentNotSelected;
            foreach (var existing in _objects)
            {
                if (ReferenceEquals(existing.Selection, selection) && existing.Handle.ObjectId == objectId)
                {
                    handle = existing.Handle;
                    return existing.IsCurrent && ReferenceEquals(existing.LifecycleOwner, owner) && existing.OwnsStructure == ownsStructure ? RuntimeTemporalHistoryResult.AlreadyEnrolled : RuntimeTemporalHistoryResult.WriterConflict;
                }
            }
            if (_objects.Count >= _bindings.Length)
                return RuntimeTemporalHistoryResult.BindingLimitExceeded;
            store.TryTakeRO(objectId, out var value);
            if (_temporalState != null && value != null)
                return RuntimeTemporalHistoryResult.StaleBinding;
            if (ownsStructure && value != null)
            {
                foreach (var component in value.Components)
                {
                    if (component == null || !selection.Contains(component.GetType()) || !HasBinding(selection, objectId, _registry.Get(component.GetType()).ComponentTypeId))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                }
            }
            if (_lastEnrolmentId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal enrolment identity range is exhausted.");
            if (!_budget.TryReserve(OBJECT_RECORD_BYTES))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            if (ownsStructure && !selection.Ownership.TryClaimStructure(this, objectId))
            {
                _budget.Release(OBJECT_RECORD_BYTES);
                return RuntimeTemporalHistoryResult.WriterConflict;
            }
            var upgraded = new List<RuntimeTemporalComponentBinding>();
            foreach (var binding in _bindings)
            {
                if (binding == null || !ReferenceEquals(binding.Selection, selection) || binding.Handle.ObjectId != objectId || selection.Ownership.IsPresenceOwner(this, objectId, binding.Handle.ComponentTypeId))
                    continue;
                if (!selection.Ownership.TryClaimPresence(this, objectId, binding.Handle.ComponentTypeId))
                {
                    ReleasePresenceUpgrades(upgraded);
                    if (ownsStructure)
                        selection.Ownership.ReleaseStructure(this, objectId);
                    _budget.Release(OBJECT_RECORD_BYTES);
                    return RuntimeTemporalHistoryResult.WriterConflict;
                }
                upgraded.Add(binding);
            }
            handle = new RuntimeTemporalObjectHandle(_identity, _lastEnrolmentId + 1, store, objectId);
            var prepared = new RuntimeTemporalObjectBinding(selection, handle, owner, ownsStructure, value);
            var result = _temporalState == null ? RuntimeTemporalHistoryResult.Success : _temporalState.AdoptObjectBinding(prepared);
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                _budget.Release(OBJECT_RECORD_BYTES);
                ReleasePresenceUpgrades(upgraded);
                if (ownsStructure)
                    selection.Ownership.ReleaseStructure(this, objectId);
                handle = default;
                return result;
            }
            _objects.Add(prepared);
            _lastEnrolmentId++;
            return RuntimeTemporalHistoryResult.Success;
        }

        private void ReleasePresenceUpgrades(List<RuntimeTemporalComponentBinding> upgraded)
        {
            foreach (var binding in upgraded)
            {
                binding.Selection.Ownership.ReleasePresence(this, binding.Handle.ObjectId, binding.Handle.ComponentTypeId);
            }
        }

        private bool HasBinding(RuntimeTemporalStoreSelection selection, long objectId, uint typeId)
        {
            foreach (var binding in _bindings)
            {
                if (binding != null && ReferenceEquals(binding.Selection, selection) && binding.Handle.ObjectId == objectId && binding.Handle.ComponentTypeId == typeId)
                    return true;
            }
            return false;
        }

        public RuntimeTemporalHistoryResult Unenrol(RuntimeTemporalComponentHandle component)
        {
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_captureInProgress || _temporalState != null)
                return RuntimeTemporalHistoryResult.Busy;
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                if (binding == null || !binding.Handle.Equals(component))
                    continue;
                if (_objects.Exists(item => ReferenceEquals(item.Selection, binding.Selection) && item.Handle.ObjectId == component.ObjectId))
                    return RuntimeTemporalHistoryResult.WriterConflict;
                binding.Selection.Ownership.Release(this, component.ObjectId, component.ComponentTypeId);
                _bindings[i] = null;
                return RuntimeTemporalHistoryResult.Success;
            }
            return RuntimeTemporalHistoryResult.StaleBinding;
        }

        public RuntimeTemporalHistoryResult CaptureCompleted(ulong boundary, out RuntimeTemporalCaptureHandle capture)
        {
            capture = default;
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (HasRecoveryFailure())
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            if (_captureInProgress || (_temporalState != null && _temporalState.HasOpenOperation))
                return RuntimeTemporalHistoryResult.Busy;
            if (_lastCaptureId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal capture identity range is exhausted.");
            _captureInProgress = true;
            long reserved = 0;
            var resources = new List<RuntimeTemporalResourceLease>();
            try
            {
                var selected = new List<RuntimeTemporalComponentBinding>();
                foreach (var binding in _bindings)
                {
                    if (binding == null)
                        continue;
                    if (!binding.IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    selected.Add(binding);
                }
                selected.Sort(CompareBindings);
                var writeVersions = new ulong[selected.Count];
                for (var i = 0; i < selected.Count; i++)
                {
                    var binding = selected[i];
                    writeVersions[i] = binding.Selection.Ownership.GetWriteVersion(binding.Handle.ObjectId, binding.Handle.ComponentTypeId);
                }
                var objects = new RuntimeTemporalCapturedObject[_objects.Count];
                var bytes = checked(ENTRY_BYTES + _stores.Length * STORE_BYTES + selected.Count * COMPONENT_RECORD_BYTES + objects.Length * OBJECT_RECORD_BYTES + RuntimeTemporalHandleIndex.EstimatedBytes(selected.Count) + RuntimeTemporalHandleIndex.EstimatedBytes(objects.Length));
                for (var i = 0; i < objects.Length; i++)
                {
                    if (!_objects[i].IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    objects[i] = _objects[i].Capture();
                }
                foreach (var binding in selected)
                {
                    if (binding.Component == null)
                        continue;
                    var estimate = binding.Codec.EstimateSchemaValueBytes(binding.Component);
                    if (!IsCurrent())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (!binding.IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    bytes = checked(bytes + estimate);
                }
                // Staging is reserved before copying. The required window is never destroyed to fund staging.
                if (!_budget.TryReserve(bytes))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                reserved = bytes;
                var stores = new RuntimeTemporalCapturedStore[_stores.Length];
                for (var i = 0; i < _stores.Length; i++)
                {
                    if (_stores[i].Store.IsFlushInProgress)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    stores[i] = new RuntimeTemporalCapturedStore(_stores[i].Store);
                }
                var values = new RuntimeTemporalCapturedComponent[selected.Count];
                var ownedBytes = checked(ENTRY_BYTES + stores.Length * STORE_BYTES + values.Length * COMPONENT_RECORD_BYTES + objects.Length * OBJECT_RECORD_BYTES + RuntimeTemporalHandleIndex.EstimatedBytes(values.Length) + RuntimeTemporalHandleIndex.EstimatedBytes(objects.Length));
                for (var i = 0; i < selected.Count; i++)
                {
                    if (selected[i].Component == null)
                    {
                        values[i] = RuntimeTemporalCapturedComponent.Absent(selected[i].Handle);
                        continue;
                    }
                    var snapshot = new RuntimeComponentValueSnapshot(_registry, selected[i].Component);
                    if (!IsCurrent())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (!selected[i].IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    values[i] = new RuntimeTemporalCapturedComponent(selected[i].Handle, snapshot, selected[i].Incarnation);
                    var estimate = snapshot.EstimatedBytes;
                    if (!IsCurrent())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    ownedBytes = checked(ownedBytes + estimate);
                }
                var resourceSelection = new RuntimeTemporalFrameResourceSelection(values, objects.Length);
                for (var i = 0; i < objects.Length; i++)
                {
                    if (!objects[i].IsPresent)
                        continue;
                    var resource = _objects[i].LifecycleOwner.Retain(objects[i], resourceSelection.Select(objects[i]));
                    if (resource != null)
                        resources.Add(resource);
                    if (!IsCurrent())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (resource == null)
                        continue;
                    var cost = resource.EstimatedBytes;
                    if (!IsCurrent())
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    if (cost < 0)
                        throw new InvalidOperationException("A temporal resource lease reported a negative memory cost.");
                    ownedBytes = checked(ownedBytes + cost + 64);
                }
                if (!IsCurrent())
                    return RuntimeTemporalHistoryResult.StaleOwner;
                foreach (var binding in selected)
                {
                    if (!binding.IsCurrent)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                }
                if (!SelectedWriteVersionsMatch(selected, writeVersions))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                for (var i = 0; i < stores.Length; i++)
                {
                    if (!stores[i].Matches(_stores[i].Store) || _stores[i].Store.IsFlushInProgress)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                }
                if (ownedBytes > reserved)
                {
                    if (!_budget.TryReserve(ownedBytes - reserved))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                }
                else
                    _budget.Release(reserved - ownedBytes);
                reserved = ownedBytes;
                var handle = new RuntimeTemporalCaptureHandle(_identity, _lastCaptureId + 1, boundary, HistoryGeneration);
                var entry = RuntimeTemporalHistoryEntry.CreatePrepared(_budget, ownedBytes, handle, stores, values, objects, resources.ToArray());
                resources.Clear();
                if (Count == _ring.Length)
                {
                    var previous = _ring[_first];
                    _ring[_first] = entry;
                    _first = (_first + 1) % _ring.Length;
                    previous.DropIndex();
                }
                else
                {
                    _ring[(_first + Count) % _ring.Length] = entry;
                    Count++;
                }
                _lastCaptureId++;
                reserved = 0;
                capture = handle;
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                if (reserved != 0)
                    _budget.Release(reserved);
                RuntimeTemporalResourceLeaseCleanup.Release(resources);
                _captureInProgress = false;
            }
        }

        public RuntimeTemporalHistoryResult TryRead(RuntimeTemporalCaptureHandle capture, out RuntimeTemporalReadLease lease)
        {
            lease = null;
            if (!IsCurrent() || !capture.BelongsTo(_identity))
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (capture.HistoryGeneration != HistoryGeneration)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            for (var i = 0; i < Count; i++)
            {
                var entry = _ring[(_first + i) % _ring.Length];
                if (entry.Capture.Equals(capture))
                    return entry.TryAcquire(out lease);
            }
            return RuntimeTemporalHistoryResult.HistoryUnavailable;
        }

        private bool SelectedWriteVersionsMatch(List<RuntimeTemporalComponentBinding> selected, ulong[] writeVersions)
        {
            for (var i = 0; i < selected.Count; i++)
            {
                var binding = selected[i];
                if (binding.Selection.Ownership.GetWriteVersion(binding.Handle.ObjectId, binding.Handle.ComponentTypeId) != writeVersions[i])
                    return false;
            }
            return true;
        }

        public void Reset()
        {
            if (!IsCurrent())
                throw new ObjectDisposedException(nameof(RuntimeTemporalHistory));
            if (_captureInProgress)
                throw new InvalidOperationException("Temporal history cannot reset during capture.");
            if (HistoryGeneration == ulong.MaxValue)
                throw new InvalidOperationException("Temporal history generation range is exhausted.");
            _temporalState?.Dispose();
            ClearIndex();
            HistoryGeneration++;
        }

        public void Dispose()
        {
            if (State == RuntimeTemporalHistoryState.Disposed)
                return;
            if (State == RuntimeTemporalHistoryState.Active)
                Close(RuntimeTemporalHistoryState.Disposed);
            else
                State = RuntimeTemporalHistoryState.Disposed;
        }

        private bool IsCurrent()
        {
            if (State != RuntimeTemporalHistoryState.Active)
                return false;
            foreach (var store in _stores)
            {
                if (!store.IsCurrent)
                {
                    Close(RuntimeTemporalHistoryState.Retired);
                    return false;
                }
            }
            return true;
        }

        private bool HasRecoveryFailure()
        {
            foreach (var selection in _stores)
            {
                if (selection.Ownership.IsRecoveryFailed(this))
                    return true;
            }
            return false;
        }

        private void RetireFromStore()
        {
            if (State == RuntimeTemporalHistoryState.Active)
                Close(RuntimeTemporalHistoryState.Retired);
        }

        private void Close(RuntimeTemporalHistoryState state)
        {
            State = state;
            _temporalState?.Dispose();
            ClearIndex();
            Array.Clear(_bindings, 0, _bindings.Length);
            _budget.Release(_objects.Count * OBJECT_RECORD_BYTES);
            _objects.Clear();
            foreach (var selection in _stores)
            {
                selection.Ownership.Unregister(this);
            }
            _stores = Array.Empty<RuntimeTemporalStoreSelection>();
            _bindings = Array.Empty<RuntimeTemporalComponentBinding>();
            _ring = Array.Empty<RuntimeTemporalHistoryEntry>();
            _registry = null;
            _budget.Release(_ownerBytes);
        }

        public RuntimeTemporalHistoryResult TryCreateState(RuntimeTemporalCaptureHandle initialHead, out RuntimeTemporalState state)
        {
            state = null;
            if (!IsCurrent())
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (HasRecoveryFailure())
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            if (_captureInProgress)
                return RuntimeTemporalHistoryResult.Busy;
            if (_temporalState != null)
                return RuntimeTemporalHistoryResult.WriterConflict;
            var result = TryRead(initialHead, out var lease);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (lease)
            {
                var bindings = new List<RuntimeTemporalComponentBinding>();
                foreach (var binding in _bindings)
                {
                    if (binding != null)
                        bindings.Add(binding);
                }
                bindings.Sort(CompareBindings);
                if (lease.ComponentCount != bindings.Count || lease.StoreCount != _stores.Length || lease.ObjectCount != _objects.Count)
                    return RuntimeTemporalHistoryResult.StaleBinding;
                for (var i = 0; i < bindings.Count; i++)
                {
                    if (!bindings[i].IsCurrent || !bindings[i].Handle.Equals(lease.TakeComponent(i)))
                        return RuntimeTemporalHistoryResult.StaleBinding;
                }
                for (var i = 0; i < _stores.Length; i++)
                {
                    if (!lease.TakeStore(i).Matches(_stores[i].Store) || _stores[i].Store.IsFlushInProgress)
                        return RuntimeTemporalHistoryResult.StaleBinding;
                }
                var prepared = new RuntimeTemporalState(this, _registry, _budget, bindings.ToArray(), _stores, _objects.ToArray());
                _temporalState = prepared;
                _captureInProgress = true;
                try
                {
                    result = prepared.TryInitialize(lease);
                    if (result != RuntimeTemporalHistoryResult.Success)
                    {
                        prepared.Dispose();
                        return result;
                    }
                    state = prepared;
                    return RuntimeTemporalHistoryResult.Success;
                }
                catch
                {
                    prepared.Dispose();
                    throw;
                }
                finally
                {
                    _captureInProgress = false;
                }
            }
        }

        /// <summary>Exact registration authority for the selected-state collaborator.</summary>
        public bool ValidateState(RuntimeTemporalState state) => ReferenceEquals(_temporalState, state) && IsCurrent();
        public bool OwnsCapture(RuntimeTemporalCaptureHandle capture) => capture.BelongsTo(_identity);

        public void DetachState(RuntimeTemporalState state)
        {
            if (ReferenceEquals(_temporalState, state))
                _temporalState = null;
        }

        private void ClearIndex()
        {
            for (var i = 0; i < _ring.Length; i++)
            {
                _ring[i]?.DropIndex();
                _ring[i] = null;
            }
            Count = 0;
            _first = 0;
        }

        private RuntimeTemporalStoreSelection FindSelection(RuntimeStore store)
        {
            foreach (var selection in _stores)
            {
                if (ReferenceEquals(selection.Store, store))
                    return selection;
            }
            return null;
        }

        private static int CompareSelections(RuntimeTemporalStoreSelection left, RuntimeTemporalStoreSelection right)
        {
            var realm = left.Store.Realm.CompareTo(right.Store.Realm);
            return realm == 0 ? left.Store.Id.CompareTo(right.Store.Id) : realm;
        }

        private static int CompareBindings(RuntimeTemporalComponentBinding left, RuntimeTemporalComponentBinding right)
        {
            var store = CompareSelections(left.Selection, right.Selection);
            if (store != 0)
                return store;
            var id = left.Handle.ObjectId.CompareTo(right.Handle.ObjectId);
            return id == 0 ? left.Handle.ComponentTypeId.CompareTo(right.Handle.ComponentTypeId) : id;
        }
    }
}
