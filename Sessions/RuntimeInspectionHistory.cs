using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Sessions
{
    public class RuntimeInspectionHistory : IDisposable
    {
        public const int CAPACITY = 32;
        private readonly RuntimeSessionLife _life;
        private readonly RuntimeStoreHandle _handle;
        private readonly RuntimeStore _store;
        private readonly Queue<RuntimeStoreCollectionPublication> _retained = new(CAPACITY);
        private IDisposable _subscription;
        private readonly HashSet<string> _consumers = new(StringComparer.Ordinal);
        private ulong _unavailableThrough;

        internal RuntimeInspectionHistory(RuntimeSessionLife life, RuntimeStore store, RuntimeStoreHandle handle)
        {
            _life = life;
            _store = store;
            _handle = handle;
            _unavailableThrough = store.DirtyPublishVersion;
            _subscription = store.ObserveCollectionChanges(Capture);
            life.Context.Stores.StoreLifecycleChanged += OnStoreChanged;
        }

        public bool IsCurrent => _subscription != null && _life.IsCurrent && _life.LifeGeneration == _handle.LifeGeneration &&
            _handle.TryResolve(_life.Context, out var current) && ReferenceEquals(current, _store);

        internal void Acquire(string consumer) => _consumers.Add(consumer);
        internal bool Release(string consumer) => _consumers.Remove(consumer) && _consumers.Count == 0;

        private void Capture(RuntimeStoreCollectionPublication batch)
        {
            if (!IsCurrent)
                return;
            if (_retained.Count == CAPACITY)
                _unavailableThrough = _retained.Dequeue().Publication.Version;
            _retained.Enqueue(batch);
        }

        private void OnStoreChanged(RuntimeStoreLifecycleChange change)
        {
            if (change.Realm == _handle.Realm && change.StoreId.Equals(_handle.StoreId) && !IsCurrent && _life.IsCurrent)
                _life.GetInspection().RemoveHistory(_store);
        }

        public JObject Read(ulong afterVersion, long? target)
        {
            if (!IsCurrent)
                return RuntimeInspectionSession.EmptyHistory();
            var rows = new JArray();
            foreach (var batch in _retained)
            {
                if (batch.Publication.Version <= afterVersion)
                    continue;
                var changes = new JArray();
                foreach (var change in batch.Changes)
                {
                    if (target.HasValue && target.Value != change.Id)
                        continue;
                    changes.Add(new JObject { ["id"] = change.Id, ["kind"] = change.Kind.ToString(), ["componentTypeId"] = change.ComponentTypeId });
                }
                if (!target.HasValue || changes.Count != 0)
                    rows.Add(new JObject { ["version"] = batch.Publication.Version, ["lane"] = batch.Publication.IsLocalPublication ? "local" : "ordinary", ["kinds"] = batch.Publication.Kinds.ToString(), ["changes"] = changes });
            }
            return new JObject { ["ok"] = true, ["enabled"] = true, ["capacity"] = CAPACITY, ["retained"] = _retained.Count, ["unavailableThrough"] = _unavailableThrough, ["truncated"] = afterVersion < _unavailableThrough, ["rows"] = rows };
        }

        public void Dispose()
        {
            if (_subscription == null)
                return;
            _subscription.Dispose();
            _subscription = null;
            _life.Context.Stores.StoreLifecycleChanged -= OnStoreChanged;
            _retained.Clear();
            _consumers.Clear();
        }
    }
}
