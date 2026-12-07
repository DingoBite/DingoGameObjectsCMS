using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Sessions
{
    public static class RuntimeInspectionAccess
    {
        public static RuntimeInspectionSession GetInspection(this RuntimeSessionLife life)
        {
            return life.GetOrCreateFeature(static owner =>
            {
                var inspection = new RuntimeInspectionSession(owner);
                owner.TryAddResource(inspection);
                return inspection;
            });
        }

        internal static RuntimeInspectionSession FindInspection(this RuntimeSessionLife life) => life.FindFeature<RuntimeInspectionSession>();
    }

    // The domain supplies its own trusted participant and invokes its ordinary typed channel.
    public interface IRuntimeInspectorAction
    {
        string Operation { get; }
        JObject Describe(RuntimeStore store, GameRuntimeObject target);
        JObject Request(RuntimeStore store, GameRuntimeObject target, JObject request);
    }

    public class RuntimeInspectionSession : IDisposable
    {
        private readonly RuntimeSessionLife _life;
        private readonly Dictionary<RuntimeStore, RuntimeInspectionHistory> _history = new();
        private readonly Dictionary<string, IRuntimeInspectorAction> _actions = new(StringComparer.Ordinal);
        private Func<RuntimeStore, int?, JObject> _readServerReplication;
        private Func<RuntimeStore, int?, JObject> _readClientReplication;
        private bool _disposed;
        private bool IsCurrent => !_disposed && _life.IsCurrent;

        internal RuntimeInspectionSession(RuntimeSessionLife life) => _life = life;

        public Func<RuntimeStore, int?, JObject> ReadServerReplication
        {
            get => IsCurrent ? _readServerReplication : null;
            set { if (IsCurrent) _readServerReplication = value; }
        }

        public Func<RuntimeStore, int?, JObject> ReadClientReplication
        {
            get => IsCurrent ? _readClientReplication : null;
            set { if (IsCurrent) _readClientReplication = value; }
        }

        public bool Register(IRuntimeInspectorAction action) => IsCurrent && !string.IsNullOrEmpty(action?.Operation) && _actions.TryAdd(action.Operation, action);

        public void Unregister(IRuntimeInspectorAction action)
        {
            if (IsCurrent && !string.IsNullOrEmpty(action?.Operation) && _actions.TryGetValue(action.Operation, out var owner) && ReferenceEquals(owner, action))
                _actions.Remove(action.Operation);
        }

        public JArray Actions(RuntimeStore store, GameRuntimeObject target, JObject address)
        {
            var actions = new JArray();
            if (!OwnsTarget(store, target))
                return actions;
            foreach (var owner in _actions.Values)
            {
                var values = owner.Describe(store, target);
                if (values == null)
                    continue;
                values.Merge(address);
                actions.Add(new JObject { ["operation"] = owner.Operation, ["request"] = values });
            }
            return actions;
        }

        public JObject Request(string operation, RuntimeStore store, GameRuntimeObject target, JObject request)
        {
            return !string.IsNullOrEmpty(operation) && OwnsTarget(store, target) && _actions.TryGetValue(operation, out var action)
                ? action.Request(store, target, request)
                : RuntimeInspectionResult.Failure("action-unavailable");
        }

        private bool OwnsTarget(RuntimeStore store, GameRuntimeObject target) =>
            IsCurrent && target != null && _life.Context.TryCreateStoreHandle(store, out _) &&
            store.TryTakeRO(target.InstanceId, out var current) && ReferenceEquals(current, target);

        public bool StartHistory(RuntimeStore store, string consumer)
        {
            if (!IsCurrent || !_life.Context.TryCreateStoreHandle(store, out var handle))
                return false;
            if (_history.TryGetValue(store, out var old))
            {
                if (old.IsCurrent)
                {
                    old.Acquire(consumer);
                    return true;
                }
                RemoveHistory(store);
            }
            var history = new RuntimeInspectionHistory(_life, store, handle);
            history.Acquire(consumer);
            _history.Add(store, history);
            return true;
        }

        public void StopHistory(RuntimeStore store, string consumer)
        {
            if (IsCurrent && store != null && _history.TryGetValue(store, out var history) && history.Release(consumer))
                RemoveHistory(store);
        }

        internal void RemoveHistory(RuntimeStore store)
        {
            if (_history.Remove(store, out var history))
                history.Dispose();
        }

        public JObject History(RuntimeStore store, ulong afterVersion, long? target)
        {
            if (IsCurrent && store != null && _history.TryGetValue(store, out var history) && history.IsCurrent)
                return history.Read(afterVersion, target);
            return EmptyHistory();
        }

        internal static JObject EmptyHistory() => new() { ["ok"] = true, ["enabled"] = false, ["retained"] = 0, ["rows"] = new JArray() };

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var history in _history.Values)
            {
                history.Dispose();
            }
            _history.Clear();
            _actions.Clear();
            _readServerReplication = null;
            _readClientReplication = null;
        }
    }
}
