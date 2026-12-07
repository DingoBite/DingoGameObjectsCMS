using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.Sessions;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    public enum RuntimeStoreWriteResult : byte { Success, Busy, Retired, MissingObject, MissingComponent }

    public class RuntimeStoreWriteBusyException : InvalidOperationException
    {
        public RuntimeStoreWriteBusyException(string message) : base(message) { }
    }

    /// <summary>One-use structural SDK scope. It prevents publication from entering a still-running lifecycle callback.</summary>
    public class RuntimeStoreStructuralMutation : IDisposable
    {
        private RuntimeStore _store;

        public RuntimeStoreStructuralMutation(RuntimeStore store) => _store = store;

        public void Dispose()
        {
            var store = _store;
            _store = null;
            store?.EndStructuralMutation();
        }
    }

    public partial class RuntimeStore
    {
        private int _structuralMutationDepth;
        private bool _writesClosedForRetirement;

        private bool RetirementBlocksWrites => Retired || _writesClosedForRetirement || Context is { IsDisposed: true } or { IsWorldClosing: true };

        internal void CloseWritesForRetirement() => _writesClosedForRetirement = true;

        public bool IsStructuralMutationInProgress => _structuralMutationDepth != 0;
        public bool CanCloseTemporalWrites => !_flushInProgress && !_netApplyScopeActive && _structuralMutationDepth == 0;

        public RuntimeStoreStructuralMutation BeginStructuralMutation()
        {
            RequireLiveStore();
            var scope = new RuntimeStoreStructuralMutation(this);
            _structuralMutationDepth = checked(_structuralMutationDepth + 1);
            _temporalOwnership?.InvalidateValidation();
            return scope;
        }

        public void EndStructuralMutation()
        {
            if (_structuralMutationDepth <= 0)
                throw new InvalidOperationException("No structural mutation scope is active.");
            _structuralMutationDepth--;
            _temporalOwnership?.InvalidateValidation();
        }

        /// <summary>Explicit synchronous admission; it neither mutates values nor accepts work into a queue.</summary>
        public RuntimeStoreWriteResult TryAdmitWrite(long objectId, uint componentTypeId)
        {
            if (RetirementBlocksWrites)
                return RuntimeStoreWriteResult.Retired;
            var admission = _temporalOwnership?.CheckWrite(objectId, componentTypeId) ?? RuntimeStoreWriteResult.Success;
            if (admission != RuntimeStoreWriteResult.Success)
                return admission;
            if (!_all.V.TryGetValue(objectId, out var value))
                return RuntimeStoreWriteResult.MissingObject;
            if (!value.TryGetById(componentTypeId, out _))
                return RuntimeStoreWriteResult.MissingComponent;
            return RuntimeStoreWriteResult.Success;
        }

        public RuntimeStoreWriteResult TryTakeComponentRW<T>(long objectId, out T component) where T : GameRuntimeComponent
        {
            component = null;
            if (RetirementBlocksWrites)
                return RuntimeStoreWriteResult.Retired;
            if (!_all.V.TryGetValue(objectId, out var value))
                return RuntimeStoreWriteResult.MissingObject;
            if (value.TakeRO<T>() == null)
                return RuntimeStoreWriteResult.MissingComponent;
            if (_temporalOwnership != null && value.TryGetComponentTypeId(typeof(T), out var componentTypeId))
            {
                var admission = _temporalOwnership.CheckWrite(objectId, componentTypeId);
                if (admission != RuntimeStoreWriteResult.Success)
                    return admission;
            }
            component = value.TakeRW<T>();
            MarkTouchedUpToRoot(objectId);
            return RuntimeStoreWriteResult.Success;
        }

        public void RequireObjectWrite(long objectId)
        {
            RequireLiveStore();
            if (_temporalOwnership?.CheckWrite(objectId, null) == RuntimeStoreWriteResult.Busy)
                throw new RuntimeStoreWriteBusyException($"Store '{Id}' object {objectId} is publishing a temporal cohort.");
        }

        public void RequireTemporalStructureWrite(long objectId, uint? componentTypeId = null)
        {
            RequireLiveStore();
            if (_temporalOwnership?.CheckStructureWrite(objectId, componentTypeId) == RuntimeStoreWriteResult.Busy)
                throw new RuntimeStoreWriteBusyException($"Store '{Id}' object {objectId} has temporal lifecycle ownership.");
        }

        public void RequireComponentWrite(long objectId, uint componentTypeId)
        {
            RequireLiveStore();
            if (_temporalOwnership?.CheckWrite(objectId, componentTypeId) == RuntimeStoreWriteResult.Busy)
                throw new RuntimeStoreWriteBusyException($"Store '{Id}' component {objectId}/{componentTypeId} is publishing a temporal cohort.");
        }

        public void RequireComponentWrite<T>(long objectId) where T : GameRuntimeComponent
        {
            RequireLiveStore();
            if (_temporalOwnership != null && _all.V.TryGetValue(objectId, out var value) && value.TryGetComponentTypeId(typeof(T), out var componentTypeId))
                RequireComponentWrite(objectId, componentTypeId);
        }

        /// <summary>SDK component intent hook; ordinary stores do not allocate a temporal owner.</summary>
        public void RecordComponentWrite(long objectId, uint componentTypeId) => _temporalOwnership?.RecordWrite(objectId, componentTypeId);

        public void RecordComponentWrite<T>(long objectId) where T : GameRuntimeComponent
        {
            if (_temporalOwnership != null && _all.V.TryGetValue(objectId, out var value) && value.TryGetComponentTypeId(typeof(T), out var componentTypeId))
                RecordComponentWrite(objectId, componentTypeId);
        }

        private void RequireLiveStore()
        {
            if (Context is { IsDisposed: true } or { IsWorldClosing: true })
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));
            if (RetirementBlocksWrites)
                throw new InvalidOperationException($"Store '{Id}' is retired or being retired and cannot be written.");
            if (Registry.IsTransferringRestoreStore(this))
                throw new InvalidOperationException($"Store '{Id}' cannot be written while it is being transferred to a new life.");
        }

        private void RequireStoreWrite()
        {
            RequireLiveStore();
            if (_temporalOwnership?.HasClosedWrites == true)
                throw new RuntimeStoreWriteBusyException($"Store '{Id}' is publishing a temporal cohort.");
        }

        private void RequireSubtreeWrite(long rootId)
        {
            if (_temporalOwnership?.HasClosedWrites != true && _temporalOwnership?.HasStructuralClaims != true)
                return;
            var pending = new List<long> { rootId };
            var visited = new HashSet<long>();
            while (pending.Count != 0)
            {
                var index = pending.Count - 1;
                var current = pending[index];
                pending.RemoveAt(index);
                if (!visited.Add(current))
                    continue;
                RequireObjectWrite(current);
                RequireTemporalStructureWrite(current);
                if (!_childrenByParent.TryGetValue(current, out var children))
                    continue;
                foreach (var child in children)
                {
                    pending.Add(child);
                }
            }
        }

        private void RequireStructuralWrite(long objectId)
        {
            RequireSubtreeWrite(objectId);
            if (_parentByChild.TryGetValue(objectId, out var parentId))
                RequireSubtreeWrite(parentId);
        }
    }
}
