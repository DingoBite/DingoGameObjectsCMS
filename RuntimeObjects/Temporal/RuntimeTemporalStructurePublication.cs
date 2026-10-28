using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>Prepared structural half of a temporal publication. Unresolved owner undo retains every participant.</summary>
    public class RuntimeTemporalStructurePublication : IDisposable
    {
        private readonly RuntimeTemporalState _owner;
        private RuntimeTemporalReadLease _before;
        private RuntimeTemporalReadLease _after;
        private bool _ownsLeases;
        private readonly List<RuntimeTemporalPreparedLifecycle> _lifecycle = new();
        private readonly List<RuntimeStoreTemporalStructure> _stores = new();
        private readonly GameRuntimeComponent[] _beforeComponents;
        private readonly GameRuntimeComponent[] _targets;
        private readonly bool[] _changed;
        private readonly GameRuntimeObject[] _beforeObjects;
        private int _appliedLifecycle;
        private int _appliedStores;
        private long _bytes;
        private bool _released;
        private bool _undone;
        public bool HasChanges => _lifecycle.Count != 0;
        public bool WasApplied => _appliedStores != 0 || _appliedLifecycle != 0;

        public RuntimeTemporalStructurePublication(RuntimeTemporalState owner, RuntimeTemporalReadLease before, RuntimeTemporalReadLease after)
        {
            _owner = owner;
            _before = before;
            _after = after;
            _beforeComponents = new GameRuntimeComponent[owner.ComponentCount];
            _targets = new GameRuntimeComponent[owner.ComponentCount];
            _changed = new bool[owner.ComponentCount];
            _beforeObjects = new GameRuntimeObject[owner.ObjectCount];
            for (var i = 0; i < owner.ComponentCount; i++)
            {
                _beforeComponents[i] = owner.BindingAt(i).Component;
                _targets[i] = _beforeComponents[i];
            }
            for (var i = 0; i < owner.ObjectCount; i++)
            {
                _beforeObjects[i] = owner.ObjectBindingAt(i).RuntimeObject;
            }
        }

        public RuntimeTemporalHistoryResult Prepare(Func<RuntimeTemporalHistoryResult> validate)
        {
            var result = _before.TryRetain(out var retainedBefore);
            if (result != RuntimeTemporalHistoryResult.Success)
                return result;
            result = _after.TryRetain(out var retainedAfter);
            if (result != RuntimeTemporalHistoryResult.Success)
            {
                retainedBefore.Dispose();
                return result;
            }
            _before = retainedBefore;
            _after = retainedAfter;
            _ownsLeases = true;
            var objectRows = new List<RuntimeStoreTemporalObject>[_owner.StoreCount];
            var componentRows = new List<RuntimeStoreTemporalComponent>[_owner.StoreCount];
            for (var i = 0; i < objectRows.Length; i++)
            {
                objectRows[i] = new List<RuntimeStoreTemporalObject>();
                componentRows[i] = new List<RuntimeStoreTemporalComponent>();
            }
            for (var i = 0; i < _owner.ObjectCount; i++)
            {
                var binding = _owner.ObjectBindingAt(i);
                var before = ObjectAt(_before, binding.Handle);
                var after = ObjectAt(_after, binding.Handle);
                var changed = !SameObject(before, after);
                var indices = new List<int>();
                var beforeValues = new List<RuntimeTemporalCapturedComponent>();
                var afterValues = new List<RuntimeTemporalCapturedComponent>();
                for (var c = 0; c < _owner.ComponentCount; c++)
                {
                    var component = _owner.BindingAt(c);
                    if (!ReferenceEquals(component.Selection, binding.Selection) || component.Handle.ObjectId != binding.Handle.ObjectId)
                        continue;
                    var previous = ComponentAt(_before, component.Handle);
                    var next = ComponentAt(_after, component.Handle);
                    indices.Add(c);
                    beforeValues.Add(previous);
                    afterValues.Add(next);
                    changed |= previous.IsPresent != next.IsPresent || previous.Incarnation != next.Incarnation;
                }
                if (!changed)
                    continue;
                if (!binding.OwnsStructure && !SameObject(before, after))
                    return RuntimeTemporalHistoryResult.WriterConflict;
                var request = new RuntimeTemporalLifecycleRequest(binding.Selection.Store, binding.Handle.ObjectId, binding.RuntimeObject, before, after, binding.OwnsStructure, beforeValues.ToArray(), afterValues.ToArray());
                var prepared = binding.LifecycleOwner.Prepare(request);
                if (prepared == null)
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                _lifecycle.Add(prepared);
                if (prepared.EstimatedBytes < 0 || !_owner.Budget.TryReserve(prepared.EstimatedBytes))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                _bytes = checked(_bytes + prepared.EstimatedBytes);
                result = validate();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
                var target = prepared.TargetObject;
                if (after.IsPresent != (target != null))
                    return RuntimeTemporalHistoryResult.IncompleteState;
                if (target != null && (target.InstanceId != binding.Handle.ObjectId || !target.StoreId.Equals(binding.Selection.Store.Id) || target.Realm != binding.Selection.Store.Realm))
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                if (before.IsPresent && after.IsPresent && before.Incarnation == after.Incarnation && !ReferenceEquals(target, binding.RuntimeObject))
                    return RuntimeTemporalHistoryResult.StaleBinding;
                if (target != null && !MatchesDefinition(target, after))
                    return RuntimeTemporalHistoryResult.SchemaMismatch;
                var storeIndex = StoreIndex(binding.Selection);
                if (binding.OwnsStructure && (!SameObject(before, after) || !ReferenceEquals(target, binding.RuntimeObject)))
                    objectRows[storeIndex].Add(new RuntimeStoreTemporalObject(binding.Handle.ObjectId, target, after.ParentId, after.SiblingIndex, after.IsRoot));
                for (var c = 0; c < indices.Count; c++)
                {
                    var index = indices[c];
                    var component = _owner.BindingAt(index);
                    var next = afterValues[c];
                    var previous = beforeValues[c];
                    var value = prepared.Component(component.Handle.ComponentTypeId);
                    if (next.IsPresent != (value != null) || value != null && value.GetType() != component.Codec.ComponentRuntimeType)
                        return RuntimeTemporalHistoryResult.SchemaMismatch;
                    if (previous.IsPresent && next.IsPresent && before.Incarnation == after.Incarnation && previous.Incarnation == next.Incarnation && !ReferenceEquals(value, component.Component))
                        return RuntimeTemporalHistoryResult.StaleBinding;
                    if (binding.OwnsStructure && target != null && !ReferenceEquals(target, binding.RuntimeObject) && !ReferenceEquals(target.GetById(component.Handle.ComponentTypeId), value))
                        return RuntimeTemporalHistoryResult.IncompleteState;
                    _targets[index] = value;
                    _changed[index] = previous.IsPresent != next.IsPresent || previous.Incarnation != next.Incarnation || before.Incarnation != after.Incarnation;
                    if ((!binding.OwnsStructure || ReferenceEquals(target, binding.RuntimeObject)) && _changed[index])
                        componentRows[storeIndex].Add(new RuntimeStoreTemporalComponent(component.Handle.ObjectId, component.Handle.ComponentTypeId, value));
                }
                if (binding.OwnsStructure && target != null && !ReferenceEquals(target, binding.RuntimeObject) && target.Components.Count != CountPresent(afterValues))
                    return RuntimeTemporalHistoryResult.IncompleteState;
            }
            for (var i = 0; i < objectRows.Length; i++)
            {
                if (objectRows[i].Count == 0 && componentRows[i].Count == 0)
                    continue;
                var store = _owner.StoreAt(i).Store;
                var objects = objectRows[i].ToArray();
                var components = componentRows[i].ToArray();
                var estimate = store.EstimateTemporalStructureBytes(objects, components);
                if (!_owner.Budget.TryReserve(estimate))
                    return RuntimeTemporalHistoryResult.BudgetExceeded;
                _bytes = checked(_bytes + estimate);
                var plan = store.PrepareTemporalStructure(_owner.Registration, objects, components);
                _stores.Add(plan);
                if (plan.EstimatedBytes > estimate)
                {
                    if (!_owner.Budget.TryReserve(plan.EstimatedBytes - estimate))
                        return RuntimeTemporalHistoryResult.BudgetExceeded;
                    _bytes = checked(_bytes + plan.EstimatedBytes - estimate);
                }
            }
            return validate();
        }

        public GameRuntimeComponent TargetAt(int index) => _targets[index];
        public GameRuntimeComponent BeforeAt(int index) => _beforeComponents[index];
        public bool ChangesComponent(int index) => _changed[index];

        public RuntimeStoreLocalPublication PrepareNotification(RuntimeStore store, ObjectComponentDirty[] changes)
        {
            foreach (var plan in _stores)
            {
                if (ReferenceEquals(plan.Store, store))
                    return new RuntimeStoreLocalPublication(store, changes, plan.StructureChanges, plan.ComponentStructureChanges);
            }
            return new RuntimeStoreLocalPublication(store, changes);
        }

        public RuntimeTemporalHistoryResult ApplyStores(Func<RuntimeTemporalHistoryResult> validate)
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                _appliedStores = i + 1;
                try
                {
                    _stores[i].Apply();
                }
                finally
                {
                    RefreshBindings(false);
                }
                var result = validate();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        public RuntimeTemporalHistoryResult ApplyParticipants(Func<RuntimeTemporalHistoryResult> validate)
        {
            for (var i = 0; i < _lifecycle.Count; i++)
            {
                _appliedLifecycle = i + 1;
                _lifecycle[i].Apply();
                var result = validate();
                if (result != RuntimeTemporalHistoryResult.Success)
                    return result;
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        public void Undo()
        {
            if (_undone)
                return;
            for (var i = _appliedLifecycle - 1; i >= 0; i--)
            {
                RequireCurrentOwner();
                _lifecycle[i].Undo();
                _appliedLifecycle = i;
            }
            for (var i = _appliedStores - 1; i >= 0; i--)
            {
                RequireCurrentOwner();
                try
                {
                    _stores[i].Undo();
                    _appliedStores = i;
                }
                finally
                {
                    RefreshBindings(true);
                }
            }
            _undone = true;
        }

        public Exception Complete()
        {
            Exception failure = null;
            foreach (var lifecycle in _lifecycle)
            {
                if (_owner.IsDisposed || !_owner.Registration.ValidateState(_owner))
                    return failure;
                try
                {
                    lifecycle.Complete();
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                    Debug.LogException(exception);
                }
            }
            return failure;
        }

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            foreach (var store in _stores)
            {
                try
                {
                    store.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
            foreach (var lifecycle in _lifecycle)
            {
                try
                {
                    lifecycle.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
            if (_ownsLeases)
            {
                _before.Dispose();
                _after.Dispose();
            }
            _before = null;
            _after = null;
            _owner.Budget.Release(_bytes);
            _bytes = 0;
        }

        private void RefreshBindings(bool undo)
        {
            if (_owner.IsDisposed || !_owner.Registration.ValidateState(_owner))
                return;
            for (var i = 0; i < _owner.ObjectCount; i++)
            {
                var binding = _owner.ObjectBindingAt(i);
                binding.Selection.Store.TryTakeRO(binding.Handle.ObjectId, out var current);
                var before = ObjectAt(_before, binding.Handle);
                var after = ObjectAt(_after, binding.Handle);
                var incarnation = ReferenceEquals(current, _beforeObjects[i]) ? before.Incarnation : after.Incarnation;
                binding.RefreshLive(current, incarnation);
            }
            for (var i = 0; i < _owner.ComponentCount; i++)
            {
                var binding = _owner.BindingAt(i);
                binding.Selection.Store.TryTakeRO(binding.Handle.ObjectId, out var current);
                var component = current?.GetById(binding.Handle.ComponentTypeId);
                var source = undo && ReferenceEquals(component, _beforeComponents[i]) ? _before : ReferenceEquals(component, _targets[i]) ? _after : _before;
                binding.RefreshLive(current, component, ComponentAt(source, binding.Handle).Incarnation);
            }
        }

        private void RequireCurrentOwner()
        {
            if (_owner.IsDisposed || !_owner.Registration.ValidateState(_owner))
                throw new InvalidOperationException("A retired structural participant cannot restore its replacement.");
        }

        private int StoreIndex(RuntimeTemporalStoreSelection selection)
        {
            for (var i = 0; i < _owner.StoreCount; i++)
            {
                if (ReferenceEquals(_owner.StoreAt(i), selection))
                    return i;
            }
            throw new InvalidOperationException("A structural binding lost its selected Store.");
        }

        public static RuntimeTemporalCapturedComponent ComponentAt(RuntimeTemporalReadLease frame, RuntimeTemporalComponentHandle handle)
        {
            for (var i = 0; i < frame.ComponentCount; i++)
            {
                var component = frame.ComponentAt(i);
                if (component.Handle.Equals(handle))
                    return component;
            }
            return RuntimeTemporalCapturedComponent.Absent(handle);
        }

        public static RuntimeTemporalCapturedObject ObjectAt(RuntimeTemporalReadLease frame, RuntimeTemporalObjectHandle handle)
        {
            for (var i = 0; i < frame.ObjectCount; i++)
            {
                var value = frame.TakeObject(i);
                if (value.Handle.Equals(handle))
                    return value;
            }
            return RuntimeTemporalCapturedObject.Absent(handle);
        }

        public static bool SameObject(RuntimeTemporalCapturedObject left, RuntimeTemporalCapturedObject right)
        {
            return left.Handle.Equals(right.Handle) && left.IsPresent == right.IsPresent && left.Incarnation == right.Incarnation && (!left.IsPresent || left.Origin.Equals(right.Origin) && left.Key.Equals(right.Key) && left.AssetGUID.Equals(right.AssetGUID) && left.SourceAssetKey.Equals(right.SourceAssetKey) && left.Guid.Equals(right.Guid) && left.AssetIdentity.Equals(right.AssetIdentity) && left.ParentId == right.ParentId && left.SiblingIndex == right.SiblingIndex && left.IsRoot == right.IsRoot);
        }

        public static bool MatchesDefinition(GameRuntimeObject value, RuntimeTemporalCapturedObject definition)
        {
            return value.Origin.Equals(definition.Origin) && value.Key.Equals(definition.Key) && value.AssetGUID.Equals(definition.AssetGUID) && value.SourceAssetKey.Equals(definition.SourceAssetKey) && value.GUID.Equals(definition.Guid) && value.RuntimeGameAssetIdentity.Equals(definition.AssetIdentity);
        }

        private static int CountPresent(List<RuntimeTemporalCapturedComponent> values)
        {
            var count = 0;
            foreach (var value in values)
            {
                if (value.IsPresent)
                    count++;
            }
            return count;
        }
    }
}
