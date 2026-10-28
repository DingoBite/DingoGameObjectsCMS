using System;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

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

        public readonly RuntimeTemporalHistoryBudget Budget;
        public RuntimePatchCodecRegistry Codecs { get; private set; }
        public RuntimeTemporalHistory Registration { get; private set; }
        public RuntimeTemporalHeadStamp Head { get; private set; }
        public RuntimeTemporalConfirmedHandle Confirmed { get; private set; }
        public ulong OperationId { get; private set; }
        public int ComponentCount => _bindings.Length;
        public bool IsDisposed => _disposed;
        public bool HasOpenOperation => !_initialized || _write != null || _candidate != null || _plan != null || Status != RuntimeTemporalStateStatus.Ready;

        /// <summary>SDK composition primitive. Normal owners use registration.TryCreateState.</summary>
        public RuntimeTemporalState(RuntimeTemporalHistory registration, RuntimePatchCodecRegistry codecs, RuntimeTemporalHistoryBudget budget, RuntimeTemporalComponentBinding[] bindings, RuntimeTemporalStoreSelection[] stores)
        {
            Registration = registration;
            Codecs = codecs;
            Budget = budget;
            _bindings = (RuntimeTemporalComponentBinding[])bindings.Clone();
            _stores = (RuntimeTemporalStoreSelection[])stores.Clone();
        }

        public RuntimeTemporalHistoryResult TryInitialize(RuntimeTemporalReadLease initialHead)
        {
            if (_initializationAttempted || _disposed)
                return RuntimeTemporalHistoryResult.StaleOwner;
            _initializationAttempted = true;
            var bytes = checked(OWNER_BYTES + _bindings.Length * 128L + _stores.Length * 128L);
            if (!Budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            _metadataBytes = bytes;
            var components = new RuntimeTemporalCapturedComponent[_bindings.Length];
            var stores = new RuntimeTemporalCapturedStore[_stores.Length];
            for (var i = 0; i < components.Length; i++)
            {
                components[i] = new RuntimeTemporalCapturedComponent(_bindings[i].Handle, initialHead.SnapshotAt(i));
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
            var result = TryCreateFrame(boundary, components, stores, out var frame);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            _head = frame;
            Head = new RuntimeTemporalHeadStamp(_identity, 1, boundary, default);
            _initialized = true;
            AttachAuthoritativeSources();
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalComponentBinding BindingAt(int index) => _bindings[index];

        public int FindIndex(RuntimeTemporalComponentHandle handle)
        {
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
            var result = Admit(expected);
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
            return ReferenceEquals(_candidate, candidate) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOperation;
        }

        /// <summary>SDK immutable root admission. Unchanged immutable snapshots may be shared but are charged per root.</summary>
        public RuntimeTemporalHistoryResult TryCreateFrame(ulong boundary, RuntimeTemporalCapturedComponent[] values, RuntimeTemporalCapturedStore[] stores, out RuntimeTemporalHistoryEntry frame)
        {
            frame = null;
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (values.Length != _bindings.Length || stores.Length != _stores.Length)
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
            var bytes = checked(FRAME_BYTES + values.Length * RuntimeTemporalHistory.COMPONENT_RECORD_BYTES + stores.Length * RuntimeTemporalHistory.STORE_BYTES);
            for (var i = 0; i < values.Length; i++)
            {
                var snapshot = values[i].Values;
                if (!values[i].Handle.Equals(_bindings[i].Handle) || snapshot == null || !snapshot.IsOwnedBy(Codecs) || snapshot.ComponentTypeId != _bindings[i].Handle.ComponentTypeId)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                var estimate = snapshot.EstimatedBytes;
                result = ValidateCurrent();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                bytes = checked(bytes + estimate);
            }
            if (!Budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            try
            {
                var capture = new RuntimeTemporalCaptureHandle(_identity, _lastFrameId + 1, boundary, Registration.HistoryGeneration);
                frame = RuntimeTemporalHistoryEntry.CreatePrepared(Budget, bytes, capture, stores, values);
                _lastFrameId++;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Budget.Release(bytes);
                throw;
            }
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
            _stores = Array.Empty<RuntimeTemporalStoreSelection>();
            _writeVersions = Array.Empty<ulong>();
            _publicationCompleted.Clear();
            Status = RuntimeTemporalStateStatus.Disposed;
            registration?.DetachState(this);
        }

        private RuntimeTemporalHistoryResult ValidateCurrent()
        {
            if (_disposed || !Registration.ValidateState(this))
                return RuntimeTemporalHistoryResult.StaleOwner;
            foreach (var binding in _bindings)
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
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeTemporalHistoryResult Admit(RuntimeTemporalConfirmedHandle expected)
        {
            var result = ValidateCurrent();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (Status == RuntimeTemporalStateStatus.RecoveryFailed)
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            if (!_initialized || _write != null || _candidate != null || _plan != null || Status != RuntimeTemporalStateStatus.Ready)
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
