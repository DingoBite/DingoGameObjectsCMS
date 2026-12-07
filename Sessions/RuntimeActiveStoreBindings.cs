using System;
using System.Collections.Generic;
using Bind;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;

namespace DingoGameObjectsCMS.Sessions
{
    internal sealed class RuntimeActiveStoreBindings
    {
        private readonly RuntimeStoreRegistry _stores;
        private readonly RuntimeSessionExecution _execution;
        private readonly Dictionary<FixedString32Bytes, RuntimeActiveStoreBind> _bindByKey = new();
        private int _suspensionDepth;
        private int _resetGeneration;
        private bool _dirty;
        private bool _flushing;
        private bool _disposed;

        internal bool ActiveStoreBindingNotificationsSuspended => _suspensionDepth > 0;
        internal bool IsFlushingActiveStoreBindings => _flushing;

        internal RuntimeActiveStoreBindings(RuntimeStoreRegistry stores, RuntimeSessionExecution execution)
        {
            _stores = stores;
            _execution = execution;
            _execution.ActiveStores.AddListener(OnActiveStoresChanged);
        }

        internal IReadonlyBind<RuntimeStore> Bind(FixedString32Bytes key)
        {
            ThrowIfDisposed();
            if (_bindByKey.TryGetValue(key, out var bind))
                return bind;

            bind = new RuntimeActiveStoreBind();
            _bindByKey[key] = bind;
            bind.V = Get(key);
            return bind;
        }

        internal RuntimeStore Get(FixedString32Bytes key) => _stores.GetRuntimeStore(key, _execution.ReadRealm);

        internal IDisposable SuspendActiveStoreBindingNotifications()
        {
            ThrowIfDisposed();
            _suspensionDepth++;
            return new RuntimeActiveStoreBindingSuspension(this, _resetGeneration);
        }

        internal void ResetState()
        {
            ClearSuspensions();
            foreach (var bind in _bindByKey.Values)
            {
                bind.V = null;
            }
        }

        internal void EndLife(List<Exception> failures)
        {
            ClearSuspensions();
            var currentBindings = new List<RuntimeActiveStoreBind>(_bindByKey.Values);
            foreach (var bind in currentBindings)
            {
                bind.HideValue();
            }
            try
            {
                foreach (var bind in currentBindings)
                {
                    RuntimeSessionCleanup.Run(failures, () => bind.V = null);
                }
            }
            finally
            {
                foreach (var bind in currentBindings)
                {
                    bind.RevealValue();
                }
            }
        }

        internal void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _execution.ActiveStores.RemoveListener(OnActiveStoresChanged);
            ClearSuspensions();

            List<Exception> failures = null;
            foreach (var bind in _bindByKey.Values)
            {
                try
                {
                    bind.V = null;
                }
                catch (Exception error)
                {
                    (failures ??= new List<Exception>()).Add(error);
                }
                finally
                {
                    bind.RemoveAllListeners();
                }
            }

            _bindByKey.Clear();
            if (failures != null)
                throw new AggregateException(failures);
        }

        internal void Resume(int generation)
        {
            if (generation != _resetGeneration)
                return;

            if (_suspensionDepth <= 0)
                throw new InvalidOperationException("Active-store binding suspension is unbalanced.");

            _suspensionDepth--;
            if (_suspensionDepth == 0 && _dirty)
                Refresh();
        }

        private void ClearSuspensions()
        {
            _resetGeneration++;
            _suspensionDepth = 0;
            _dirty = false;
            _flushing = false;
        }

        private void OnActiveStoresChanged(IReadOnlyDictionary<FixedString32Bytes, RuntimeStore> _)
        {
            if (_disposed)
                return;

            if (_suspensionDepth > 0)
            {
                _dirty = true;
                return;
            }

            Refresh();
        }

        private void Refresh()
        {
            _dirty = false;
            if (_bindByKey.Count == 0)
                return;

            _flushing = true;
            try
            {
                var keys = new List<FixedString32Bytes>(_bindByKey.Keys);
                foreach (var key in keys)
                {
                    if (_disposed)
                        return;

                    _bindByKey[key].V = Get(key);
                }
            }
            finally
            {
                _flushing = false;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeActiveStoreBindings));
        }
    }

    internal sealed class RuntimeActiveStoreBind : Bind<RuntimeStore>, IReadonlyBind<RuntimeStore>
    {
        private bool _hidden;

        internal RuntimeActiveStoreBind() : base(equalityCheck: true) { }

        RuntimeStore IReadonlyBind<RuntimeStore>.V => _hidden ? null : V;

        RuntimeStore IReadonlyBind<RuntimeStore>.GetValue() => _hidden ? null : V;

        internal void HideValue() => _hidden = true;

        internal void RevealValue() => _hidden = false;
    }

    internal sealed class RuntimeActiveStoreBindingSuspension : IDisposable
    {
        private RuntimeActiveStoreBindings _bindings;
        private readonly int _generation;

        internal RuntimeActiveStoreBindingSuspension(RuntimeActiveStoreBindings bindings, int generation)
        {
            _bindings = bindings;
            _generation = generation;
        }

        public void Dispose()
        {
            var bindings = _bindings;
            _bindings = null;
            bindings?.Resume(_generation);
        }
    }
}
