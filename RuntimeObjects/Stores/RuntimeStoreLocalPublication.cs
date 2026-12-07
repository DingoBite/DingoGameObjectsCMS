using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    /// <summary>A preallocated local-only notification. It never drains ordinary dirty queues or commits authority.</summary>
    public class RuntimeStoreLocalPublication : IDisposable
    {
        private RuntimeStore _store;
        private NativeArray<ObjectComponentDirty> _changes;
        private NativeArray<RuntimeStructureDirty> _structure;
        private NativeArray<ObjectStructDirty> _componentStructure;
        private bool _advanced;
        private bool _notified;
        private RuntimeStoreTemporalOwnership _ownership;
        private readonly uint _epoch;
        private readonly uint _generation;

        public int Count => (_changes.IsCreated ? _changes.Length : 0) + (_structure.IsCreated ? _structure.Length : 0) + (_componentStructure.IsCreated ? _componentStructure.Length : 0);
        public bool IsCurrent => _store != null && !_ownership.Retired && !_store.Retired && _store.Epoch == _epoch && _store.StoreGeneration == _generation;
        public bool CanAdvance => IsCurrent && !_advanced && (Count == 0 || _store.DirtyPublishVersion != ulong.MaxValue);

        public RuntimeStoreLocalPublication(RuntimeStore store, ObjectComponentDirty[] changes, RuntimeStoreStructureChange[] structureChanges = null, ObjectStructDirty[] componentStructureChanges = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _ownership = store.TemporalOwnership;
            _epoch = store.Epoch;
            _generation = store.StoreGeneration;
            if ((changes.Length != 0 || structureChanges?.Length > 0 || componentStructureChanges?.Length > 0) && store.DirtyPublishVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal local publication exhausted the dirty version range.");
            try
            {
                _changes = new NativeArray<ObjectComponentDirty>(changes, Allocator.Persistent);
                var structure = new RuntimeStructureDirty[structureChanges?.Length ?? 0];
                for (var i = 0; i < structure.Length; i++)
                {
                    structure[i] = structureChanges[i].ToRuntimeStructureDirty();
                }
                _structure = new NativeArray<RuntimeStructureDirty>(structure, Allocator.Persistent);
                _componentStructure = new NativeArray<ObjectStructDirty>(componentStructureChanges ?? Array.Empty<ObjectStructDirty>(), Allocator.Persistent);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Advance()
        {
            if (!CanAdvance || _store.IsPublishingDirty)
                throw new InvalidOperationException("A local publication can advance once.");
            _advanced = true;
            if (Count != 0)
                _store.AdvanceLocalPublication();
        }

        public void Notify()
        {
            if (_store == null || !_advanced || _notified || _store.IsPublishingDirty)
                throw new InvalidOperationException("A local publication must advance and notify once outside dirty dispatch.");
            _notified = true;
            if (!IsCurrent)
                return;
            if (Count != 0)
                _store.NotifyLocalPublication(_structure, _componentStructure, _changes);
        }

        public void Dispose()
        {
            _store = null;
            _ownership = null;
            if (_changes.IsCreated)
                _changes.Dispose();
            if (_structure.IsCreated)
                _structure.Dispose();
            if (_componentStructure.IsCreated)
                _componentStructure.Dispose();
        }
    }

    public partial class RuntimeStore
    {
        internal bool IsPublishingDirty => _flushInProgress || _publishingDirtyStreams || _publishingDirtyCompletion;
        /// <summary>SDK cohort owner calls this only after every selected value has been installed.</summary>
        public void AdvanceLocalPublication()
        {
            if (IsPublishingDirty)
                throw new InvalidOperationException("Cannot advance a local publication during dirty dispatch.");
            if (DirtyPublishVersion == ulong.MaxValue)
                throw new InvalidOperationException("Temporal local publication exhausted the dirty version range.");
            DirtyPublishVersion++;
        }

        public void NotifyLocalPublication(NativeArray<ObjectComponentDirty> changes)
        {
            NotifyLocalPublication(default, default, changes);
        }

        public void NotifyLocalPublication(NativeArray<RuntimeStructureDirty> structure, NativeArray<ObjectStructDirty> componentStructure, NativeArray<ObjectComponentDirty> changes)
        {
            if (IsPublishingDirty)
                throw new InvalidOperationException("Cannot notify a local publication during dirty dispatch.");
            var ownership = _temporalOwnership;
            var epoch = Epoch;
            var generation = StoreGeneration;
            var version = DirtyPublishVersion;
            var collectionSequence = ++_collectionSequence;
            var kinds = RuntimeStoreDirtyKinds.Presentation;
            _publishingDirtyStreams = true;
            try
            {
                if (structure.IsCreated && structure.Length != 0)
                {
                    kinds |= RuntimeStoreDirtyKinds.Structure;
                    try
                    {
                        _all.V = _all.V;
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                    }
                    if (!IsLocalPublicationCurrent(ownership, epoch, generation))
                        return;
                    try
                    {
                        _parents.V = _parents.V;
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                    }
                    if (!IsLocalPublicationCurrent(ownership, epoch, generation))
                        return;
                    _structureChangesDispatcher.Invoke(structure);
                    if (!IsLocalPublicationCurrent(ownership, epoch, generation))
                        return;
                }
                if (componentStructure.IsCreated && componentStructure.Length != 0)
                {
                    kinds |= RuntimeStoreDirtyKinds.ComponentStructure;
                    _componentStructureChangesDispatcher.Invoke(componentStructure);
                    if (!IsLocalPublicationCurrent(ownership, epoch, generation))
                        return;
                }
                if (changes.IsCreated && changes.Length != 0)
                {
                    kinds |= RuntimeStoreDirtyKinds.ComponentData;
                    _componentChangesDispatcher.Invoke(changes);
                }
                if (!IsLocalPublicationCurrent(ownership, epoch, generation))
                    return;
            }
            finally
            {
                _publishingDirtyStreams = false;
            }
            NotifyDirtyPublishCompleted(new RuntimeStoreDirtyPublish(generation, version, kinds, isLocalPublication: true), collectionSequence, structure, componentStructure, changes);
        }

        private bool IsLocalPublicationCurrent(RuntimeStoreTemporalOwnership ownership, uint epoch, uint generation) => !Retired && ReferenceEquals(_temporalOwnership, ownership) && ownership?.Retired != true && Epoch == epoch && StoreGeneration == generation;
    }
}
