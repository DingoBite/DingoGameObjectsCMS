using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>One-use prepared value installation and a local cohort boundary. Ordinary dirty queues are never borrowed.</summary>
    public class RuntimeTemporalPublication : IDisposable
    {
        public const long PLAN_BYTES = 512;
        private RuntimeTemporalState _owner;
        private RuntimeTemporalCandidate _candidate;
        private readonly RuntimeTemporalHistoryBudget _budget;
        private RuntimePatchCodecContext _context;
        private readonly bool _recovery;
        private RuntimeTemporalReadLease _before;
        private RuntimeTemporalReadLease _after;
        private RuntimePreparedComponentValue[] _install;
        private RuntimePreparedComponentValue[] _undo;
        private RuntimeStoreLocalPublication[] _notifications;
        private RuntimeTemporalStructurePublication _structure;
        private bool[] _attempted;
        private long _bytes;
        private bool _cancelled;
        private bool _executing;
        private bool _finished;
        private bool _committed;
        private bool _metadataReserved;
        private bool _prepareStarted;
        private bool _prepared;
        private Exception _failure;

        public readonly ulong OperationId;
        public RuntimeTemporalPublicationState State { get; private set; }
        public bool IsExecuting => _executing;

        public RuntimeTemporalPublication(RuntimeTemporalState owner, RuntimeTemporalCandidate candidate, RuntimePatchCodecContext context, bool recovery, ulong operationId)
        {
            _owner = owner;
            _candidate = candidate;
            _budget = owner.Budget;
            _context = context;
            _recovery = recovery;
            _failure = recovery ? owner.LastFailure : null;
            OperationId = operationId;
        }

        public RuntimeTemporalHistoryResult ReserveMetadata()
        {
            if (_finished || _executing || _metadataReserved || _prepareStarted || _owner == null)
                return RuntimeTemporalHistoryResult.StaleOperation;
            var bytes = checked(PLAN_BYTES + _owner.ComponentCount * 256L + _owner.StoreCount * 256L + _owner.ObjectCount * 256L);
            if (!_budget.TryReserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            _bytes = bytes;
            _metadataReserved = true;
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalHistoryResult Prepare()
        {
            if (_finished || _executing || _prepareStarted || !_metadataReserved || _owner == null)
                return RuntimeTemporalHistoryResult.StaleOperation;
            _prepareStarted = true;
            _executing = true;
            try
            {
                var result = Check();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                result = _owner.TryReadHead(_owner.Head, out _before);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                if (!_recovery)
                {
                    result = _candidate.TryRead(out _after);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                }
                if (!_recovery && _owner.ObjectCount != 0)
                {
                    _structure = new RuntimeTemporalStructurePublication(_owner, _before, _after);
                    result = _structure.Prepare(Check);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return result;
                }
                var count = _owner.ComponentCount;
                _install = new RuntimePreparedComponentValue[count];
                _undo = new RuntimePreparedComponentValue[count];
                _attempted = new bool[count];
                _notifications = new RuntimeStoreLocalPublication[_owner.StoreCount];
                var changes = new List<ObjectComponentDirty>[_owner.StoreCount];
                for (var i = 0; i < changes.Length; i++)
                {
                    changes[i] = new List<ObjectComponentDirty>();
                }
                for (var i = 0; i < count; i++)
                {
                    var binding = _owner.BindingAt(i);
                    var baseline = RuntimeTemporalStructurePublication.ComponentAt(_before, binding.Handle).Values;
                    var target = _recovery ? baseline : RuntimeTemporalStructurePublication.ComponentAt(_after, binding.Handle).Values;
                    var targetComponent = _recovery ? _owner.StructuralRecovery?.BeforeAt(i) ?? binding.Component : _structure?.TargetAt(i) ?? binding.Component;
                    var presenceChanged = _structure?.ChangesComponent(i) == true;
                    if (!_recovery && !presenceChanged && ReferenceEquals(baseline, target))
                        continue;
                    var changed = _recovery || presenceChanged;
                    if (!_recovery && !presenceChanged && baseline != null && target != null)
                    {
                        var comparisonStart = _bytes;
                        result = CopyForComparison(baseline, binding.Codec, out var previous);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        result = CopyForComparison(target, binding.Codec, out var next);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        changed = binding.Codec.BuildPatch(previous, next, _context) != null;
                        result = Check();
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                        Release(_bytes - comparisonStart);
                    }
                    if (!changed && baseline == null && target == null)
                        continue;
                    if (!changed)
                        continue;
                    if (target != null)
                    {
                        result = PrepareValue(target, targetComponent, out _install[i]);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                    }
                    if (!_recovery)
                    {
                        if (baseline != null && binding.Component != null)
                        {
                            result = PrepareValue(baseline, binding.Component, out _undo[i]);
                            if (result != RuntimeTemporalHistoryResult.Success)
                                return result;
                        }
                        for (var storeIndex = 0; storeIndex < changes.Length; storeIndex++)
                        {
                            if (target != null && ReferenceEquals(_owner.StoreAt(storeIndex), binding.Selection))
                                changes[storeIndex].Add(new ObjectComponentDirty(binding.Handle.ObjectId, new ComponentDirty(binding.Handle.ComponentTypeId)));
                        }
                    }
                }
                for (var i = 0; i < changes.Length; i++)
                {
                    _notifications[i] = _structure == null ? new RuntimeStoreLocalPublication(_owner.StoreAt(i).Store, changes[i].ToArray()) : _structure.PrepareNotification(_owner.StoreAt(i).Store, changes[i].ToArray());
                }
                result = Check();
                _prepared = result == RuntimeTemporalHistoryResult.Success;
                return result;
            }
            catch (Exception exception)
            {
                _failure = exception;
                return RuntimeTemporalHistoryResult.InstallFailed;
            }
            finally
            {
                _executing = false;
            }
        }

        public RuntimeTemporalHistoryResult Commit(Func<RuntimeTemporalHistoryResult> completeParticipants = null, Action<RuntimeTemporalHeadStamp> headCommitted = null)
        {
            if (_finished || _executing || !_prepared || State != RuntimeTemporalPublicationState.Prepared)
                return RuntimeTemporalHistoryResult.StaleOperation;
            _executing = true;
            try
            {
                var result = Check();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return Abort(result);
                if (!CanAdvanceNotifications())
                    return Abort(RuntimeTemporalHistoryResult.InstallFailed);
                result = _owner.ClosePublicationWrites(this);
                if (result != RuntimeTemporalHistoryResult.Success)
                    return Abort(result);
                State = RuntimeTemporalPublicationState.Applying;
                if (_recovery)
                    _owner.StructuralRecovery?.Undo();
                else if (_structure != null)
                {
                    result = _structure.ApplyStores(Check);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return Abort(result);
                }
                for (var i = 0; i < _install.Length; i++)
                {
                    if (_install[i] == null)
                        continue;
                    _attempted[i] = true;
                    _install[i].Apply();
                    result = Check();
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return Abort(result);
                }
                if (!_recovery && _structure != null)
                {
                    result = _structure.ApplyParticipants(Check);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return Abort(result);
                }
                if (completeParticipants != null)
                {
                    result = completeParticipants();
                    var current = Check();
                    if (current != RuntimeTemporalHistoryResult.Success)
                        return Abort(current);
                    if (result != RuntimeTemporalHistoryResult.Success)
                        return Abort(result);
                }
                if (!_recovery)
                {
                    if (!CanAdvanceNotifications())
                        return Abort(RuntimeTemporalHistoryResult.InstallFailed);
                    _owner.CommitPublicationRoot(this, _candidate);
                    _candidate = null;
                    _committed = true;
                    State = RuntimeTemporalPublicationState.Committed;
                    foreach (var notification in _notifications)
                    {
                        notification.Advance();
                    }
                    try { headCommitted?.Invoke(_owner.Head); }
                    catch (Exception exception) { Debug.LogException(exception); }
                    foreach (var notification in _notifications)
                    {
                        if (!_owner.CanRestorePublication(this))
                            break;
                        notification.Notify();
                    }
                    if (_owner.CanRestorePublication(this))
                        _owner.NotifyPublicationCompleted();
                    _failure = _structure?.Complete();
                }
                else
                {
                    _committed = true;
                    State = RuntimeTemporalPublicationState.Committed;
                    _owner.ReleaseStructuralRecovery();
                }
                if (_recovery)
                    _failure = null;
                return RuntimeTemporalHistoryResult.Success;
            }
            catch (Exception exception)
            {
                _failure = exception;
                return _committed ? RuntimeTemporalHistoryResult.Success : Abort(RuntimeTemporalHistoryResult.InstallFailed);
            }
            finally
            {
                _executing = false;
                Finish();
            }
        }

        public void Cancel() => _cancelled = true;

        public void Dispose()
        {
            if (_finished)
                return;
            if (_executing)
            {
                _cancelled = true;
                return;
            }
            if (State == RuntimeTemporalPublicationState.Prepared)
                State = _recovery ? RuntimeTemporalPublicationState.RecoveryFailed : RuntimeTemporalPublicationState.Released;
            Finish();
        }

        private RuntimeTemporalHistoryResult Check()
        {
            if (_cancelled || _owner == null)
                return RuntimeTemporalHistoryResult.StaleOperation;
            var result = _owner.ValidatePublication(this);
            if (result != RuntimeTemporalHistoryResult.Success || _recovery)
                return result;
            if (_candidate == null || _candidate.IsReleased)
                return RuntimeTemporalHistoryResult.StaleOperation;
            return _owner.OwnsCandidate(_candidate) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.StaleOperation;
        }

        private bool CanAdvanceNotifications()
        {
            foreach (var notification in _notifications)
            {
                if (!notification.CanAdvance)
                    return false;
            }
            return true;
        }

        private RuntimeTemporalHistoryResult Abort(RuntimeTemporalHistoryResult result)
        {
            if (_recovery)
            {
                State = RuntimeTemporalPublicationState.RecoveryFailed;
                if (_owner.StructuralRecovery != null)
                    return RuntimeTemporalHistoryResult.RecoveryFailed;
                if (_attempted != null)
                {
                    foreach (var attempted in _attempted)
                    {
                        if (attempted)
                            return RuntimeTemporalHistoryResult.RecoveryFailed;
                    }
                }
                return result;
            }
            if (_structure != null && _structure.WasApplied)
            {
                if (!_owner.CanRestorePublication(this))
                {
                    State = RuntimeTemporalPublicationState.Aborted;
                    return RuntimeTemporalHistoryResult.StaleOwner;
                }
                try
                {
                    _structure.Undo();
                }
                catch (Exception exception)
                {
                    _failure = exception;
                    if (!_owner.CanRestorePublication(this))
                    {
                        State = RuntimeTemporalPublicationState.Aborted;
                        return RuntimeTemporalHistoryResult.StaleOwner;
                    }
                    _owner.RetainStructuralRecovery(_structure);
                    _structure = null;
                    State = RuntimeTemporalPublicationState.RecoveryFailed;
                    return RuntimeTemporalHistoryResult.RecoveryFailed;
                }
            }
            var touched = false;
            for (var i = _attempted == null ? -1 : _attempted.Length - 1; i >= 0; i--)
            {
                if (!_attempted[i])
                    continue;
                touched = true;
                if (!_owner.CanRestorePublication(this))
                {
                    State = RuntimeTemporalPublicationState.Aborted;
                    return RuntimeTemporalHistoryResult.StaleOwner;
                }
                try
                {
                    _undo[i]?.Apply();
                }
                catch (Exception exception)
                {
                    _failure = exception;
                    State = RuntimeTemporalPublicationState.RecoveryFailed;
                    return RuntimeTemporalHistoryResult.RecoveryFailed;
                }
            }
            if (touched && !_owner.CanRestorePublication(this))
                result = RuntimeTemporalHistoryResult.StaleOwner;
            State = RuntimeTemporalPublicationState.Aborted;
            return result;
        }

        private RuntimeTemporalHistoryResult CopyForComparison(RuntimeComponentValueSnapshot snapshot, RuntimeComponentPatchCodec codec, out GameRuntimeComponent value)
        {
            value = null;
            var bytes = snapshot.EstimatedBytes;
            var result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (!Reserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            value = snapshot.Copy();
            result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            var owned = codec.EstimateSchemaValueBytes(value);
            result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            return Resize(bytes, owned) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BudgetExceeded;
        }

        private RuntimeTemporalHistoryResult PrepareValue(RuntimeComponentValueSnapshot snapshot, GameRuntimeComponent target, out RuntimePreparedComponentValue prepared)
        {
            prepared = null;
            var bytes = snapshot.EstimatedBytes;
            var result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            if (!Reserve(bytes))
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            prepared = snapshot.PrepareRestore(_owner.Codecs, target);
            result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            var owned = prepared.EstimatedBytes;
            result = Check();
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            return Resize(bytes, owned) ? RuntimeTemporalHistoryResult.Success : RuntimeTemporalHistoryResult.BudgetExceeded;
        }

        private bool Reserve(long bytes)
        {
            if (!_budget.TryReserve(bytes))
                return false;
            _bytes = checked(_bytes + bytes);
            return true;
        }

        private bool Resize(long previous, long bytes)
        {
            if (bytes > previous)
                return Reserve(bytes - previous);
            Release(previous - bytes);
            return true;
        }

        private void Release(long bytes)
        {
            _budget.Release(bytes);
            _bytes -= bytes;
        }

        private void Finish()
        {
            if (_finished)
                return;
            _finished = true;
            var owner = _owner;
            _owner = null;
            _context = null;
            _before?.Dispose();
            _after?.Dispose();
            _before = null;
            _after = null;
            if (_install != null)
            {
                foreach (var value in _install)
                {
                    value?.Dispose();
                }
            }
            if (_undo != null)
            {
                foreach (var value in _undo)
                {
                    value?.Dispose();
                }
            }
            if (_notifications != null)
            {
                foreach (var value in _notifications)
                {
                    value?.Dispose();
                }
            }
            _install = null;
            _undo = null;
            _notifications = null;
            _attempted = null;
            _structure?.Dispose();
            _structure = null;
            if (State == RuntimeTemporalPublicationState.Aborted || State == RuntimeTemporalPublicationState.RecoveryFailed)
                _candidate?.Dispose();
            _candidate = null;
            Release(_bytes);
            owner?.FinishPublication(this, State == RuntimeTemporalPublicationState.RecoveryFailed, _failure);
        }
    }
}
