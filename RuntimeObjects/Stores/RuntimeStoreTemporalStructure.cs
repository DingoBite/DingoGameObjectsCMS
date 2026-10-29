using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using Unity.Entities;
using UnityEngine;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    public readonly struct RuntimeStoreTemporalObject
    {
        public readonly long ObjectId;
        public readonly GameRuntimeObject Object;
        public readonly long ParentId;
        public readonly int SiblingIndex;
        public readonly bool IsRoot;

        public RuntimeStoreTemporalObject(long objectId, GameRuntimeObject value, long parentId = RuntimeStoreStructureChange.NO_PARENT_ID, int siblingIndex = RuntimeStoreStructureChange.NO_INDEX, bool isRoot = true)
        {
            ObjectId = objectId;
            Object = value;
            ParentId = parentId;
            SiblingIndex = siblingIndex;
            IsRoot = isRoot;
        }

        public RuntimeStoreTemporalObject(GameRuntimeObject value, long parentId = RuntimeStoreStructureChange.NO_PARENT_ID, int siblingIndex = RuntimeStoreStructureChange.NO_INDEX, bool isRoot = true) : this(value.InstanceId, value, parentId, siblingIndex, isRoot) { }
    }

    public readonly struct RuntimeStoreTemporalComponent
    {
        public readonly long ObjectId;
        public readonly uint TypeId;
        public readonly GameRuntimeComponent Value;

        public RuntimeStoreTemporalComponent(long objectId, uint typeId, GameRuntimeComponent value)
        {
            ObjectId = objectId;
            TypeId = typeId;
            Value = value;
        }
    }

    /// <summary>Prepared index images only. No component lifecycle method is invoked by installation or undo.</summary>
    public class RuntimeStoreTemporalComponentSet
    {
        public readonly GameRuntimeObject Target;
        public readonly List<GameRuntimeComponent> BeforeComponents;
        public readonly Dictionary<Type, GameRuntimeComponent> BeforeByType;
        public readonly Dictionary<uint, GameRuntimeComponent> BeforeById;
        public readonly Dictionary<uint, GameRuntimeComponent> BeforeSnapshot;
        public readonly List<GameRuntimeComponent> AfterComponents;
        public readonly Dictionary<Type, GameRuntimeComponent> AfterByType;
        public readonly Dictionary<uint, GameRuntimeComponent> AfterById;
        public readonly uint[] ChangedTypes;

        public RuntimeStoreTemporalComponentSet(GameRuntimeObject target, List<GameRuntimeComponent> beforeComponents, Dictionary<Type, GameRuntimeComponent> beforeByType, Dictionary<uint, GameRuntimeComponent> beforeById, IReadOnlyDictionary<uint, GameRuntimeComponent> replacements)
        {
            Target = target;
            BeforeComponents = beforeComponents;
            BeforeByType = beforeByType;
            BeforeById = beforeById;
            BeforeSnapshot = new Dictionary<uint, GameRuntimeComponent>(beforeById);
            AfterComponents = new List<GameRuntimeComponent>(beforeComponents);
            AfterById = new Dictionary<uint, GameRuntimeComponent>(beforeById);
            var changed = new List<uint>();
            foreach (var pair in replacements)
            {
                BeforeById.TryGetValue(pair.Key, out var previous);
                if (ReferenceEquals(previous, pair.Value))
                    continue;
                if (previous != null && pair.Value != null && previous.GetType() != pair.Value.GetType())
                    throw new InvalidOperationException("A temporal component slot cannot change its schema type.");
                changed.Add(pair.Key);
                var index = previous == null ? -1 : AfterComponents.IndexOf(previous);
                if (pair.Value == null)
                {
                    AfterById.Remove(pair.Key);
                    if (index >= 0)
                        AfterComponents.RemoveAt(index);
                }
                else
                {
                    AfterById[pair.Key] = pair.Value;
                    if (index >= 0)
                        AfterComponents[index] = pair.Value;
                    else
                        AfterComponents.Add(pair.Value);
                }
            }
            AfterByType = new Dictionary<Type, GameRuntimeComponent>();
            foreach (var component in AfterComponents)
            {
                if (!AfterByType.TryAdd(component.GetType(), component))
                    throw new InvalidOperationException("A temporal object composition contains a duplicate component type.");
            }
            ChangedTypes = changed.ToArray();
        }
    }

    public class RuntimeStoreTemporalChildren
    {
        public readonly long ParentId;
        public readonly GameRuntimeObject Parent;
        public readonly long[] Before;
        public readonly List<long> BeforeList;
        public readonly ReadOnlyCollection<long> BeforeView;
        public readonly List<long> AfterList;
        public readonly ReadOnlyCollection<long> AfterView;

        public RuntimeStoreTemporalChildren(long parentId, GameRuntimeObject parent, List<long> before, List<long> after)
        {
            ParentId = parentId;
            Parent = parent;
            Before = before?.ToArray() ?? Array.Empty<long>();
            BeforeList = before;
            BeforeView = before?.AsReadOnly();
            AfterList = after.Count == 0 ? null : after;
            AfterView = AfterList?.AsReadOnly();
        }
    }

    /// <summary>One operation's retained live targets and preallocated structural index edits. The lifecycle owner retires detached instances.</summary>
    public class RuntimeStoreTemporalStructure : IDisposable
    {
        private RuntimeStore _store;
        private bool _attempted;
        private bool _undone;
        public readonly object Owner;
        public readonly RuntimeStoreTemporalOwnership Ownership;
        public readonly uint Epoch;
        public readonly uint Generation;
        public readonly RuntimeStoreTemporalObject[] Before;
        public readonly RuntimeStoreTemporalObject[] After;
        public readonly Hash128[] BeforeGuids;
        public readonly Hash128[] AfterGuids;
        public readonly Entity[] BeforeEntities;
        public readonly Entity[] AfterEntities;
        public readonly RuntimeStoreTemporalChildren[] Children;
        public readonly RuntimeStoreTemporalComponentSet[] ComponentSets;
        public readonly GameRuntimeObject[] DetachedObjects;
        public readonly GameRuntimeComponent[] DetachedComponents;
        public readonly RuntimeStoreStructureChange[] StructureChanges;
        public readonly ObjectStructDirty[] ComponentStructureChanges;
        public readonly long EstimatedBytes;
        public RuntimeStore Store => _store;
        public bool IsCurrent => _store != null && _store.IsTemporalStructureCurrent(this, _attempted && !_undone);
        public bool IsApplied => _attempted && !_undone;

        public RuntimeStoreTemporalStructure(RuntimeStore store, object owner, RuntimeStoreTemporalObject[] before, RuntimeStoreTemporalObject[] after, Hash128[] beforeGuids, Hash128[] afterGuids, Entity[] beforeEntities, Entity[] afterEntities, RuntimeStoreTemporalChildren[] children, RuntimeStoreTemporalComponentSet[] components, GameRuntimeObject[] detachedObjects, GameRuntimeComponent[] detachedComponents)
        {
            _store = store;
            Owner = owner;
            Ownership = store.TemporalOwnership;
            Epoch = store.Epoch;
            Generation = store.StoreGeneration;
            Before = before;
            After = after;
            BeforeGuids = beforeGuids;
            AfterGuids = afterGuids;
            BeforeEntities = beforeEntities;
            AfterEntities = afterEntities;
            Children = children;
            ComponentSets = components;
            DetachedObjects = detachedObjects;
            DetachedComponents = detachedComponents;
            EstimatedBytes = store.EstimateTemporalStructureBytes(after, Array.Empty<RuntimeStoreTemporalComponent>()) + components.Length * 512L;
            foreach (var prepared in components)
            {
                EstimatedBytes = checked(EstimatedBytes + prepared.BeforeSnapshot.Count * 256L);
            }
            var structureChanges = new List<RuntimeStoreStructureChange>();
            uint order = 0;
            for (var i = 0; i < after.Length; i++)
            {
                var previous = before[i];
                var next = after[i];
                if (previous.Object != null && !ReferenceEquals(previous.Object, next.Object))
                    structureChanges.Add(RuntimeStoreStructureChange.Remove(previous.ObjectId, beforeGuids[i], previous.ParentId, previous.SiblingIndex, RemoveMode.NodeOnly_DetachChildrenToRoot, ++order));
                if (next.Object != null && !ReferenceEquals(previous.Object, next.Object))
                    structureChanges.Add(RuntimeStoreStructureChange.Spawn(next.ObjectId, afterGuids[i], next.ParentId, next.SiblingIndex, ++order));
                else if (next.Object != null && (previous.ParentId != next.ParentId || previous.IsRoot != next.IsRoot))
                    structureChanges.Add(RuntimeStoreStructureChange.Reparent(next.ObjectId, afterGuids[i], previous.ParentId, previous.SiblingIndex, next.ParentId, next.SiblingIndex, ++order));
                else if (next.Object != null && previous.SiblingIndex != next.SiblingIndex)
                    structureChanges.Add(RuntimeStoreStructureChange.Move(next.ObjectId, afterGuids[i], next.ParentId, previous.SiblingIndex, next.SiblingIndex, ++order));
            }
            StructureChanges = structureChanges.ToArray();
            var componentChanges = new List<ObjectStructDirty>();
            foreach (var prepared in components)
            {
                foreach (var type in prepared.ChangedTypes)
                {
                    var wasPresent = prepared.BeforeSnapshot.ContainsKey(type);
                    var isPresent = prepared.AfterById.ContainsKey(type);
                    if (wasPresent != isPresent)
                        componentChanges.Add(new ObjectStructDirty(prepared.Target.InstanceId, new ComponentStructDirty(type, isPresent ? CompStructOpKind.Add : CompStructOpKind.Remove)));
                }
            }
            ComponentStructureChanges = componentChanges.ToArray();
        }

        public void Apply()
        {
            if (_store == null || _attempted || !IsCurrent)
                throw new InvalidOperationException("A temporal structural plan requires its exact prepared targets and can apply once.");
            _store.RequireTemporalStructureOwner(this);
            _attempted = true;
            _store.InstallTemporalStructure(this, false);
        }

        public void Undo()
        {
            if (_store == null)
                throw new InvalidOperationException("A temporal structural plan can undo one attempted installation.");
            if (!_attempted || _undone)
                return;
            _store.RequireTemporalStructureOwner(this);
            if (!IsCurrent)
                throw new InvalidOperationException("Temporal structural undo lost its exact installed index images.");
            _store.InstallTemporalStructure(this, true);
            _undone = true;
        }

        public void Dispose() => _store = null;
    }

    public partial class RuntimeStore
    {
        public long EstimateTemporalStructureBytes(RuntimeStoreTemporalObject[] objects, RuntimeStoreTemporalComponent[] components)
        {
            var bytes = checked(1024L + (objects?.Length ?? 0) * 1024L + (components?.Length ?? 0) * 512L);
            if (objects != null)
            {
                foreach (var row in objects)
                {
                    if (_childrenByParent.TryGetValue(row.ObjectId, out var children))
                        bytes = checked(bytes + children.Count * 64L);
                    if (_parentByChild.TryGetValue(row.ObjectId, out var parent) && _childrenByParent.TryGetValue(parent, out children))
                        bytes = checked(bytes + children.Count * 64L);
                    if (row.ParentId >= 0 && _childrenByParent.TryGetValue(row.ParentId, out children))
                        bytes = checked(bytes + children.Count * 64L);
                }
            }
            if (components != null)
            {
                foreach (var component in components)
                {
                    if (_all.V.TryGetValue(component.ObjectId, out var value))
                        bytes = checked(bytes + value.Components.Count * 256L);
                }
            }
            return bytes;
        }

        public RuntimeStoreTemporalStructure PrepareTemporalStructure(object owner, RuntimeStoreTemporalObject[] objects, RuntimeStoreTemporalComponent[] components)
        {
            if (Retired || owner == null || !TemporalOwnership.CanBeginPublication(owner))
                throw new InvalidOperationException("Temporal structural preparation requires a current idle owner.");
            objects ??= Array.Empty<RuntimeStoreTemporalObject>();
            components ??= Array.Empty<RuntimeStoreTemporalComponent>();
            var after = (RuntimeStoreTemporalObject[])objects.Clone();
            Array.Sort(after, (left, right) => left.ObjectId.CompareTo(right.ObjectId));
            var before = new RuntimeStoreTemporalObject[after.Length];
            var beforeGuids = new Hash128[after.Length];
            var afterGuids = new Hash128[after.Length];
            var beforeEntities = new Entity[after.Length];
            var afterEntities = new Entity[after.Length];
            var desired = new Dictionary<long, RuntimeStoreTemporalObject>();
            var parents = new HashSet<long>();
            var detachedObjects = new List<GameRuntimeObject>();
            for (var i = 0; i < after.Length; i++)
            {
                var row = after[i];
                if (row.ObjectId < 0 || row.ObjectId == long.MaxValue || !TemporalOwnership.IsStructureOwner(owner, row.ObjectId) || !desired.TryAdd(row.ObjectId, row))
                    throw new InvalidOperationException("Temporal structure requires unique exact whole-object claims.");
                _all.V.TryGetValue(row.ObjectId, out var current);
                TakeStructurePosition(row.ObjectId, out var oldParent, out var oldIndex);
                before[i] = new RuntimeStoreTemporalObject(row.ObjectId, current, oldParent, oldIndex, _parents.V.ContainsKey(row.ObjectId));
                beforeGuids[i] = current?.GUID ?? default;
                beforeEntities[i] = _entityById.GetValueOrDefault(row.ObjectId);
                if (current != null)
                {
                    ValidateTemporalClosedObject(owner, current, new HashSet<long>());
                    if (current.ComponentsChanges.Count != 0 || current.StructureChanges.Count != 0)
                        throw new InvalidOperationException("Temporal whole-object preparation requires its ordinary dirty records to be published first.");
                }
                if (current != null && !ReferenceEquals(current, row.Object))
                    detachedObjects.Add(current);
                if (oldParent >= 0)
                    parents.Add(oldParent);
                if (row.ParentId >= 0)
                    parents.Add(row.ParentId);
                parents.Add(row.ObjectId);
                if (row.Object == null)
                    continue;
                if (row.Object.InstanceId != row.ObjectId || !row.Object.GUID.isValid || row.ObjectId == STORE_ROOT_OBJECT_ID && row.ParentId >= 0 || row.ParentId >= 0 && row.IsRoot)
                    throw new InvalidOperationException("Temporal object identity or publication position is invalid.");
                EnsureExactGameAssetOrigin(row.Object, "prepare temporal structure for");
                foreach (var component in row.Object.Components)
                {
                    if (!row.Object.TryGetComponentTypeId(component.GetType(), out var typeId) || !TemporalOwnership.IsComponentOwner(owner, row.ObjectId, typeId))
                        throw new InvalidOperationException("Whole-object temporal composition must enroll every schema component.");
                }
                afterGuids[i] = row.Object.GUID;
                afterEntities[i] = row.Object.HasEntityProjection ? row.Object.TakeTemporalEntity() : Entity.Null;
                if (row.Object.HasEntityProjection && afterEntities[i] == Entity.Null)
                    throw new InvalidOperationException("A prepared temporal projection has lost its entity link.");
            }
            foreach (var row in after)
            {
                if (row.Object == null)
                    continue;
                var visited = new HashSet<long> { row.ObjectId };
                var parent = row.ParentId;
                while (parent >= 0)
                {
                    if (!visited.Add(parent))
                        throw new InvalidOperationException("Temporal hierarchy contains a cycle.");
                    if (desired.TryGetValue(parent, out var parentRow))
                    {
                        if (parentRow.Object == null)
                            throw new InvalidOperationException("Temporal hierarchy references an absent parent.");
                        parent = parentRow.ParentId;
                    }
                    else
                    {
                        if (!_all.V.ContainsKey(parent))
                            throw new InvalidOperationException("Temporal hierarchy references a missing parent.");
                        parent = _parentByChild.GetValueOrDefault(parent, RuntimeStoreStructureChange.NO_PARENT_ID);
                    }
                }
            }
            var children = new List<RuntimeStoreTemporalChildren>();
            foreach (var parent in parents)
            {
                _childrenByParent.TryGetValue(parent, out var oldChildren);
                var next = oldChildren == null ? new List<long>() : new List<long>(oldChildren);
                next.RemoveAll(desired.ContainsKey);
                var insertions = new List<RuntimeStoreTemporalObject>();
                foreach (var row in after)
                {
                    if (row.Object != null && row.ParentId == parent)
                        insertions.Add(row);
                }
                insertions.Sort((left, right) => left.SiblingIndex.CompareTo(right.SiblingIndex));
                foreach (var row in insertions)
                {
                    if (row.SiblingIndex < 0 || row.SiblingIndex > next.Count)
                        throw new InvalidOperationException("Temporal sibling position is outside its prepared parent.");
                    next.Insert(row.SiblingIndex, row.ObjectId);
                }
                if (desired.TryGetValue(parent, out var parentRow) && parentRow.Object == null && next.Count != 0)
                    throw new InvalidOperationException("Removing a temporal parent requires explicit transitions for its retained children.");
                children.Add(new RuntimeStoreTemporalChildren(parent, _all.V.GetValueOrDefault(parent), oldChildren, next));
            }
            var guids = new HashSet<Hash128>();
            var entities = new HashSet<Entity>();
            for (var i = 0; i < after.Length; i++)
            {
                if (after[i].Object == null)
                    continue;
                if (!guids.Add(afterGuids[i]) || _idByGuid.TryGetValue(afterGuids[i], out var occupied) && !desired.ContainsKey(occupied))
                    throw new InvalidOperationException("Temporal object GUID is already occupied.");
                if (afterEntities[i] != Entity.Null && (!entities.Add(afterEntities[i]) || _idByEntity.TryGetValue(afterEntities[i], out occupied) && !desired.ContainsKey(occupied)))
                    throw new InvalidOperationException("Temporal object entity is already occupied.");
            }
            var grouped = new Dictionary<long, Dictionary<uint, GameRuntimeComponent>>();
            foreach (var component in components)
            {
                if (!TemporalOwnership.IsPresenceOwner(owner, component.ObjectId, component.TypeId) && !TemporalOwnership.IsStructureOwner(owner, component.ObjectId))
                    throw new InvalidOperationException("Temporal component presence requires its exact lifecycle claim.");
                if (!grouped.TryGetValue(component.ObjectId, out var values))
                {
                    values = new Dictionary<uint, GameRuntimeComponent>();
                    grouped.Add(component.ObjectId, values);
                }
                if (!values.TryAdd(component.TypeId, component.Value))
                    throw new InvalidOperationException("Temporal component transitions contain a duplicate slot.");
            }
            var sets = new List<RuntimeStoreTemporalComponentSet>();
            var detachedComponents = new List<GameRuntimeComponent>();
            foreach (var group in grouped)
            {
                if (!_all.V.TryGetValue(group.Key, out var target) || desired.TryGetValue(group.Key, out var row) && !ReferenceEquals(target, row.Object))
                    throw new InvalidOperationException("Mixed temporal component transitions require an unchanged live object.");
                foreach (var type in group.Value.Keys)
                {
                    if (target.ComponentsChanges.ContainsKey(type) || target.StructureChanges.ContainsKey(type))
                        throw new InvalidOperationException("Temporal component preparation requires its ordinary dirty records to be published first.");
                }
                var prepared = target.PrepareTemporalComponents(group.Value);
                foreach (var type in prepared.ChangedTypes)
                {
                    if (prepared.BeforeSnapshot.TryGetValue(type, out var previous))
                        detachedComponents.Add(previous);
                }
                sets.Add(prepared);
            }
            _all.V.EnsureCapacity(_all.V.Count + after.Length);
            _parents.V.EnsureCapacity(_parents.V.Count + after.Length);
            _idByGuid.EnsureCapacity(_idByGuid.Count + after.Length);
            _entityById.EnsureCapacity(_entityById.Count + after.Length);
            _idByEntity.EnsureCapacity(_idByEntity.Count + after.Length);
            _parentByChild.EnsureCapacity(_parentByChild.Count + after.Length);
            _childrenByParent.EnsureCapacity(_childrenByParent.Count + children.Count);
            _childrenViewsByParent.EnsureCapacity(_childrenViewsByParent.Count + children.Count);
            return new RuntimeStoreTemporalStructure(this, owner, before, after, beforeGuids, afterGuids, beforeEntities, afterEntities, children.ToArray(), sets.ToArray(), detachedObjects.ToArray(), detachedComponents.ToArray());
        }

        private void ValidateTemporalClosedObject(object owner, GameRuntimeObject value, HashSet<long> visited)
        {
            if (!visited.Add(value.InstanceId) || !TemporalOwnership.IsStructureOwner(owner, value.InstanceId))
                throw new InvalidOperationException("Temporal structural ownership must include the exact descendant closure.");
            foreach (var component in value.Components)
            {
                if (!value.TryGetComponentTypeId(component.GetType(), out var typeId) || !TemporalOwnership.IsComponentOwner(owner, value.InstanceId, typeId))
                    throw new InvalidOperationException("Whole-object temporal ownership must enroll every schema component.");
            }
            if (!_childrenByParent.TryGetValue(value.InstanceId, out var children))
                return;
            foreach (var child in children)
            {
                ValidateTemporalClosedObject(owner, _all.V[child], visited);
            }
        }

        public bool IsTemporalStructureCurrent(RuntimeStoreTemporalStructure plan, bool after)
        {
            if (Retired || plan.Ownership.Retired || !ReferenceEquals(_temporalOwnership, plan.Ownership) || Epoch != plan.Epoch || StoreGeneration != plan.Generation)
                return false;
            var rows = after ? plan.After : plan.Before;
            var guids = after ? plan.AfterGuids : plan.BeforeGuids;
            var entities = after ? plan.AfterEntities : plan.BeforeEntities;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                _all.V.TryGetValue(row.ObjectId, out var current);
                if (!ReferenceEquals(current, row.Object) || !plan.Ownership.IsStructureOwner(plan.Owner, row.ObjectId))
                    return false;
                if (current == null)
                    continue;
                TakeStructurePosition(row.ObjectId, out var parent, out var index);
                if (current.GUID != guids[i] || parent != row.ParentId || index != row.SiblingIndex || _parents.V.ContainsKey(row.ObjectId) != row.IsRoot || _entityById.GetValueOrDefault(row.ObjectId) != entities[i])
                    return false;
            }
            if (!after)
            {
                for (var i = 0; i < plan.After.Length; i++)
                {
                    if (plan.After[i].Object == null)
                        continue;
                    if (_idByGuid.TryGetValue(plan.AfterGuids[i], out var occupied) && !ContainsTemporalObject(plan.After, occupied))
                        return false;
                    if (plan.AfterEntities[i] != Entity.Null && _idByEntity.TryGetValue(plan.AfterEntities[i], out occupied) && !ContainsTemporalObject(plan.After, occupied))
                        return false;
                }
            }
            foreach (var children in plan.Children)
            {
                var parentOwned = false;
                foreach (var row in rows)
                {
                    if (row.ObjectId == children.ParentId)
                        parentOwned = true;
                }
                if (!parentOwned && !ReferenceEquals(_all.V.GetValueOrDefault(children.ParentId), children.Parent))
                    return false;
                _childrenByParent.TryGetValue(children.ParentId, out var current);
                var expected = after ? children.AfterList : children.BeforeList;
                var expectedCount = after ? expected?.Count ?? 0 : children.Before.Length;
                if ((current?.Count ?? 0) != expectedCount)
                    return false;
                for (var i = 0; i < (current?.Count ?? 0); i++)
                {
                    var id = after ? expected[i] : children.Before[i];
                    if (current[i] != id)
                        return false;
                }
            }
            foreach (var components in plan.ComponentSets)
            {
                if (!_all.V.TryGetValue(components.Target.InstanceId, out var current) || !ReferenceEquals(current, components.Target) || !current.MatchesTemporalComponents(components, after))
                    return false;
                foreach (var type in components.ChangedTypes)
                {
                    if (!plan.Ownership.IsPresenceOwner(plan.Owner, current.InstanceId, type) && !plan.Ownership.IsStructureOwner(plan.Owner, current.InstanceId))
                        return false;
                }
            }
            return true;
        }

        private static bool ContainsTemporalObject(RuntimeStoreTemporalObject[] rows, long objectId)
        {
            foreach (var row in rows)
            {
                if (row.ObjectId == objectId)
                    return true;
            }
            return false;
        }

        public void RequireTemporalStructureOwner(RuntimeStoreTemporalStructure plan)
        {
            if (Retired || !ReferenceEquals(_temporalOwnership, plan.Ownership) || Epoch != plan.Epoch || StoreGeneration != plan.Generation || !plan.Ownership.IsPublishing(plan.Owner))
                throw new InvalidOperationException("Temporal structural installation lost its exact closed Store owner.");
        }

        public void InstallTemporalStructure(RuntimeStoreTemporalStructure plan, bool undo)
        {
            RequireTemporalStructureOwner(plan);
            plan.Ownership.InvalidateValidation();
            var rows = undo ? plan.Before : plan.After;
            var removedGuids = undo ? plan.AfterGuids : plan.BeforeGuids;
            var guids = undo ? plan.BeforeGuids : plan.AfterGuids;
            var removedEntities = undo ? plan.AfterEntities : plan.BeforeEntities;
            var entities = undo ? plan.BeforeEntities : plan.AfterEntities;
            for (var i = 0; i < rows.Length; i++)
            {
                if (removedGuids[i].isValid)
                    _idByGuid.Remove(removedGuids[i]);
                if (removedEntities[i] != Entity.Null)
                    _idByEntity.Remove(removedEntities[i]);
                _entityById.Remove(rows[i].ObjectId);
                _parentByChild.Remove(rows[i].ObjectId);
                _parents.V.Remove(rows[i].ObjectId);
            }
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (row.Object == null)
                    _all.V.Remove(row.ObjectId);
                else
                {
                    row.Object.StoreId = Id;
                    row.Object.Realm = Realm;
                    row.Object.LinkRuntimeContext(this, _world);
                    _all.V[row.ObjectId] = row.Object;
                    _idByGuid[guids[i]] = row.ObjectId;
                    if (row.IsRoot)
                        _parents.V[row.ObjectId] = row.Object;
                    if (row.ParentId >= 0)
                        _parentByChild[row.ObjectId] = row.ParentId;
                    if (entities[i] != Entity.Null)
                    {
                        _entityById[row.ObjectId] = entities[i];
                        _idByEntity[entities[i]] = row.ObjectId;
                    }
                    if (_lastId <= row.ObjectId)
                        _lastId = checked(row.ObjectId + 1);
                }
            }
            foreach (var children in plan.Children)
            {
                var list = undo ? children.BeforeList : children.AfterList;
                var view = undo ? children.BeforeView : children.AfterView;
                if (list == null)
                {
                    _childrenByParent.Remove(children.ParentId);
                    _childrenViewsByParent.Remove(children.ParentId);
                }
                else
                {
                    _childrenByParent[children.ParentId] = list;
                    _childrenViewsByParent[children.ParentId] = view;
                }
            }
            foreach (var components in plan.ComponentSets)
            {
                components.Target.InstallTemporalComponents(plan.Owner, components, undo);
            }
        }
    }
}
