using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>
    /// Selected schema roots and a single closed operation. Confirmed acceptance never installs a live
    /// GRC or publishes a head. Prepared publication installs sealed candidates at a guarded cohort boundary.
    /// </summary>
    public partial class RuntimeTemporalState : IDisposable
    {
        public const long OWNER_BYTES = 512;
        public const long FRAME_BYTES = 384;
        private readonly object _identity = new();
        private RuntimeTemporalComponentBinding[] _bindings;
        private RuntimeTemporalObjectBinding[] _objects;
        private RuntimeTemporalStoreSelection[] _stores;
        private RuntimeTemporalHistoryEntry _head;
        private RuntimeTemporalHistoryEntry _confirmed;
        private RuntimeTemporalWorkspace _write;
        private RuntimeTemporalCandidate _candidate;
        private long _metadataBytes;
        private ulong _lastFrameId;
        private bool _initialized;
        private bool _initializationAttempted;
        private bool _disposed;
        private RuntimeTemporalHandleIndex _componentIndex;
        private RuntimeTemporalHandleIndex _objectIndex;
        private ulong[] _validationStoreVersions;
        private ulong _validationMembershipVersion;
        private ulong _validationRegistryVersion;
        private bool _validationCached;
        private ulong _validationScanCount;

        public readonly RuntimeTemporalHistoryBudget Budget;
        public RuntimePatchCodecRegistry Codecs { get; private set; }
        public RuntimeTemporalHistory Registration { get; private set; }
        public RuntimeTemporalHeadStamp Head { get; private set; }
        public RuntimeTemporalConfirmedHandle Confirmed { get; private set; }
        public ulong OperationId { get; private set; }
        public int ComponentCount => _bindings.Length;
        public int ObjectCount => _objects.Length;
        public bool IsDisposed => _disposed;
        public ulong ValidationScanCount => _validationScanCount;
        public bool HasOpenOperation => !_initialized || _write != null || _candidate != null || _plan != null || Status != RuntimeTemporalStateStatus.Ready;

        /// <summary>SDK composition primitive. Normal owners use registration.TryCreateState.</summary>
        public RuntimeTemporalState(RuntimeTemporalHistory registration, RuntimePatchCodecRegistry codecs, RuntimeTemporalHistoryBudget budget, RuntimeTemporalComponentBinding[] bindings, RuntimeTemporalStoreSelection[] stores, RuntimeTemporalObjectBinding[] objects = null)
        {
            Registration = registration;
            Codecs = codecs;
            Budget = budget;
            _bindings = (RuntimeTemporalComponentBinding[])bindings.Clone();
            _objects = objects == null ? Array.Empty<RuntimeTemporalObjectBinding>() : (RuntimeTemporalObjectBinding[])objects.Clone();
            _stores = (RuntimeTemporalStoreSelection[])stores.Clone();
            _validationStoreVersions = new ulong[_stores.Length];
        }

        public RuntimeTemporalHistoryResult TryInitialize(RuntimeTemporalReadLease initialHead)
        {
            if (_initializationAttempted || _disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            _initializationAttempted = true;
            var bytes = checked(OWNER_BYTES + _bindings.Length * 128L + _stores.Length * 128L + _objects.Length * 128L + RuntimeTemporalHandleIndex.EstimatedBytes(_bindings.Length) + RuntimeTemporalHandleIndex.EstimatedBytes(_objects.Length) + 64L + _validationStoreVersions.Length * 8L);
            if (!Budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            _metadataBytes = bytes;
            _componentIndex = RuntimeTemporalHandleIndex.CreateComponentBindings(_bindings);
            _objectIndex = RuntimeTemporalHandleIndex.CreateObjectBindings(_objects);
            var components = new RuntimeTemporalCapturedComponent[_bindings.Length];
            var stores = new RuntimeTemporalCapturedStore[_stores.Length];
            var objects = new RuntimeTemporalCapturedObject[_objects.Length];
            for (var i = 0; i < components.Length; i++)
            {
                components[i] = SourceComponent(initialHead, i);
            }
            for (var i = 0; i < objects.Length; i++)
            {
                objects[i] = SourceObject(initialHead, i);
            }
            for (var i = 0; i < stores.Length; i++)
            {
                stores[i] = initialHead.TakeStore(i);
            }
            _writeVersions = new ulong[_bindings.Length];
            for (var i = 0; i < _bindings.Length; i++)
            {
                _writeVersions[i] = _bindings[i].Selection.Ownership.GetWriteVersion(_bindings[i].Handle.ObjectId, _bindings[i].Handle.ComponentTypeId);
            }
            var boundary = initialHead.Capture.Boundary;
            var result = TryCreateFrame(boundary, components, stores, out var frame, objects);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            _head = frame;
            Head = new RuntimeTemporalHeadStamp(_identity, 1, boundary, default);
            _initialized = true;
            AttachAuthoritativeSources();
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalComponentBinding BindingAt(int index) => _bindings[index];
        public bool OwnsCapture(RuntimeTemporalCaptureHandle capture) => capture.HistoryGeneration == Registration.HistoryGeneration && (capture.BelongsTo(_identity) || Registration.OwnsCapture(capture));
        public RuntimeTemporalObjectBinding ObjectBindingAt(int index) => _objects[index];

        public int FindObjectIndex(RuntimeTemporalObjectHandle handle)
        {
            if (_initialized)
                return _objectIndex.Find(handle, _objects);
            for (var i = 0; i < _objects.Length; i++)
            {
                if (_objects[i].Handle.Equals(handle))
                    return i;
            }
            return -1;
        }

        public int FindObjectIndex(RuntimeTemporalComponentHandle component)
        {
            var index = FindIndex(component);
            if (index < 0)
                return -1;
            var binding = _bindings[index];
            for (var i = 0; i < _objects.Length; i++)
            {
                if (ReferenceEquals(_objects[i].Selection, binding.Selection) && _objects[i].Handle.ObjectId == component.ObjectId)
                    return i;
            }
            return -1;
        }

        public RuntimeTemporalCapturedComponent SourceComponent(RuntimeTemporalHistoryEntry source, int index)
        {
            var binding = _bindings[index];
            if (source == null)
                return binding.InitiallyPresent ? default : RuntimeTemporalCapturedComponent.Absent(binding.Handle);
            return source.TryFind(binding.Handle, out var record) ? record : RuntimeTemporalCapturedComponent.Absent(binding.Handle);
        }

        public RuntimeTemporalCapturedComponent SourceComponent(RuntimeTemporalReadLease source, int index)
        {
            var binding = _bindings[index];
            return source.TryFind(binding.Handle, out var record) ? record : RuntimeTemporalCapturedComponent.Absent(binding.Handle);
        }

        public RuntimeTemporalCapturedObject SourceObject(RuntimeTemporalHistoryEntry source, int index)
        {
            var binding = _objects[index];
            if (source == null)
                return binding.InitiallyPresent ? default : RuntimeTemporalCapturedObject.Absent(binding.Handle);
            return source.TryFind(binding.Handle, out var record) ? record : RuntimeTemporalCapturedObject.Absent(binding.Handle);
        }

        public RuntimeTemporalCapturedObject SourceObject(RuntimeTemporalReadLease source, int index)
        {
            var binding = _objects[index];
            return source.TryFind(binding.Handle, out var record) ? record : RuntimeTemporalCapturedObject.Absent(binding.Handle);
        }

        public RuntimeTemporalHistoryResult TryReserve<T>(RuntimeStore store, long objectId, out RuntimeTemporalComponentHandle component) where T : GameRuntimeComponent => Registration.TryReserve<T>(store, objectId, out component);
        public RuntimeTemporalHistoryResult TryOwnObject(RuntimeStore store, long objectId, RuntimeTemporalLifecycleOwner owner, out RuntimeTemporalObjectHandle handle) => Registration.TryOwnObject(store, objectId, owner, out handle);
        public RuntimeTemporalHistoryResult TryBindLifecycle(RuntimeStore store, long objectId, RuntimeTemporalLifecycleOwner owner, out RuntimeTemporalObjectHandle handle) => Registration.TryBindLifecycle(store, objectId, owner, out handle);

        public RuntimeTemporalHistoryResult AdoptComponentBinding(RuntimeTemporalComponentBinding binding)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (HasOpenOperation)
                return RuntimeTemporalHistoryResult.Busy;
            var previousIndexBytes = RuntimeTemporalHandleIndex.EstimatedBytes(_bindings.Length);
            var indexBytes = RuntimeTemporalHandleIndex.EstimatedBytes(_bindings.Length + 1);
            var reserved = checked(128L + indexBytes);
            if (!Budget.TryReserve(reserved))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            try
            {
                var bindings = new RuntimeTemporalComponentBinding[_bindings.Length + 1];
                Array.Copy(_bindings, bindings, _bindings.Length);
                bindings[^1] = binding;
                var versions = new ulong[bindings.Length];
                Array.Copy(_writeVersions, versions, _writeVersions.Length);
                versions[^1] = binding.Selection.Ownership.GetWriteVersion(binding.Handle.ObjectId, binding.Handle.ComponentTypeId);
                var lookup = RuntimeTemporalHandleIndex.CreateComponentBindings(bindings);
                _validationCached = false;
                _bindings = bindings;
                _writeVersions = versions;
                _componentIndex = lookup;
                _metadataBytes += reserved - previousIndexBytes;
            }
            catch
            {
                Budget.Release(reserved);
                throw;
            }
            Budget.Release(previousIndexBytes);
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalHistoryResult AdoptObjectBinding(RuntimeTemporalObjectBinding binding)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (HasOpenOperation)
                return RuntimeTemporalHistoryResult.Busy;
            var previousIndexBytes = RuntimeTemporalHandleIndex.EstimatedBytes(_objects.Length);
            var indexBytes = RuntimeTemporalHandleIndex.EstimatedBytes(_objects.Length + 1);
            var reserved = checked(128L + indexBytes);
            if (!Budget.TryReserve(reserved))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            try
            {
                var bindings = new RuntimeTemporalObjectBinding[_objects.Length + 1];
                Array.Copy(_objects, bindings, _objects.Length);
                bindings[^1] = binding;
                var lookup = RuntimeTemporalHandleIndex.CreateObjectBindings(bindings);
                _validationCached = false;
                _objects = bindings;
                _objectIndex = lookup;
                _metadataBytes += reserved - previousIndexBytes;
            }
            catch
            {
                Budget.Release(reserved);
                throw;
            }
            Budget.Release(previousIndexBytes);
            return RuntimeTemporalHistoryResult.Success;
        }

        public void RefreshLiveBindings(RuntimeTemporalReadLease target)
        {
            for (var i = 0; i < _objects.Length; i++)
            {
                var binding = _objects[i];
                binding.Selection.Store.TryTakeRO(binding.Handle.ObjectId, out var value);
                binding.RefreshLive(value, SourceObject(target, i).Incarnation);
            }
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                binding.Selection.Store.TryTakeRO(binding.Handle.ObjectId, out var value);
                binding.RefreshLive(value, value?.GetById(binding.Handle.ComponentTypeId), SourceComponent(target, i).Incarnation);
            }
        }

        public int FindIndex(RuntimeTemporalComponentHandle handle)
        {
            if (_initialized)
                return _componentIndex.Find(handle, _bindings);
            for (var i = 0; i < _bindings.Length; i++)
            {
                if (_bindings[i].Handle.Equals(handle))
                    return i;
            }
            return -1;
        }

        public RuntimeTemporalHistoryResult TryReadHead(RuntimeTemporalHeadStamp expected, out RuntimeTemporalReadLease lease)
        {
            lease = null;
            if (Status == RuntimeTemporalStateStatus.RecoveryFailed)
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (!_initialized || !expected.Equals(Head))
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            return _head.TryAcquire(out lease);
        }

        public RuntimeTemporalHistoryResult TryReadConfirmed(RuntimeTemporalConfirmedHandle expected, out RuntimeTemporalReadLease lease)
        {
            lease = null;
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (_confirmed == null || !expected.Equals(Confirmed))
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            return _confirmed.TryAcquire(out lease);
        }

        public RuntimeTemporalHistoryResult BeginConfirmed(RuntimeTemporalConfirmedHandle expected, ulong boundary, RuntimeTemporalStoreRevision[] dependencies, out RuntimeTemporalWorkspace workspace)
        {
            workspace = null;
            var result = Admit(expected, true);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (dependencies == null || dependencies.Length != _stores.Length)
                return RuntimeTemporalHistoryResult.IncompleteState;
            var stores = new RuntimeTemporalCapturedStore[_stores.Length];
            var matched = new bool[_stores.Length];
            foreach (var dependency in dependencies)
            {
                var index = -1;
                for (var i = 0; i < _stores.Length; i++)
                {
                    if (dependency.Matches(_stores[i]))
                        index = i;
                }
                if (index < 0 || matched[index])
                    return RuntimeTemporalHistoryResult.StaleBinding;
                if (_confirmed != null && dependency.Revision < _confirmed.TakeStore(index).StoreRevision)
                    return RuntimeTemporalHistoryResult.BaselineMismatch;
                matched[index] = true;
                stores[index] = dependency.ToCapturedStore();
            }
            return Begin(RuntimeTemporalWorkspaceKind.ConfirmedIngest, boundary, stores, out workspace);
        }

        public RuntimeTemporalHistoryResult BeginPrediction(RuntimeTemporalConfirmedHandle expected, ulong boundary, out RuntimeTemporalWorkspace workspace)
        {
            workspace = null;
            var result = Admit(expected);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (_confirmed == null)
                return RuntimeTemporalHistoryResult.HistoryUnavailable;
            var stores = new RuntimeTemporalCapturedStore[_stores.Length];
            for (var i = 0; i < stores.Length; i++)
            {
                stores[i] = _confirmed.TakeStore(i);
            }
            return Begin(RuntimeTemporalWorkspaceKind.Prediction, boundary, stores, out workspace);
        }

        public RuntimeTemporalHistoryResult ValidateOperation(RuntimeTemporalWorkspace workspace)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            return ReferenceEquals(_write, workspace) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOperation;
        }

        public RuntimeTemporalHistoryResult ValidateCandidate(RuntimeTemporalCandidate candidate)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            return OwnsCandidate(candidate) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOperation;
        }

        public bool OwnsCandidate(RuntimeTemporalCandidate candidate) => ReferenceEquals(_candidate, candidate);

        /// <summary>SDK immutable root admission. Unchanged immutable snapshots may be shared but are charged per root.</summary>
        public RuntimeTemporalHistoryResult TryCreateFrame(ulong boundary, RuntimeTemporalCapturedComponent[] values, RuntimeTemporalCapturedStore[] stores, out RuntimeTemporalHistoryEntry frame, RuntimeTemporalCapturedObject[] objects = null)
        {
            frame = null;
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            objects ??= Array.Empty<RuntimeTemporalCapturedObject>();
            if (values.Length != _bindings.Length || stores.Length != _stores.Length || objects.Length != _objects.Length)
                return RuntimeTemporalHistoryResult.IncompleteState;
            for (var i = 0; i < stores.Length; i++)
            {
                var slot = stores[i];
                var selection = _stores[i];
                if (!slot.StoreId.Equals(selection.Store.Id) || slot.Realm != selection.Store.Realm || slot.Epoch != selection.Epoch || slot.StoreGeneration != selection.StoreGeneration)
                    return RuntimeTemporalHistoryResult.StaleBinding;
            }
            if (_lastFrameId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal frame identity range is exhausted.");
            var bytes = checked(FRAME_BYTES + values.Length * RuntimeTemporalHistory.COMPONENT_RECORD_BYTES + stores.Length * RuntimeTemporalHistory.STORE_BYTES + objects.Length * RuntimeTemporalHistory.OBJECT_RECORD_BYTES + RuntimeTemporalHandleIndex.EstimatedBytes(values.Length) + RuntimeTemporalHandleIndex.EstimatedBytes(objects.Length));
            for (var i = 0; i < values.Length; i++)
            {
                var snapshot = values[i].Values;
                if (!values[i].Handle.Equals(_bindings[i].Handle))
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                if (snapshot == null)
                {
                    if (values[i].Incarnation != 0)
                        return RuntimeTemporalHistoryResult.SchemaMismatch;
                    continue;
                }
                if (values[i].Incarnation == 0 || !snapshot.IsOwnedBy(Codecs) || snapshot.ComponentTypeId != _bindings[i].Handle.ComponentTypeId)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                var estimate = snapshot.EstimatedBytes;
                result = ValidateCurrent();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                bytes = checked(bytes + estimate);
            }
            result = ValidateStructure(values, objects);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            var resources = new List<RuntimeTemporalResourceLease>();
            var reserved = false;
            try
            {
                var resourceSelection = new RuntimeTemporalFrameResourceSelection(values, objects.Length);
                for (var i = 0; i < objects.Length; i++)
                {
                    if (!objects[i].IsPresent)
                        continue;
                    var resource = _objects[i].LifecycleOwner.Retain(objects[i], resourceSelection.Select(objects[i]));
                    if (resource != null)
                        resources.Add(resource);
                    result = ValidateCurrent();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    if (resource == null)
                        continue;
                    var cost = resource.EstimatedBytes;
                    if (cost < 0)
                        throw new InvalidOperationException("A temporal resource lease reported a negative memory cost.");
                    bytes = checked(bytes + cost + 64);
                    result = ValidateCurrent();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                }
                if (!Budget.TryReserve(bytes))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                reserved = true;
                var capture = new RuntimeTemporalCaptureHandle(_identity, _lastFrameId + 1, boundary, Registration.HistoryGeneration);
                frame = RuntimeTemporalHistoryEntry.CreatePrepared(Budget, bytes, capture, stores, values, objects, resources.ToArray());
                resources.Clear();
                reserved = false;
                _lastFrameId++;
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                if (reserved)
                    Budget.Release(bytes);
                RuntimeTemporalResourceLeaseCleanup.Release(resources);
            }
        }

        private RuntimeTemporalHistoryResult ValidateStructure(RuntimeTemporalCapturedComponent[] values, RuntimeTemporalCapturedObject[] objects)
        {
            for (var i = 0; i < objects.Length; i++)
            {
                var row = objects[i];
                var binding = _objects[i];
                if (!row.Handle.Equals(binding.Handle) || row.IsPresent && row.Incarnation == 0 || !row.IsPresent && row.Incarnation != 0)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                if (!binding.OwnsStructure)
                {
                    var live = binding.Capture();
                    if (!RuntimeTemporalStructurePublication.SameObject(row, live))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                }
                for (var c = 0; c < values.Length; c++)
                {
                    if (ReferenceEquals(_bindings[c].Selection, binding.Selection) && _bindings[c].Handle.ObjectId == binding.Handle.ObjectId && values[c].IsPresent && !row.IsPresent)
                        return RuntimeTemporalHistoryResult.IncompleteState;
                }
                if (row.IsPresent)
                {
                    if (row.ParentId >= 0)
                    {
                        for (var parent = 0; parent < objects.Length; parent++)
                        {
                            if (ReferenceEquals(_objects[parent].Selection, binding.Selection) && objects[parent].Handle.ObjectId == row.ParentId && !objects[parent].IsPresent)
                                return RuntimeTemporalHistoryResult.IncompleteState;
                        }
                    }
                    continue;
                }
                if (!binding.OwnsStructure || !binding.Selection.Store.TryTakeChildren(binding.Handle.ObjectId, out var children))
                    continue;
                foreach (var childId in children)
                {
                    var owned = false;
                    for (var child = 0; child < objects.Length; child++)
                    {
                        if (!ReferenceEquals(_objects[child].Selection, binding.Selection) || objects[child].Handle.ObjectId != childId || !_objects[child].OwnsStructure)
                            continue;
                        owned = !objects[child].IsPresent || objects[child].ParentId != binding.Handle.ObjectId;
                    }
                    if (!owned)
                        return RuntimeTemporalHistoryResult.IncompleteState;
                }
            }
            return ValidateTopology(objects);
        }

        private RuntimeTemporalHistoryResult ValidateTopology(RuntimeTemporalCapturedObject[] objects)
        {
            if (objects.Length == 0)
                return RuntimeTemporalHistoryResult.Success;
            foreach (var selection in _stores)
            {
                var rows = new Dictionary<long, RuntimeTemporalCapturedObject>();
                foreach (var pair in selection.Store.All.V)
                {
                    var parentId = RuntimeStoreStructureChange.NO_PARENT_ID;
                    if (selection.Store.TryTakeParentRO(pair.Key, out var parent))
                        parentId = parent.InstanceId;
                    rows.Add(pair.Key, new RuntimeTemporalCapturedObject(default, pair.Value, 1, parentId, RuntimeStoreStructureChange.NO_INDEX, selection.Store.Parents.V.ContainsKey(pair.Key)));
                }
                for (var i = 0; i < objects.Length; i++)
                {
                    if (!ReferenceEquals(_objects[i].Selection, selection))
                        continue;
                    var row = objects[i];
                    if (row.IsPresent)
                        rows[row.Handle.ObjectId] = row;
                    else
                        rows.Remove(row.Handle.ObjectId);
                }
                var guids = new HashSet<Hash128>();
                foreach (var pair in rows)
                {
                    var row = pair.Value;
                    if (!row.Guid.isValid || !guids.Add(row.Guid) || row.ParentId < RuntimeStoreStructureChange.NO_PARENT_ID || row.ParentId >= 0 && (row.IsRoot || !rows.ContainsKey(row.ParentId)))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                    var ancestors = new HashSet<long> { pair.Key };
                    var parentId = row.ParentId;
                    while (parentId >= 0)
                    {
                        if (!ancestors.Add(parentId) || !rows.TryGetValue(parentId, out var parent))
                            return RuntimeTemporalHistoryResult.IncompleteState;
                        parentId = parent.ParentId;
                    }
                }
                for (var i = 0; i < objects.Length; i++)
                {
                    var row = objects[i];
                    if (!ReferenceEquals(_objects[i].Selection, selection) || !row.IsPresent || row.ParentId < 0)
                        continue;
                    var count = 0;
                    foreach (var sibling in rows.Values)
                    {
                        if (sibling.ParentId == row.ParentId)
                            count++;
                    }
                    if (row.SiblingIndex < 0 || row.SiblingIndex >= count)
                        return RuntimeTemporalHistoryResult.IncompleteState;
                    for (var next = i + 1; next < objects.Length; next++)
                    {
                        if (ReferenceEquals(_objects[next].Selection, selection) && objects[next].IsPresent && objects[next].ParentId == row.ParentId && objects[next].SiblingIndex == row.SiblingIndex)
                            return RuntimeTemporalHistoryResult.IncompleteState;
                    }
                }
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        /// <summary>Transfers the admitted frame only on success; a failure leaves cleanup with its workspace.</summary>
        public RuntimeTemporalHistoryResult CompleteConfirmed(RuntimeTemporalWorkspace workspace, RuntimeTemporalHistoryEntry frame, out RuntimeTemporalConfirmedHandle accepted)
        {
            accepted = default;
            var result = ValidateOperation(workspace);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (workspace.Kind != RuntimeTemporalWorkspaceKind.ConfirmedIngest || !workspace.Anchor.Equals(Confirmed))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            if (Confirmed.Version == ulong.MaxValue)
                throw new InvalidOperationException("Temporal confirmed identity range is exhausted.");
            var handle = new RuntimeTemporalConfirmedHandle(_identity, Confirmed.Version + 1, workspace.Boundary);
            var previous = _confirmed;
            _confirmed = frame;
            Confirmed = handle;
            _write = null;
            previous?.DropIndex();
            accepted = handle;
            return RuntimeTemporalHistoryResult.Success;
        }

        /// <summary>Transfers the frame to a candidate; it has not been installed in live Stores or published.</summary>
        public RuntimeTemporalHistoryResult CompletePrediction(RuntimeTemporalWorkspace workspace, RuntimeTemporalHistoryEntry frame, out RuntimeTemporalCandidate candidate)
        {
            candidate = null;
            var result = ValidateOperation(workspace);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (workspace.Kind != RuntimeTemporalWorkspaceKind.Prediction || !workspace.Anchor.Equals(Confirmed) || !workspace.ExpectedHead.Equals(Head))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            var prepared = new RuntimeTemporalCandidate(this, frame, workspace);
            _candidate = prepared;
            _write = null;
            candidate = prepared;
            return RuntimeTemporalHistoryResult.Success;
        }

        public void ReleaseWorkspace(RuntimeTemporalWorkspace workspace)
        {
            if (ReferenceEquals(_write, workspace))
                _write = null;
        }

        public void ReleaseCandidate(RuntimeTemporalCandidate candidate)
        {
            if (ReferenceEquals(_candidate, candidate))
                _candidate = null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            if (DeferDisposal())
                return;
            _disposed = true;
            _plan?.Dispose();
            DetachAuthoritativeSources();
            DisposeStructuralRecovery();
            _write?.Dispose();
            _candidate?.Dispose();
            _write = null;
            _candidate = null;
            _head?.DropIndex();
            _confirmed?.DropIndex();
            _head = null;
            _confirmed = null;
            Budget.Release(_metadataBytes);
            _metadataBytes = 0;
            var registration = Registration;
            Registration = null;
            Codecs = null;
            _bindings = Array.Empty<RuntimeTemporalComponentBinding>();
            _objects = Array.Empty<RuntimeTemporalObjectBinding>();
            _stores = Array.Empty<RuntimeTemporalStoreSelection>();
            _writeVersions = Array.Empty<ulong>();
            _componentIndex = default;
            _objectIndex = default;
            _validationStoreVersions = Array.Empty<ulong>();
            _validationCached = false;
            _publicationCompleted.Clear();
            Status = RuntimeTemporalStateStatus.Disposed;
            registration?.DetachState(this);
        }

        private RuntimeTemporalHistoryResult ValidateCurrent()
        {
            if (_disposed || !Registration.ValidateState(this))
                return RuntimeTemporalHistoryResult.StaleOwner;
            var membershipVersion = GameRuntimeObject.TemporalMembershipVersion;
            var registryVersion = RuntimeComponentTypeRegistry.InitializationVersion;
            var cacheable = GameRuntimeObject.CanCacheTemporalMembership;
            var cacheHit = _validationCached && _validationMembershipVersion == membershipVersion && _validationRegistryVersion == registryVersion;
            for (var i = 0; i < _stores.Length; i++)
            {
                var ownership = _stores[i].Ownership;
                if (!ownership.CanCacheValidation)
                    cacheable = false;
                var version = ownership.ValidationVersion;
                if (_validationStoreVersions[i] != version)
                    cacheHit = false;
                _validationStoreVersions[i] = version;
            }
            if (cacheable && cacheHit)
                return RuntimeTemporalHistoryResult.Success;
            _validationCached = false;
            if (_validationScanCount != ulong.MaxValue)
                _validationScanCount++;
            foreach (var binding in _bindings)
            {
                if (!binding.IsCurrent)
                    return RuntimeTemporalHistoryResult.StaleBinding;
            }
            foreach (var binding in _objects)
            {
                if (!binding.IsCurrent)
                    return RuntimeTemporalHistoryResult.StaleBinding;
            }
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                if (_writeVersions != null && _writeVersions[i] != binding.Selection.Ownership.GetWriteVersion(binding.Handle.ObjectId, binding.Handle.ComponentTypeId))
                    return RuntimeTemporalHistoryResult.StaleBinding;
            }
            if (cacheable && membershipVersion == GameRuntimeObject.TemporalMembershipVersion && registryVersion == RuntimeComponentTypeRegistry.InitializationVersion)
            {
                for (var i = 0; i < _stores.Length; i++)
                {
                    var ownership = _stores[i].Ownership;
                    if (!ownership.CanCacheValidation || _validationStoreVersions[i] != ownership.ValidationVersion)
                        cacheable = false;
                }
                if (cacheable)
                {
                    _validationMembershipVersion = membershipVersion;
                    _validationRegistryVersion = registryVersion;
                    _validationCached = true;
                }
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeTemporalHistoryResult Admit(RuntimeTemporalConfirmedHandle expected, bool confirmedIngest = false)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (Status == RuntimeTemporalStateStatus.RecoveryFailed && !confirmedIngest)
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            if (!_initialized || _write != null || _candidate != null || _plan != null || Status != RuntimeTemporalStateStatus.Ready && !(confirmedIngest && Status == RuntimeTemporalStateStatus.RecoveryFailed))
                return RuntimeTemporalHistoryResult.Busy;
            return expected.Equals(Confirmed) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BaselineMismatch;
        }

        private RuntimeTemporalHistoryResult Begin(RuntimeTemporalWorkspaceKind kind, ulong boundary, RuntimeTemporalCapturedStore[] dependencies, out RuntimeTemporalWorkspace workspace)
        {
            workspace = null;
            if (OperationId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal operation identity range is exhausted.");
            var prepared = new RuntimeTemporalWorkspace(this, kind, OperationId + 1, boundary, Confirmed, Head, _confirmed, dependencies);
            var result = prepared.TryInitialize();
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                prepared.Dispose();
                return result;
            }
            _write = prepared;
            OperationId++;
            workspace = prepared;
            return RuntimeTemporalHistoryResult.Success;
        }
    }
}
