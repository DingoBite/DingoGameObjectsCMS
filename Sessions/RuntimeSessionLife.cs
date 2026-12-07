using System;
using System.Collections.Generic;
using System.Threading;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
    public sealed class RuntimeSessionLife
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly List<IDisposable> _resources = new();
        private readonly List<Action> _cleanup = new();
        private readonly List<Action> _unsubscriptions = new();
        private Dictionary<Type, object> _features;
        private List<Action<List<Exception>>> _beforeResourceRelease;
        private bool _stopping;
        private bool _consumersStopped;

        public RuntimeSessionContext Context { get; }
        public ulong LifeGeneration { get; }
        public bool IsCurrent => !_stopping && !Context.IsDisposed && !Context.IsWorldClosing && ReferenceEquals(Context.CurrentLife, this);
        public CancellationToken CancellationToken { get; }
        public RuntimeSessionDomains Domains { get; }

        internal RuntimeSessionLife(RuntimeSessionContext context, ulong lifeGeneration)
        {
            Context = context;
            LifeGeneration = lifeGeneration;
            CancellationToken = _cancellation.Token;
            Domains = new RuntimeSessionDomains(RequireCurrent);
        }

        public T FindFeature<T>() where T : class =>
            _features != null && _features.TryGetValue(typeof(T), out var feature) ? (T)feature : null;

        public T GetOrCreateFeature<T>(Func<RuntimeSessionLife, T> create) where T : class
        {
            RequireCurrent();
            if (FindFeature<T>() is { } existing)
                return existing;
            var feature = create(this) ?? throw new InvalidOperationException($"The runtime feature factory returned no {typeof(T).Name}.");
            RequireCurrent();
            (_features ??= new Dictionary<Type, object>()).Add(typeof(T), feature);
            return feature;
        }

        internal void BeforeResourceRelease(Action<List<Exception>> stop) =>
            (_beforeResourceRelease ??= new List<Action<List<Exception>>>()).Add(stop);

        public bool TryAddResource(IDisposable resource)
        {
            if (!CanRegister())
                return false;
            _resources.Add(resource ?? throw new ArgumentNullException(nameof(resource)));
            return true;
        }

        public bool TryAddCleanup(Action cleanup)
        {
            if (!CanRegister())
                return false;
            _cleanup.Add(cleanup ?? throw new ArgumentNullException(nameof(cleanup)));
            return true;
        }

        public bool TryAddUnsubscription(Action unsubscribe)
        {
            if (!CanRegister())
                return false;
            _unsubscriptions.Add(unsubscribe ?? throw new ArgumentNullException(nameof(unsubscribe)));
            return true;
        }

        public void MarkStopping() => _stopping = true;

        public void StopOwnedConsumers(Action stop)
        {
            if (stop == null)
                throw new ArgumentNullException(nameof(stop));
            if (!IsCurrent || Context.TryDeferUntilLifecycleIdle(() => StopOwnedConsumers(stop)))
                return;

            // The scope remains in this life while its consumers unwind.
            Context.BeginStoppingConsumers();
            try
            {
                stop();
            }
            finally
            {
                Context.EndStoppingConsumers();
            }
        }

        public void StopConsumers()
        {
            if (_consumersStopped)
                return;

            MarkStopping();
            if (Context.TryDeferUntilLifecycleIdle(StopConsumers))
                return;

            var failures = new List<Exception>();
            StopConsumers(failures);
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }

        internal void Close(List<Exception> failures, RuntimeStore[] retained)
        {
            StopConsumers(failures);
            RuntimeSessionCleanup.Run(failures, () => Context.Stores.RetireForLife(retained));
            Domains.Close(failures);
            _features = null;
            RuntimeSessionCleanup.Run(failures, _cancellation.Dispose);
        }

        private void StopConsumers(List<Exception> failures)
        {
            if (_consumersStopped)
                return;

            MarkStopping();
            _consumersStopped = true;
            Context.BeginStoppingConsumers();
            try
            {
                RuntimeSessionCleanup.Run(failures, _cancellation.Cancel);
                if (_beforeResourceRelease != null)
                {
                    for (var index = _beforeResourceRelease.Count - 1; index >= 0; index--)
                    {
                        try { _beforeResourceRelease[index](failures); }
                        catch (Exception error) { failures.Add(error); }
                    }
                    _beforeResourceRelease.Clear();
                }
                for (var index = _resources.Count - 1; index >= 0; index--)
                {
                    RuntimeSessionCleanup.Run(failures, _resources[index].Dispose);
                }
                RunReverse(_cleanup, failures);
                RunReverse(_unsubscriptions, failures);
            }
            finally
            {
                _resources.Clear();
                Context.EndStoppingConsumers();
            }
        }

        private bool CanRegister()
        {
            if (IsCurrent)
                return true;
            Debug.LogWarning($"Cannot register cleanup in inactive runtime life {Context.SessionId}/{LifeGeneration}.");
            return false;
        }

        internal void RequireCurrent()
        {
            if (!IsCurrent)
                throw new InvalidOperationException($"Cannot attach a domain to inactive runtime life {Context.SessionId}/{LifeGeneration}.");
        }

        private static void RunReverse(List<Action> actions, List<Exception> failures)
        {
            for (var index = actions.Count - 1; index >= 0; index--)
            {
                RuntimeSessionCleanup.Run(failures, actions[index]);
            }
            actions.Clear();
        }
    }
}
