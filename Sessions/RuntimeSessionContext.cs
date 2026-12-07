using System;
using System.Collections.Generic;
using System.Threading;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Entities;
using UnityEngine;

namespace DingoGameObjectsCMS.Sessions
{
#if UNITY_EDITOR
    [UnityEditor.InitializeOnLoad]
#endif
    public sealed class RuntimeSessionContext : IDisposable
    {
        // static: 3 — allocate a distinct process-local identity for each context.
        private static long _lastSessionId;

#if UNITY_EDITOR
        // SessionState survives assembly and Play Mode domain reloads until the Editor exits.
        // Reserve a separate range on the main thread while this domain initializes.
        static RuntimeSessionContext()
        {
            const string key = "DingoGameObjectsCMS.Sessions.NextEditorDomain";
            var domain = UnityEditor.SessionState.GetInt(key, 1);
            if (domain < 0 || domain == int.MaxValue)
                throw new InvalidOperationException("Runtime session Editor domain range is exhausted.");
            UnityEditor.SessionState.SetInt(key, domain + 1);
            _lastSessionId = (long)domain << 32;
        }
#endif

        private readonly RuntimeSessionContent _content;
        private readonly StartupConfigurationLease _startupLease;
        private readonly SafeMulticast<RuntimeSessionContext> _closed = new();
        private readonly RuntimeSessionExecution _execution;
        private bool _transitioningLife;
        private bool _stoppingConsumers;
        private bool _drainingLifecycleCallbacks;
        private Queue<Action> _lifecycleIdleCallbacks;
        private bool _worldClosing;
        private ulong _lastLifeGeneration;

        public ulong SessionId { get; }
        public string InspectionSessionId { get; } = Guid.NewGuid().ToString("D");
        public RuntimeExecutionRole Role { get; }
        public World World { get; }
        public string Label { get; }
        public RuntimeStoreRegistry Stores { get; }
        public RuntimeSessionIdentity Identity { get; }
        public RuntimeSessionDomains Domains { get; }
        public RuntimeSessionLife CurrentLife { get; private set; }
        public bool IsDisposed { get; private set; }
        internal bool IsWorldClosing => _worldClosing;
        private bool IsLifecycleBusy => _transitioningLife || _stoppingConsumers || Stores.IsPublishing;

        public RuntimeSessionExecution Execution => _execution;

        public RuntimeSessionContent Content
        {
            get
            {
                ThrowIfDisposed();
                _content.ThrowIfClosed();
                return _content;
            }
        }

        public event Action<RuntimeSessionContext> Closed
        {
            add
            {
                ThrowIfDisposed();
                _closed.Subscribe(value);
            }
            remove => _closed.Unsubscribe(value);
        }

        public RuntimeSessionContext(RuntimeSessionOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (!options.World.IsCreated)
                throw new ArgumentException("The session requires a live ECS World.", nameof(options));
            if (options.Content.IsDisposed)
                throw new ObjectDisposedException(nameof(GameAssetRuntimeEnvironment));

            World = options.World;
            Role = options.Role;
            Label = options.Label;
            _content = new RuntimeSessionContent(options.Content);
            SessionId = TakeSessionId();
            Stores = new RuntimeStoreRegistry(World, this, Role);
            _execution = new RuntimeSessionExecution(Stores, Role);
            Stores.ActiveStoreBindings = new RuntimeActiveStoreBindings(Stores, _execution);
            Domains = new RuntimeSessionDomains(ThrowIfDisposed);
            Identity = new RuntimeSessionIdentity(options.DeterministicIdentity);
            try
            {
                RuntimeSessionWorldBinding.Attach(World, this);
                _startupLease = StartupConfigurationLease.Acquire(_content.SealStartupConfiguration);
                RuntimeSessionDirectory.Register(this);
            }
            catch (Exception error)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("Runtime session construction and cleanup failed.", error, cleanupError);
                }
                throw;
            }
        }

        public RuntimeSessionLife BeginLife()
        {
            ThrowIfDisposed();
            EnsureLifeTransitionCanStart();

            var nextGeneration = checked(_lastLifeGeneration + 1UL);
            var failures = new List<Exception>();
            _transitioningLife = true;
            try
            {
                CloseCurrentLife(failures);
                RuntimeSessionCleanup.ThrowIfFailed(failures);
                ThrowIfDisposed();
                var life = new RuntimeSessionLife(this, nextGeneration);
                _lastLifeGeneration = nextGeneration;
                CurrentLife = life;
                return life;
            }
            finally
            {
                _transitioningLife = false;
                OnLifecycleBarrierExited();
            }
        }

        internal void BeginLifeForRestore(RuntimeStore[] prepared, List<Exception> failures)
        {
            ThrowIfDisposed();
            if (_transitioningLife || _stoppingConsumers || !Stores.IsPublishing)
                throw new InvalidOperationException("A new restore life requires the registry's publication operation.");

            var nextGeneration = checked(_lastLifeGeneration + 1UL);
            _transitioningLife = true;
            try
            {
                // Closing the old life is the irreversible part of the commit. Finish
                // installing the validated cohort even if old resources report failures.
                CloseCurrentLife(failures, prepared);
                if (_worldClosing)
                {
                    RuntimeSessionCleanup.ThrowIfFailed(failures);
                    ThrowIfDisposed();
                }
                var next = new RuntimeSessionLife(this, nextGeneration);
                _lastLifeGeneration = nextGeneration;
                CurrentLife = next;
            }
            finally
            {
                _transitioningLife = false;
                OnLifecycleBarrierExited();
            }
        }

        public bool TryCreateStoreHandle(RuntimeStore store, out RuntimeStoreHandle handle)
        {
            handle = default;
            var life = CurrentLife;
            if (IsDisposed || life == null || !life.IsCurrent || store == null || store.Retired
                || !Stores.TryGetRuntimeStore(store.Id, store.StoreGeneration, store.Realm, out var registered)
                || !ReferenceEquals(registered, store))
                return false;

            handle = new RuntimeStoreHandle(SessionId, life.LifeGeneration, store.Id, store.Realm, store.Epoch, store.StoreGeneration);
            return true;
        }

        // Callers check that the captured life still belongs to the operation being deferred.
        public bool TryDeferUntilLifecycleIdle(Action callback)
        {
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));
            if (!IsLifecycleBusy)
                return false;

            (_lifecycleIdleCallbacks ??= new Queue<Action>()).Enqueue(callback);
            return true;
        }

        public void Dispose()
        {
            if (IsDisposed)
                return;
            EnsureLifeTransitionCanStart();
            DisposeCore();
        }

        internal void CloseFromWorld(World world)
        {
            if (!ReferenceEquals(World, world))
                return;

            _worldClosing = true;
            OnLifecycleBarrierExited();
        }

        internal void OnLifecycleBarrierExited()
        {
            if (IsLifecycleBusy || _drainingLifecycleCallbacks || (!_worldClosing && _lifecycleIdleCallbacks == null))
                return;

            _drainingLifecycleCallbacks = true;
            try
            {
                while (!IsLifecycleBusy)
                {
                    CompleteDeferredWorldClose();
                    if (_lifecycleIdleCallbacks is not { Count: > 0 } callbacks)
                        break;

                    try
                    {
                        callbacks.Dequeue()();
                    }
                    catch (Exception error)
                    {
                        Debug.LogException(error);
                    }
                }
            }
            finally
            {
                _drainingLifecycleCallbacks = false;
            }
        }

        private void CompleteDeferredWorldClose()
        {
            if (!_worldClosing || IsDisposed)
                return;

            try
            {
                DisposeCore();
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
        }

        internal void BeginStoppingConsumers() => _stoppingConsumers = true;

        internal void EndStoppingConsumers()
        {
            _stoppingConsumers = false;
            OnLifecycleBarrierExited();
        }

        private void DisposeCore()
        {
            IsDisposed = true;
            _transitioningLife = true;
            try
            {
                var failures = new List<Exception>();
                CloseCurrentLife(failures);
                Domains.Close(failures);
                RuntimeSessionCleanup.Run(failures, Stores.Retire);
                RuntimeSessionCleanup.Run(failures, Stores.ActiveStoreBindings.Dispose);
                RuntimeSessionCleanup.Run(failures, _execution.Dispose);
                RuntimeSessionCleanup.Run(failures, Identity.Dispose);
                RuntimeSessionCleanup.Run(failures, _content.Close);
                if (!_worldClosing)
                    RuntimeSessionCleanup.Run(failures, () => RuntimeSessionWorldBinding.Detach(World, this));
                RuntimeSessionCleanup.Run(failures, () => RuntimeSessionDirectory.Unregister(this));
                RuntimeSessionCleanup.Run(failures, () => _startupLease?.Dispose());
                _closed.Invoke(this);
                _closed.Clear();
                RuntimeSessionCleanup.ThrowIfFailed(failures);
            }
            finally
            {
                _transitioningLife = false;
                OnLifecycleBarrierExited();
            }
        }

        private void CloseCurrentLife(List<Exception> failures, RuntimeStore[] retained = null)
        {
            var life = CurrentLife;
            CurrentLife = null;
            life?.Close(failures, retained);
        }

        private void EnsureLifeTransitionCanStart()
        {
            if (_transitioningLife || _stoppingConsumers)
                throw new InvalidOperationException("A runtime life transition or consumer shutdown is already in progress.");
            if (Stores.IsPublishing)
                throw new InvalidOperationException("Cannot change a runtime session life during Store publication or flush.");
        }

        private void ThrowIfDisposed()
        {
            if (IsDisposed || _worldClosing)
                throw new ObjectDisposedException(nameof(RuntimeSessionContext));
        }

        private static ulong TakeSessionId()
        {
            while (true)
            {
                var previous = Interlocked.Read(ref _lastSessionId);
#if UNITY_EDITOR
                if ((previous & uint.MaxValue) == uint.MaxValue)
#else
                if (previous == long.MaxValue)
#endif
                    throw new InvalidOperationException("Runtime session context identity range is exhausted.");
                var next = previous + 1;
                if (Interlocked.CompareExchange(ref _lastSessionId, next, previous) == previous)
                    return (ulong)next;
            }
        }
    }
}
