using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    public readonly struct RuntimeStoreAuthoritativeObject
    {
        public readonly long ObjectId;
        public readonly GameRuntimeObject Value;
        public readonly long ParentObjectId;
        public readonly int SiblingIndex;

        public RuntimeStoreAuthoritativeObject(long objectId, GameRuntimeObject value, long parentObjectId, int siblingIndex)
        {
            ObjectId = objectId;
            Value = value;
            ParentObjectId = parentObjectId;
            SiblingIndex = siblingIndex;
        }
    }

    /// <summary>One composed authoritative membership and topology used throughout an export.</summary>
    public class RuntimeStoreAuthoritativeReadView
    {
        private readonly Dictionary<long, GameRuntimeObject> _objects;
        private readonly Dictionary<long, List<long>> _children;
        private readonly Func<GameRuntimeObject, GameRuntimeObject> _project;
        private readonly HashSet<long> _materialized = new();
        public readonly IReadOnlyList<long> RootIds;
        public int Count => _objects.Count;

        public RuntimeStoreAuthoritativeReadView(Dictionary<long, GameRuntimeObject> objects, Dictionary<long, List<long>> children, IReadOnlyList<long> rootIds, Func<GameRuntimeObject, GameRuntimeObject> project)
        {
            _objects = objects;
            _children = children;
            RootIds = rootIds;
            _project = project;
        }

        public bool ContainsObject(long objectId) => _objects.ContainsKey(objectId);

        public bool TryTakeRO(long objectId, out GameRuntimeObject value)
        {
            if (!_objects.TryGetValue(objectId, out value))
                return false;
            if (_materialized.Contains(objectId))
                return true;
            value = _project(value);
            _objects[objectId] = value;
            _materialized.Add(objectId);
            return true;
        }

        public bool TryTakeObjectGuid(long objectId, out Hash128 objectGuid)
        {
            objectGuid = default;
            if (!_objects.TryGetValue(objectId, out var value))
                return false;
            objectGuid = value.GUID;
            return true;
        }

        public bool TryGetObjectId(Hash128 objectGuid, out long objectId)
        {
            foreach (var pair in _objects)
            {
                if (pair.Value.GUID != objectGuid)
                    continue;
                objectId = pair.Key;
                return true;
            }
            objectId = default;
            return false;
        }

        public bool TryTakeChildren(long objectId, out IReadOnlyList<long> children)
        {
            children = null;
            if (!_children.TryGetValue(objectId, out var values))
                return false;
            children = values;
            return true;
        }
    }

    public partial class RuntimeStore
    {
        /// <summary>Composes ordinary live membership with confirmed temporal structure and selected component values.</summary>
        public RuntimeStoreAuthoritativeReadView TakeAuthoritativeReadView()
        {
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            var ownership = _temporalOwnership;
            var epoch = Epoch;
            var generation = StoreGeneration;
            var resolveComponent = ownership?.CaptureAuthoritativeComponentSource();
            var structure = ownership?.ResolveAuthoritativeStructure() ?? Array.Empty<RuntimeStoreAuthoritativeObject>();
            var owned = new HashSet<long>();
            var objects = new Dictionary<long, GameRuntimeObject>();
            foreach (var record in structure)
            {
                if (!owned.Add(record.ObjectId))
                    throw new InvalidOperationException($"Store '{Id}' has duplicate authoritative structural owner for object {record.ObjectId}.");
                if (record.Value == null)
                    continue;
                if (record.Value.InstanceId != record.ObjectId)
                    throw new InvalidOperationException($"Store '{Id}' authoritative object identity does not match {record.ObjectId}.");
                objects.Add(record.ObjectId, record.Value);
            }
            foreach (var pair in _all.V)
            {
                if (!owned.Contains(pair.Key))
                    objects.Add(pair.Key, pair.Value);
            }
            var children = new Dictionary<long, List<long>>();
            var parentByChild = new Dictionary<long, long>();
            foreach (var pair in _childrenByParent)
            {
                foreach (var childId in pair.Value)
                {
                    if (owned.Contains(childId))
                        continue;
                    if (!objects.ContainsKey(pair.Key) || !objects.ContainsKey(childId))
                        throw new InvalidOperationException($"Store '{Id}' authoritative hierarchy contains an ordinary child of an absent object.");
                    if (!children.TryGetValue(pair.Key, out var siblings))
                        children.Add(pair.Key, siblings = new List<long>());
                    siblings.Add(childId);
                    parentByChild.Add(childId, pair.Key);
                }
            }
            Array.Sort(structure, (left, right) =>
            {
                var parent = left.ParentObjectId.CompareTo(right.ParentObjectId);
                var sibling = left.SiblingIndex.CompareTo(right.SiblingIndex);
                return parent != 0 ? parent : sibling != 0 ? sibling : left.ObjectId.CompareTo(right.ObjectId);
            });
            foreach (var record in structure)
            {
                if (record.Value == null || record.ParentObjectId == RuntimeStoreStructureChange.NO_PARENT_ID)
                    continue;
                if (!objects.ContainsKey(record.ParentObjectId) || record.ObjectId == record.ParentObjectId)
                    throw new InvalidOperationException($"Store '{Id}' authoritative object {record.ObjectId} has an absent or invalid parent {record.ParentObjectId}.");
                if (!children.TryGetValue(record.ParentObjectId, out var siblings))
                    children.Add(record.ParentObjectId, siblings = new List<long>());
                if (record.SiblingIndex < 0 || record.SiblingIndex > siblings.Count)
                    throw new InvalidOperationException($"Store '{Id}' authoritative object {record.ObjectId} has invalid sibling index {record.SiblingIndex}.");
                siblings.Insert(record.SiblingIndex, record.ObjectId);
                parentByChild.Add(record.ObjectId, record.ParentObjectId);
            }
            var roots = new List<long>();
            foreach (var objectId in objects.Keys)
            {
                if (!parentByChild.ContainsKey(objectId))
                    roots.Add(objectId);
            }
            roots.Sort();
            var visited = new HashSet<long>();
            var pending = new List<long>(roots);
            while (pending.Count != 0)
            {
                var last = pending.Count - 1;
                var objectId = pending[last];
                pending.RemoveAt(last);
                if (!visited.Add(objectId))
                    throw new InvalidOperationException($"Store '{Id}' authoritative hierarchy repeats object {objectId}.");
                if (children.TryGetValue(objectId, out var descendants))
                    pending.AddRange(descendants);
            }
            if (visited.Count != objects.Count)
                throw new InvalidOperationException($"Store '{Id}' authoritative hierarchy contains an unreachable cycle.");
            if (Retired || !ReferenceEquals(_temporalOwnership, ownership) || ownership?.Retired == true || Epoch != epoch || StoreGeneration != generation)
                throw new InvalidOperationException($"Store '{Id}' retired while composing authoritative membership.");
            return new RuntimeStoreAuthoritativeReadView(objects, children, roots.AsReadOnly(), current =>
            {
                if (Retired || !ReferenceEquals(_temporalOwnership, ownership) || ownership?.Retired == true || Epoch != epoch || StoreGeneration != generation)
                    throw new InvalidOperationException($"Store '{Id}' retired before authoritative value materialization.");
                var projected = owned.Contains(current.InstanceId) ? current : ProjectAuthoritativeValues(current, ownership, resolveComponent);
                if (Retired || !ReferenceEquals(_temporalOwnership, ownership) || ownership?.Retired == true || Epoch != epoch || StoreGeneration != generation)
                    throw new InvalidOperationException($"Store '{Id}' retired during authoritative value materialization.");
                return projected;
            });
        }

        public bool IsAuthoritativeObjectPresent(long objectId)
        {
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative membership from retired Store '{Id}'.");
            if (_temporalOwnership?.HasAuthoritativeStructureRequirements == true)
            {
                foreach (var record in _temporalOwnership.ResolveAuthoritativeStructure())
                {
                    if (record.ObjectId == objectId)
                        return record.Value != null;
                }
            }
            return _all.V.ContainsKey(objectId);
        }

        public bool TryTakeAuthoritativeRO(long objectId, out GameRuntimeObject value)
        {
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            var ownership = _temporalOwnership;
            if (ownership?.HasAuthoritativeStructureRequirements == true)
            {
                foreach (var record in ownership.ResolveAuthoritativeStructure())
                {
                    if (record.ObjectId != objectId)
                        continue;
                    value = record.Value;
                    return value != null;
                }
            }
            if (!_all.V.TryGetValue(objectId, out value))
                return false;
            if (ownership?.HasAuthoritativeSource(objectId) == true)
                value = ProjectAuthoritativeValues(value, ownership, ownership.CaptureAuthoritativeComponentSource());
            return true;
        }

        public GameRuntimeObject TakeAuthoritativeReadObject(GameRuntimeObject current)
        {
            if (current == null)
                throw new ArgumentNullException(nameof(current));
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            return TryTakeAuthoritativeRO(current.InstanceId, out var value) ? value : null;
        }

        public T TakeAuthoritativeRO<T>(long objectId) where T : GameRuntimeComponent
        {
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            return TryTakeAuthoritativeRO(objectId, out var value) ? value.TakeRO<T>() : null;
        }

        private GameRuntimeObject ProjectAuthoritativeValues(GameRuntimeObject current, RuntimeStoreTemporalOwnership ownership, Func<long, uint, GameRuntimeComponent, GameRuntimeComponent> resolveComponent)
        {
            if (ownership == null || !ownership.HasAuthoritativeSource(current.InstanceId))
                return current;
            var components = new Dictionary<uint, GameRuntimeComponent>();
            foreach (var component in current.Components)
            {
                if (component == null || !current.TryGetComponentTypeId(component.GetType(), out var typeId))
                    throw new InvalidOperationException($"Store '{Id}' object {current.InstanceId} has an invalid runtime component.");
                components.Add(typeId, component);
            }
            foreach (var typeId in ownership.GetAuthoritativeComponentTypeIds(current.InstanceId))
            {
                components.TryGetValue(typeId, out var component);
                var confirmed = resolveComponent(current.InstanceId, typeId, component);
                if (confirmed == null)
                    components.Remove(typeId);
                else
                    components[typeId] = confirmed;
            }
            return current.CreateReadProjection(components);
        }
    }
}
