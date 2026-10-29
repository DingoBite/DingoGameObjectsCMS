using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>One owner-thread schema operation. All writes stay private until an immutable root is accepted.</summary>
    public class RuntimeTemporalWorkspace : IDisposable
    {
        public const long WORKSPACE_BYTES = 512;
        public const long DRAFT_SLOT_BYTES = RuntimeTemporalHistory.COMPONENT_RECORD_BYTES + 32;

        private RuntimeTemporalState _owner;
        private readonly RuntimeTemporalHistoryBudget _budget;
        private RuntimeTemporalHistoryEntry _source;
        private RuntimeTemporalCapturedStore[] _dependencies;
        private GameRuntimeComponent[] _drafts;
        private long[] _draftBytes;
        private sbyte[] _presenceEdits;
        private ulong[] _incarnations;
        private RuntimeTemporalCapturedObject?[] _objectDrafts;
        private long _metadataBytes;
        private long _candidateBytes;
        private long _transientBytes;
        private bool _initialized;
        private bool _busy;

        public readonly RuntimeTemporalWorkspaceKind Kind;
        public readonly ulong OperationId;
        public readonly ulong Boundary;
        public readonly RuntimeTemporalConfirmedHandle Anchor;
        public readonly RuntimeTemporalHeadStamp ExpectedHead;
        public RuntimeTemporalWorkspaceState State { get; private set; }

        /// <summary>SDK composition primitive. The temporal state admits and owns this operation.</summary>
        public RuntimeTemporalWorkspace(RuntimeTemporalState owner, RuntimeTemporalWorkspaceKind kind, ulong operationId, ulong boundary, RuntimeTemporalConfirmedHandle anchor, RuntimeTemporalHeadStamp expectedHead, RuntimeTemporalHistoryEntry source, RuntimeTemporalCapturedStore[] dependencies)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _budget = owner.Budget;
            _source = source;
            _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
            Kind = kind;
            OperationId = operationId;
            Boundary = boundary;
            Anchor = anchor;
            ExpectedHead = expectedHead;
        }

        public RuntimeTemporalHistoryResult TryInitialize()
        {
            if (_initialized || State != RuntimeTemporalWorkspaceState.Editing)
                return RuntimeTemporalHistoryResult.StaleOperation;
            var count = _owner.ComponentCount;
            var candidateBytes = Kind == RuntimeTemporalWorkspaceKind.Prediction ? RuntimeTemporalCandidate.CANDIDATE_BYTES : 0;
            var bytes = checked(WORKSPACE_BYTES + count * (DRAFT_SLOT_BYTES + 16) + _owner.ObjectCount * RuntimeTemporalHistory.OBJECT_RECORD_BYTES + _dependencies.Length * RuntimeTemporalHistory.STORE_BYTES + candidateBytes);
            if (!_budget.TryReserve(bytes))
                return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
            _metadataBytes = bytes;
            _candidateBytes = candidateBytes;
            try
            {
                _drafts = new GameRuntimeComponent[count];
                _draftBytes = new long[count];
                _presenceEdits = new sbyte[count];
                _incarnations = new ulong[count];
                _objectDrafts = new RuntimeTemporalCapturedObject?[_owner.ObjectCount];
                for (var i = 0; i < count; i++)
                {
                    _incarnations[i] = _owner.SourceComponent(_source, i).Incarnation;
                }
                _dependencies = (RuntimeTemporalCapturedStore[])_dependencies.Clone();
                _initialized = true;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
        }

        public RuntimeTemporalHistoryResult Mutate<T>(RuntimeTemporalComponentHandle component, Action<T> mutate) where T : GameRuntimeComponent
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                if (mutate == null)
                    throw new ArgumentNullException(nameof(mutate));
                result = Find<T>(component, out var index);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                result = EnsureDraft(index);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                mutate((T)_drafts[index]);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var estimate = _owner.BindingAt(index).Codec.EstimateSchemaValueBytes(_drafts[index]);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                return ResizeDraft(index, estimate);
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult Set<T>(RuntimeTemporalComponentHandle component, T value) where T : GameRuntimeComponent
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                result = Find<T>(component, out var index);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (value == null || value.GetType() != typeof(T))
                    return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
                var previous = _owner.SourceComponent(_source, index);
                if ((_presenceEdits[index] == -1 || previous.Handle.Equals(component) && !previous.IsPresent) && _owner.FindObjectIndex(component) < 0)
                    return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                var codec = _owner.BindingAt(index).Codec;
                var bytes = codec.EstimateSchemaValueBytes(value);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ReserveTransient(bytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                var copy = codec.CloneOwnedSchemaValues(value);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var ownedBytes = codec.EstimateSchemaValueBytes(copy);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ResizeTransient(bytes, ownedBytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                ReplaceDraft(index, copy, ownedBytes);
                if (_incarnations[index] == 0 || _presenceEdits[index] == -1)
                    _incarnations[index] = previous.Handle.Equals(component) ? _owner.BindingAt(index).AllocateIncarnation() : _owner.BindingAt(index).Incarnation;
                _presenceEdits[index] = 1;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult Remove(RuntimeTemporalComponentHandle component)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var index = _owner.FindIndex(component);
                if (index < 0)
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                if (_owner.FindObjectIndex(component) < 0)
                    return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                RemoveDraft(index);
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Imports one authoritative schema slot with its exact incarnation; no local lifetime is allocated.</summary>
        public RuntimeTemporalHistoryResult ImportComponent(RuntimeTemporalCapturedComponent component)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                if (Kind != RuntimeTemporalWorkspaceKind.ConfirmedIngest)
                    return Fail(RuntimeTemporalHistoryResult.StaleOperation);
                var index = _owner.FindIndex(component.Handle);
                if (index < 0 || _owner.FindObjectIndex(component.Handle) < 0)
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                if (!component.IsPresent)
                {
                    RemoveDraft(index);
                    return RuntimeTemporalHistoryResult.Success;
                }
                var values = component.Values;
                if (component.Incarnation == 0 || !values.IsOwnedBy(_owner.Codecs) || values.ComponentTypeId != component.Handle.ComponentTypeId)
                    return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
                var bytes = values.EstimatedBytes;
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ReserveTransient(bytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                var copy = values.Copy();
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var ownedBytes = _owner.BindingAt(index).Codec.EstimateSchemaValueBytes(copy);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ResizeTransient(bytes, ownedBytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                ReplaceDraft(index, copy, ownedBytes);
                _presenceEdits[index] = 1;
                _incarnations[index] = component.Incarnation;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Assigns an exact historical incarnation and topology without creating a new logical lifetime.</summary>
        public RuntimeTemporalHistoryResult SetObject(RuntimeTemporalObjectHandle handle, RuntimeTemporalCapturedObject definition)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var index = _owner.FindObjectIndex(handle);
                if (index < 0 || !definition.Handle.Equals(handle))
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                if (definition.IsPresent && definition.Incarnation == 0 || !definition.IsPresent && definition.Incarnation != 0)
                    return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
                var binding = _owner.ObjectBindingAt(index);
                if (!binding.OwnsStructure)
                {
                    var source = _objectDrafts[index] ?? _owner.SourceObject(_source, index);
                    if (!source.Handle.Equals(handle))
                        source = binding.Capture();
                    if (definition.IsPresent != source.IsPresent || definition.Incarnation != source.Incarnation || definition.ParentId != source.ParentId || definition.SiblingIndex != source.SiblingIndex || definition.IsRoot != source.IsRoot || definition.Guid != source.Guid)
                        return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                }
                _objectDrafts[index] = definition;
                if (!definition.IsPresent)
                    RemoveObjectComponents(index);
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Creates a new logical incarnation. Restore uses SetObject or RestoreStructure instead.</summary>
        public RuntimeTemporalHistoryResult Spawn(RuntimeTemporalObjectHandle handle, RuntimeTemporalCapturedObject definition)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var index = _owner.FindObjectIndex(handle);
                if (index < 0 || !definition.Handle.Equals(handle))
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                var binding = _owner.ObjectBindingAt(index);
                if (!binding.OwnsStructure)
                    return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                var previous = _objectDrafts[index] ?? _owner.SourceObject(_source, index);
                if (previous.IsPresent)
                    return Fail(RuntimeTemporalHistoryResult.WriterConflict);
                _objectDrafts[index] = definition.WithPresence(true, binding.AllocateIncarnation());
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult Despawn(RuntimeTemporalObjectHandle handle)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var index = _owner.FindObjectIndex(handle);
                if (index < 0)
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                if (!_owner.ObjectBindingAt(index).OwnsStructure)
                    return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                var previous = _objectDrafts[index] ?? _owner.SourceObject(_source, index);
                if (!previous.Handle.Equals(handle))
                    return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                _objectDrafts[index] = previous.WithPresence(false, 0);
                RemoveObjectComponents(index);
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Imports owned schema values and explicit presence from one exact registered history root.</summary>
        public RuntimeTemporalHistoryResult RestoreStructure(RuntimeTemporalReadLease source)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                if (source == null || source.IsReleased || !_owner.OwnsCapture(source.Capture))
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                for (var i = 0; i < _drafts.Length; i++)
                {
                    var row = _owner.SourceComponent(source, i);
                    if (!row.IsPresent)
                    {
                        RemoveDraft(i);
                        continue;
                    }
                    var bytes = row.Values.EstimatedBytes;
                    result = CheckOwner();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    if (!ReserveTransient(bytes))
                        return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                    var copy = row.Values.Copy();
                    result = CheckOwner();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    var ownedBytes = _owner.BindingAt(i).Codec.EstimateSchemaValueBytes(copy);
                    result = CheckOwner();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                    if (!ResizeTransient(bytes, ownedBytes))
                        return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                    ReplaceDraft(i, copy, ownedBytes);
                    _presenceEdits[i] = 1;
                    _incarnations[i] = row.Incarnation;
                }
                for (var i = 0; i < _objectDrafts.Length; i++)
                {
                    _objectDrafts[i] = _owner.SourceObject(source, i);
                }
                return CheckOwner();
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult ApplyPatch(RuntimeTemporalComponentHandle component, ComponentPatch patch, RuntimePatchCodecContext context)
        {
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                var index = _owner.FindIndex(component);
                if (index < 0)
                    return Fail(RuntimeTemporalHistoryResult.StaleBinding);
                if (patch == null || context == null || patch.ComponentTypeId != component.ComponentTypeId || patch.Kind != ComponentPatchKind.Fields && patch.Kind != ComponentPatchKind.Custom)
                    return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
                result = EnsureDraft(index);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var codec = _owner.BindingAt(index).Codec;
                var bytes = _draftBytes[index];
                if (!ReserveTransient(bytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                var value = codec.ApplyPatch(_drafts[index], patch, context);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (value == null || value.GetType() != codec.ComponentRuntimeType)
                    return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
                var ownedBytes = codec.EstimateSchemaValueBytes(value);
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!ResizeTransient(bytes, ownedBytes))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                ReplaceDraft(index, value, ownedBytes);
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult Copy<T>(RuntimeTemporalComponentHandle component, out T value) where T : GameRuntimeComponent
        {
            value = null;
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            try
            {
                result = Find<T>(component, out var index);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                GameRuntimeComponent copy;
                if (_drafts[index] != null)
                    copy = _owner.BindingAt(index).Codec.CloneOwnedSchemaValues(_drafts[index]);
                else
                {
                    var source = SourceAt(index);
                    if (source == null)
                    {
                        if (_owner.SourceComponent(_source, index).Handle.Equals(component))
                            return RuntimeTemporalHistoryResult.Success;
                        return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                    }
                    copy = source.Copy();
                }
                result = CheckOwner();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                value = (T)copy;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult Seal(out RuntimeTemporalCandidate candidate)
        {
            candidate = null;
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            RuntimeTemporalHistoryEntry frame = null;
            try
            {
                if (Kind != RuntimeTemporalWorkspaceKind.Prediction)
                    return Fail(RuntimeTemporalHistoryResult.StaleOperation);
                result = BuildFrame(out frame);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                result = _owner.CompletePrediction(this, frame, out candidate);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return Fail(result);
                frame = null;
                State = RuntimeTemporalWorkspaceState.Sealed;
                ReleaseResources();
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                frame?.DropIndex();
                _busy = false;
            }
        }

        public RuntimeTemporalHistoryResult CommitConfirmed(out RuntimeTemporalConfirmedHandle accepted, Func<RuntimeTemporalHistoryResult> validateCommit = null)
        {
            accepted = default;
            var result = Enter();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            RuntimeTemporalHistoryEntry frame = null;
            try
            {
                if (Kind != RuntimeTemporalWorkspaceKind.ConfirmedIngest)
                    return Fail(RuntimeTemporalHistoryResult.StaleOperation);
                result = BuildFrame(out frame);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (validateCommit != null)
                {
                    result = validateCommit();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return Fail(result);
                    result = CheckOwner();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                }
                result = _owner.CompleteConfirmed(this, frame, out accepted);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return Fail(result);
                frame = null;
                State = RuntimeTemporalWorkspaceState.Committed;
                ReleaseResources();
                return RuntimeTemporalHistoryResult.Success;
            }
            catch
            {
                Fail(RuntimeTemporalHistoryResult.StaleOperation);
                throw;
            }
            finally
            {
                frame?.DropIndex();
                _busy = false;
            }
        }

        /// <summary>SDK ownership transfer, used only while the state accepts a sealed prediction root.</summary>
        public long TransferCandidateReservation()
        {
            if (State != RuntimeTemporalWorkspaceState.Editing || Kind != RuntimeTemporalWorkspaceKind.Prediction || _candidateBytes != RuntimeTemporalCandidate.CANDIDATE_BYTES)
                throw new InvalidOperationException("The workspace has no candidate reservation to transfer.");
            var bytes = _candidateBytes;
            _candidateBytes = 0;
            _metadataBytes -= bytes;
            return bytes;
        }

        public void Dispose()
        {
            if (State != RuntimeTemporalWorkspaceState.Editing)
                return;
            State = RuntimeTemporalWorkspaceState.Aborted;
            ReleaseResources();
        }

        private RuntimeTemporalHistoryResult Enter()
        {
            if (_busy)
                return RuntimeTemporalHistoryResult.Busy;
            if (!_initialized || State != RuntimeTemporalWorkspaceState.Editing)
                return RuntimeTemporalHistoryResult.StaleOperation;
            var result = CheckOwner();
            if (result == RuntimeTemporalHistoryResult.Success)
                _busy = true;
            return result;
        }

        private RuntimeTemporalHistoryResult CheckOwner()
        {
            var owner = _owner;
            var result = owner == null ? RuntimeTemporalHistoryResult.StaleOperation : owner.ValidateOperation(this);
            return result == RuntimeTemporalHistoryResult.Success ? result : Fail(result);
        }

        private RuntimeTemporalHistoryResult Find<T>(RuntimeTemporalComponentHandle component, out int index) where T : GameRuntimeComponent
        {
            index = _owner.FindIndex(component);
            if (index < 0)
                return Fail(RuntimeTemporalHistoryResult.StaleBinding);
            if (_owner.BindingAt(index).Codec.ComponentRuntimeType != typeof(T))
                return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeComponentValueSnapshot SourceAt(int index)
        {
            return _presenceEdits[index] == -1 ? null : _owner.SourceComponent(_source, index).Values;
        }

        private RuntimeTemporalHistoryResult EnsureDraft(int index)
        {
            if (_drafts[index] != null)
                return RuntimeTemporalHistoryResult.Success;
            var source = SourceAt(index);
            if (source == null)
                return Fail(RuntimeTemporalHistoryResult.IncompleteState);
            if (!source.IsOwnedBy(_owner.Codecs))
                return Fail(RuntimeTemporalHistoryResult.SchemaMismatch);
            var bytes = source.EstimatedBytes;
            var result = CheckOwner();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (!ReserveTransient(bytes))
                return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
            var copy = source.Copy();
            result = CheckOwner();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            var ownedBytes = _owner.BindingAt(index).Codec.EstimateSchemaValueBytes(copy);
            result = CheckOwner();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (!ResizeTransient(bytes, ownedBytes))
                return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
            ReplaceDraft(index, copy, ownedBytes);
            return RuntimeTemporalHistoryResult.Success;
        }

        private RuntimeTemporalHistoryResult ResizeDraft(int index, long bytes)
        {
            var previous = _draftBytes[index];
            if (bytes > previous)
            {
                if (!_budget.TryReserve(bytes - previous))
                    return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
            }
            else
                _budget.Release(previous - bytes);
            _draftBytes[index] = bytes;
            return RuntimeTemporalHistoryResult.Success;
        }

        private bool ReserveTransient(long bytes)
        {
            if (!_budget.TryReserve(bytes))
                return false;
            _transientBytes = checked(_transientBytes + bytes);
            return true;
        }

        private bool ResizeTransient(long previous, long bytes)
        {
            if (bytes > previous)
            {
                if (!ReserveTransient(bytes - previous))
                    return false;
            }
            else
            {
                _budget.Release(previous - bytes);
                _transientBytes -= previous - bytes;
            }
            return true;
        }

        private void ReplaceDraft(int index, GameRuntimeComponent value, long bytes)
        {
            _budget.Release(_draftBytes[index]);
            _drafts[index] = value;
            _draftBytes[index] = bytes;
            _transientBytes -= bytes;
        }

        private void RemoveDraft(int index)
        {
            _budget.Release(_draftBytes[index]);
            _draftBytes[index] = 0;
            _drafts[index] = null;
            _presenceEdits[index] = -1;
            _incarnations[index] = 0;
        }

        private void RemoveObjectComponents(int objectIndex)
        {
            var binding = _owner.ObjectBindingAt(objectIndex);
            for (var i = 0; i < _drafts.Length; i++)
            {
                var component = _owner.BindingAt(i);
                if (ReferenceEquals(component.Selection, binding.Selection) && component.Handle.ObjectId == binding.Handle.ObjectId)
                    RemoveDraft(i);
            }
        }

        private RuntimeTemporalHistoryResult BuildFrame(out RuntimeTemporalHistoryEntry frame)
        {
            frame = null;
            var values = new RuntimeTemporalCapturedComponent[_drafts.Length];
            for (var index = 0; index < values.Length; index++)
            {
                var sourceRow = _owner.SourceComponent(_source, index);
                if (_presenceEdits[index] == -1 || _drafts[index] == null && sourceRow.Handle.Equals(_owner.BindingAt(index).Handle) && !sourceRow.IsPresent)
                {
                    values[index] = RuntimeTemporalCapturedComponent.Absent(_owner.BindingAt(index).Handle);
                    continue;
                }
                RuntimeComponentValueSnapshot snapshot;
                if (_drafts[index] == null)
                {
                    snapshot = SourceAt(index);
                    if (snapshot == null)
                        return Fail(RuntimeTemporalHistoryResult.IncompleteState);
                }
                else
                {
                    var bytes = _owner.BindingAt(index).Codec.EstimateSchemaValueBytes(_drafts[index]);
                    var current = CheckOwner();
                    if (current != RuntimeTemporalHistoryResult.Success)
                        return current;
                    if (!ReserveTransient(bytes))
                        return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                    snapshot = new RuntimeComponentValueSnapshot(_owner.Codecs, _drafts[index]);
                    current = CheckOwner();
                    if (current != RuntimeTemporalHistoryResult.Success)
                        return current;
                    var ownedBytes = snapshot.EstimatedBytes;
                    current = CheckOwner();
                    if (current != RuntimeTemporalHistoryResult.Success)
                        return current;
                    if (!ResizeTransient(bytes, ownedBytes))
                        return Fail(RuntimeTemporalHistoryResult.BudgetExceeded);
                }
                values[index] = new RuntimeTemporalCapturedComponent(_owner.BindingAt(index).Handle, snapshot, _incarnations[index]);
            }
            var objects = new RuntimeTemporalCapturedObject[_objectDrafts.Length];
            for (var i = 0; i < objects.Length; i++)
            {
                objects[i] = _objectDrafts[i] ?? _owner.SourceObject(_source, i);
            }
            var result = _owner.TryCreateFrame(Boundary, values, _dependencies, out frame, objects);
            if (result != RuntimeTemporalHistoryResult.Success)
                return Fail(result);
            return CheckOwner();
        }

        private RuntimeTemporalHistoryResult Fail(RuntimeTemporalHistoryResult result)
        {
            if (State == RuntimeTemporalWorkspaceState.Editing)
            {
                State = RuntimeTemporalWorkspaceState.Failed;
                ReleaseResources();
            }
            return result;
        }

        private void ReleaseResources()
        {
            var owner = _owner;
            _owner = null;
            _source = null;
            _dependencies = Array.Empty<RuntimeTemporalCapturedStore>();
            _drafts = null;
            if (_draftBytes != null)
            {
                foreach (var bytes in _draftBytes)
                {
                    _budget.Release(bytes);
                }
            }
            _draftBytes = null;
            _presenceEdits = null;
            _incarnations = null;
            _objectDrafts = null;
            _budget.Release(_transientBytes);
            _transientBytes = 0;
            _budget.Release(_metadataBytes);
            _metadataBytes = 0;
            _candidateBytes = 0;
            _initialized = false;
            owner?.ReleaseWorkspace(this);
        }
    }
}
