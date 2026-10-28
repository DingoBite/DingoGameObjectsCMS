using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    public partial class RuntimeTemporalState
    {
        private RuntimeTemporalPublication _plan;
        private RuntimeTemporalStructurePublication _structuralRecovery;
        private ulong[] _writeVersions;
        private bool _disposeRequested;
        private readonly SafeMulticast<RuntimeTemporalHeadStamp> _publicationCompleted = new();

        public RuntimeTemporalStateStatus Status { get; private set; }
        public Exception LastFailure { get; private set; }
        public int StoreCount => _stores.Length;
        public event Action<RuntimeTemporalHeadStamp> PublicationCompleted
        {
            add => _publicationCompleted.Subscribe(value);
            remove => _publicationCompleted.Unsubscribe(value);
        }

        public RuntimeTemporalStoreSelection StoreAt(int index) => _stores[index];

        public RuntimeTemporalHistoryResult PreparePublication(RuntimeTemporalCandidate candidate, RuntimePatchCodecContext context, out RuntimeTemporalPublication plan)
        {
            plan = null;
            if (Status == RuntimeTemporalStateStatus.RecoveryFailed)
                return RuntimeTemporalHistoryResult.RecoveryFailed;
            if (_plan != null || Status != RuntimeTemporalStateStatus.Ready)
                return RuntimeTemporalHistoryResult.Busy;
            var result = ValidateCandidate(candidate);
            if (result != RuntimeTemporalHistoryResult.Success || candidate == null || candidate.IsReleased)
                return result == RuntimeTemporalHistoryResult.Success ? RuntimeTemporalHistoryResult.StaleOperation : result;
            if (!candidate.Anchor.Equals(Confirmed) || !candidate.ExpectedHead.Equals(Head))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            foreach (var store in _stores)
            {
                if (!store.Ownership.CanBeginPublication(Registration))
                    return RuntimeTemporalHistoryResult.Busy;
            }
            foreach (var binding in _bindings)
            {
                if (binding.RuntimeObject != null && (binding.RuntimeObject.ComponentsChanges.ContainsKey(binding.Handle.ComponentTypeId) || binding.RuntimeObject.StructureChanges.ContainsKey(binding.Handle.ComponentTypeId)))
                    return RuntimeTemporalHistoryResult.Busy;
            }
            return Prepare(candidate, context, false, out plan);
        }

        public RuntimeTemporalHistoryResult Recover(RuntimePatchCodecContext context, Func<RuntimeTemporalHistoryResult> completeParticipants = null)
        {
            if (Status != RuntimeTemporalStateStatus.RecoveryFailed || _plan != null)
                return _disposed ? RuntimeTemporalHistoryResult.StaleOwner : RuntimeTemporalHistoryResult.StaleOperation;
            foreach (var store in _stores)
            {
                if (!store.Store.CanCloseTemporalWrites || !store.Ownership.CanBeginPublication(Registration))
                    return RuntimeTemporalHistoryResult.Busy;
            }
            var result = Prepare(null, context, true, out var plan);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            using (plan)
            {
                return plan.Commit(completeParticipants);
            }
        }

        public RuntimeTemporalHistoryResult ValidatePublication(RuntimeTemporalPublication plan)
        {
            if (_disposed || !ReferenceEquals(_plan, plan) || plan.OperationId != OperationId || _disposeRequested)
                return RuntimeTemporalHistoryResult.StaleOperation;
            return ValidateCurrent();
        }

        /// <summary>Lifetime-only validation permits undo after cancellation, never writes a replacement incarnation.</summary>
        public bool CanRestorePublication(RuntimeTemporalPublication plan)
        {
            return !_disposed && ReferenceEquals(_plan, plan) && Registration.ValidateState(this) && BindingsAreCurrent();
        }

        public RuntimeTemporalHistoryResult ClosePublicationWrites(RuntimeTemporalPublication plan)
        {
            var result = ValidatePublication(plan);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            foreach (var store in _stores)
            {
                if (!store.Store.CanCloseTemporalWrites || !store.Ownership.CanBeginPublication(Registration))
                    return RuntimeTemporalHistoryResult.Busy;
            }
            var closed = 0;
            foreach (var store in _stores)
            {
                if (!store.Ownership.TryCloseWrites(Registration))
                {
                    for (var i = 0; i < closed; i++)
                    {
                        _stores[i].Ownership.OpenWrites(Registration);
                    }
                    return RuntimeTemporalHistoryResult.Busy;
                }
                closed++;
            }
            Status = RuntimeTemporalStateStatus.Publishing;
            return RuntimeTemporalHistoryResult.Success;
        }

        public void CommitPublicationRoot(RuntimeTemporalPublication plan, RuntimeTemporalCandidate candidate)
        {
            if (ValidatePublication(plan) != RuntimeTemporalHistoryResult.Success)
                throw new InvalidOperationException("An obsolete publication cannot replace the head.");
            if (Head.Version == ulong.MaxValue)
                throw new InvalidOperationException("Temporal head version range is exhausted.");
            var frame = candidate.TransferFrame(this);
            var previous = _head;
            _head = frame;
            Head = new RuntimeTemporalHeadStamp(_identity, Head.Version + 1, candidate.Boundary, candidate.Anchor);
            previous.DropIndex();
        }

        public void NotifyPublicationCompleted() => _publicationCompleted.Invoke(Head);

        public RuntimeTemporalStructurePublication StructuralRecovery => _structuralRecovery;

        public void RetainStructuralRecovery(RuntimeTemporalStructurePublication structure)
        {
            if (_structuralRecovery != null && !ReferenceEquals(_structuralRecovery, structure))
                throw new InvalidOperationException("An unresolved structural recovery cannot be replaced.");
            _structuralRecovery = structure;
        }

        public void ReleaseStructuralRecovery()
        {
            var recovery = _structuralRecovery;
            _structuralRecovery = null;
            recovery?.Dispose();
        }

        private void DisposeStructuralRecovery()
        {
            if (_structuralRecovery == null)
                return;
            if (_stores.Length == 0 || _stores[0].Ownership.Retired)
                _structuralRecovery.Dispose();
            else
                _stores[0].Ownership.RetainRecoveryResource(Registration, _structuralRecovery);
            _structuralRecovery = null;
        }

        public void FinishPublication(RuntimeTemporalPublication plan, bool recoveryFailed, Exception failure)
        {
            if (!ReferenceEquals(_plan, plan))
                return;
            LastFailure = failure;
            _plan = null;
            if (recoveryFailed)
            {
                Status = RuntimeTemporalStateStatus.RecoveryFailed;
                foreach (var store in _stores)
                {
                    store.Ownership.MarkRecoveryFailed(Registration);
                    store.Ownership.EndPublication(Registration);
                }
            }
            else
            {
                Status = RuntimeTemporalStateStatus.Ready;
                foreach (var store in _stores)
                {
                    store.Ownership.ClearRecoveryFailed(Registration);
                    store.Ownership.OpenWrites(Registration);
                }
            }
            if (_disposeRequested)
            {
                _disposeRequested = false;
                Dispose();
            }
        }

        private RuntimeTemporalHistoryResult Prepare(RuntimeTemporalCandidate candidate, RuntimePatchCodecContext context, bool recovery, out RuntimeTemporalPublication plan)
        {
            plan = null;
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (Head.Version == ulong.MaxValue || OperationId == ulong.MaxValue)
                throw new InvalidOperationException("Temporal publication version range is exhausted.");
            var prepared = new RuntimeTemporalPublication(this, candidate, context, recovery, OperationId + 1);
            var result = prepared.ReserveMetadata();
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                prepared.Dispose();
                return result;
            }
            _plan = prepared;
            OperationId++;
            Status = RuntimeTemporalStateStatus.Preparing;
            result = prepared.Prepare();
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                prepared.Dispose();
                return result;
            }
            plan = prepared;
            return RuntimeTemporalHistoryResult.Success;
        }

        private bool BindingsAreCurrent()
        {
            foreach (var binding in _bindings)
            {
                if (!binding.IsCurrent)
                    return false;
            }
            return true;
        }

        private bool DeferDisposal()
        {
            if (_plan == null || !_plan.IsExecuting)
                return false;
            _disposeRequested = true;
            _plan.Cancel();
            return true;
        }

        private void AttachAuthoritativeSources()
        {
            foreach (var selection in _stores)
            {
                var exactSelection = selection;
                selection.Ownership.RegisterAuthoritativeSource(Registration, (id, typeId) => CopyConfirmedForSource(exactSelection, id, typeId), () => Confirmed.Version);
                selection.Ownership.RegisterAuthoritativeStructureSource(Registration, () => CopyConfirmedStructure(exactSelection));
            }
        }

        private void DetachAuthoritativeSources()
        {
            foreach (var store in _stores)
            {
                store.Ownership.UnregisterAuthoritativeSource(Registration);
                store.Ownership.UnregisterAuthoritativeStructureSource(Registration);
            }
        }

        private GameRuntimeComponent CopyConfirmedForSource(RuntimeTemporalStoreSelection selection, long objectId, uint typeId)
        {
            if (_disposed || _confirmed == null)
                throw new InvalidOperationException("Temporal authoritative values require an explicitly accepted confirmed baseline.");
            if (ValidateCurrent() != RuntimeTemporalHistoryResult.Success)
                throw new InvalidOperationException("Authoritative read requires the current selected temporal bindings and write fence.");
            var expected = Confirmed;
            for (var i = 0; i < _bindings.Length; i++)
            {
                var binding = _bindings[i];
                if (!ReferenceEquals(binding.Selection, selection) || binding.Handle.ObjectId != objectId || binding.Handle.ComponentTypeId != typeId)
                    continue;
                var value = SourceComponent(_confirmed, i).Values?.Copy();
                if (_disposed || !expected.Equals(Confirmed) || ValidateCurrent() != RuntimeTemporalHistoryResult.Success)
                    throw new InvalidOperationException("Authoritative read lost its exact temporal baseline or binding.");
                return value;
            }
            throw new InvalidOperationException("The authoritative component is outside its registered temporal scope.");
        }

        private RuntimeStoreAuthoritativeObject[] CopyConfirmedStructure(RuntimeTemporalStoreSelection selection)
        {
            var records = new List<RuntimeStoreAuthoritativeObject>();
            for (var i = 0; i < ObjectCount; i++)
            {
                var binding = ObjectBindingAt(i);
                if (!binding.OwnsStructure || !ReferenceEquals(binding.Selection, selection))
                    continue;
                if (_disposed || _confirmed == null || ValidateCurrent() != RuntimeTemporalHistoryResult.Success)
                    throw new InvalidOperationException("Temporal authoritative membership requires an accepted confirmed baseline and current binding.");
                var expected = Confirmed;
                var captured = SourceObject(_confirmed, i);
                GameRuntimeObject value = null;
                if (captured.IsPresent)
                {
                    value = new GameRuntimeObject { InstanceId = binding.Handle.ObjectId, StoreId = selection.Store.Id, Realm = selection.Store.Realm, Key = captured.Key, AssetGUID = captured.AssetGUID, SourceAssetKey = captured.SourceAssetKey };
                    value.SetGuidRequired(captured.Guid);
                    if (captured.Origin.InstanceGuid.isValid)
                        value.SetOrigin(captured.Origin);
                    if (captured.AssetIdentity.IsValid)
                        value.SetRuntimeGameAssetIdentity(captured.AssetIdentity);
                    for (var c = 0; c < ComponentCount; c++)
                    {
                        var component = BindingAt(c);
                        if (!ReferenceEquals(component.Selection, selection) || component.Handle.ObjectId != binding.Handle.ObjectId)
                            continue;
                        var source = SourceComponent(_confirmed, c);
                        if (source.IsPresent)
                            value.AddOrReplaceById(component.Handle.ComponentTypeId, source.Values.Copy());
                    }
                    value.ClearDirty();
                }
                if (_disposed || !expected.Equals(Confirmed) || ValidateCurrent() != RuntimeTemporalHistoryResult.Success)
                    throw new InvalidOperationException("Authoritative membership lost its exact confirmed baseline.");
                records.Add(new RuntimeStoreAuthoritativeObject(binding.Handle.ObjectId, value, captured.ParentId, captured.SiblingIndex));
            }
            return records.ToArray();
        }
    }
}
