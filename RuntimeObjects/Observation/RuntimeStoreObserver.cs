using System;
using System.Threading;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.RuntimeObjects.Observation
{
    public class RuntimeStoreObserver : IDisposable
    {
        private readonly RuntimeStoreObservationPlan _plan;
        private RuntimeStoreObservationSelection _selection;
        private RuntimeStoreObservationSelection _collectBuffer;
        private readonly Action<RuntimeStoreObservationSelection> _collect;
        private readonly Func<RuntimeStore, bool> _ownsSource;
        private readonly Action _changed;
        private RuntimeStore _store;
        private RuntimeSessionLife _life;
        private uint _generation;
        private uint _epoch;
        private ulong _incarnation;
        private ulong _lastCompleted;
        private bool _pending;
        private bool _disposed;
        private CancellationTokenRegistration _lifeRegistration;
        private Action<RuntimeStore> _retiring;
        private Action<NativeArray<RuntimeStructureDirty>> _structure;
        private Action<NativeArray<ObjectStructDirty>> _componentStructure;
        private Action<NativeArray<ObjectComponentDirty>> _components;
        private Action<RuntimeStoreDirtyPublish> _published;

        public bool HasSource => IsCurrent(_store, _incarnation);

        public RuntimeStoreObserver(RuntimeStoreObservationPlan plan, Action<RuntimeStoreObservationSelection> collect, Func<RuntimeStore, bool> ownsSource, Action changed)
        {
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            _selection = new RuntimeStoreObservationSelection(plan);
            _collect = collect ?? throw new ArgumentNullException(nameof(collect));
            _ownsSource = ownsSource ?? throw new ArgumentNullException(nameof(ownsSource));
            _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        }

        public void Bind(RuntimeStore store, RuntimeSessionLife life)
        {
            if (_disposed || (ReferenceEquals(store, _store) && ReferenceEquals(life, _life) && HasSource))
                return;

            Detach();
            if (store == null || store.Retired || life?.IsCurrent != true || !ReferenceEquals(store.Context, life.Context) || !_ownsSource(store))
                return;

            _store = store;
            _life = life;
            _generation = store.StoreGeneration;
            _epoch = store.Epoch;
            _lastCompleted = store.DirtyPublishVersion;
            var incarnation = _incarnation;
            try
            {
                if (!RefreshSelection(store, incarnation))
                {
                    if (incarnation == _incarnation)
                        Detach();
                    return;
                }

                _structure = changes =>
                {
                    if (!_pending && IsCurrent(store, incarnation))
                        MatchStructure(changes);
                };
                _componentStructure = changes =>
                {
                    if (!_pending && IsCurrent(store, incarnation))
                        MatchComponentStructure(changes);
                };
                _components = changes =>
                {
                    if (!_pending && IsCurrent(store, incarnation))
                        MatchComponents(changes);
                };
                _published = publish =>
                {
                    if (IsCurrent(store, incarnation))
                        Complete(store, incarnation, publish);
                };
                _retiring = _ => EndSource(store, incarnation);
                store.StructureChanges += _structure;
                store.ComponentStructureChanges += _componentStructure;
                store.ComponentChanges += _components;
                store.DirtyPublishCompleted += _published;
                store.RetirementStarted += _retiring;
                var registration = life.CancellationToken.Register(() => EndSource(store, incarnation));
                if (incarnation == _incarnation)
                    _lifeRegistration = registration;
                else
                    registration.Dispose();
            }
            catch
            {
                if (incarnation == _incarnation)
                    Detach();
                throw;
            }
        }

        public bool TryRead<T>(RuntimeInstance address, out T value) where T : GameRuntimeComponent
        {
            value = null;
            if (!HasSource || !_selection.BelongsToStore(address) || !_selection.Includes(address.Id, typeof(T)) || !_store.TryTakeRO(address.Id, out var runtimeObject))
                return false;

            value = runtimeObject.TakeRO<T>();
            return value != null;
        }

        public void SourcesChanged()
        {
            if (_disposed)
                return;
            if (HasSource)
            {
                if (_store.IsDirtyCompletionPending(_lastCompleted))
                {
                    _pending = true;
                    return;
                }

                if (!RefreshSelection(_store, _incarnation))
                    return;
            }

            _changed();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Detach();
        }

        private bool RefreshSelection(RuntimeStore store, ulong incarnation)
        {
            // Keep collection local so a selector that rebinds cannot modify the successor's targets.
            var candidate = _collectBuffer ?? new RuntimeStoreObservationSelection(_plan);
            _collectBuffer = null;
            candidate.Reset(store);
            try
            {
                _collect(candidate);
                if (!IsCurrent(store, incarnation))
                    return false;

                (candidate, _selection) = (_selection, candidate);
                return true;
            }
            finally
            {
                candidate.Reset(null);
                _collectBuffer ??= candidate;
            }
        }

        private bool IsCurrent(RuntimeStore source, ulong incarnation) => !_disposed && incarnation == _incarnation && source != null && ReferenceEquals(source, _store) && _life?.IsCurrent == true && !source.Retired && source.StoreGeneration == _generation && source.Epoch == _epoch && _ownsSource(source);

        private void MatchStructure(NativeArray<RuntimeStructureDirty> changes)
        {
            foreach (var change in changes)
            {
                if (_selection.Includes(change.Id))
                {
                    _pending = true;
                    return;
                }
            }
        }

        private void MatchComponentStructure(NativeArray<ObjectStructDirty> changes)
        {
            foreach (var change in changes)
            {
                if (MatchesComponent(change.Id, change.Dirty.CompTypeId))
                {
                    _pending = true;
                    return;
                }
            }
        }

        private void MatchComponents(NativeArray<ObjectComponentDirty> changes)
        {
            foreach (var change in changes)
            {
                if (MatchesComponent(change.Id, change.Dirty.CompTypeId))
                {
                    _pending = true;
                    return;
                }
            }
        }

        private bool MatchesComponent(long id, uint component) => RuntimeComponentTypeRegistry.TryGetType(component, out var type) && _selection.Includes(id, type);

        private void Complete(RuntimeStore store, ulong incarnation, RuntimeStoreDirtyPublish publish)
        {
            _lastCompleted = publish.Version;
            if (!_pending)
                return;

            _pending = false;
            if (RefreshSelection(store, incarnation))
                _changed();
        }

        private void EndSource(RuntimeStore store, ulong incarnation)
        {
            if (incarnation != _incarnation || !ReferenceEquals(store, _store))
                return;

            try
            {
                bool notify;
                try
                {
                    notify = _ownsSource(store);
                }
                finally
                {
                    if (incarnation == _incarnation)
                        Detach();
                }

                if (notify && _incarnation == incarnation + 1 && _store == null && !_disposed)
                    _changed();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private void Detach()
        {
            var store = _store;
            _store = null;
            _life = null;
            _incarnation++;
            _pending = false;
            _selection.Reset(null);
            _lifeRegistration.Dispose();
            _lifeRegistration = default;
            if (store == null)
                return;

            store.StructureChanges -= _structure;
            store.ComponentStructureChanges -= _componentStructure;
            store.ComponentChanges -= _components;
            store.DirtyPublishCompleted -= _published;
            store.RetirementStarted -= _retiring;
            _structure = null;
            _componentStructure = null;
            _components = null;
            _published = null;
            _retiring = null;
        }
    }
}
