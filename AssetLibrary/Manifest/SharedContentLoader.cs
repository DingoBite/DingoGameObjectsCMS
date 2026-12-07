using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    /// <summary>Shares a provider load between active consumers of the same key.</summary>
    /// <remarks>Include the catalog identity in the key when one loader serves multiple catalogs.</remarks>
    public class SharedContentLoader<TKey, TResource>
    {
        private readonly object _gate = new();
        private readonly Dictionary<TKey, SharedContentLoad<TResource>> _loads = new();
        private readonly Func<TKey, Task<TResource>> _load;
        private readonly Action<TResource> _release;

        /// <summary>Current shared loads, including completed loads retained by a live lease.</summary>
        public int OperationCount
        {
            get
            {
                lock (_gate)
                    return _loads.Count;
            }
        }

        public SharedContentLoader(Func<TKey, Task<TResource>> load, Action<TResource> release)
        {
            _load = load ?? throw new ArgumentNullException(nameof(load));
            _release = release ?? throw new ArgumentNullException(nameof(release));
        }

        public int GetConsumerCount(TKey key)
        {
            lock (_gate)
                return _loads.TryGetValue(key, out var operation) ? operation.Consumers : 0;
        }

        public async Task<ContentResourceLease<TResource>> AcquireAsync(TKey key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SharedContentLoad<TResource> operation;
            bool start;
            lock (_gate)
            {
                start = !_loads.TryGetValue(key, out operation);
                if (start)
                {
                    operation = new SharedContentLoad<TResource>(retired => ReleaseConsumer(key, retired));
                    _loads.Add(key, operation);
                }
                operation.Consumers++;
            }

            var lease = new ContentResourceLease<TResource>(operation);
            try
            {
                if (start)
                    _ = CompleteLoadAsync(key, operation);
                if (cancellationToken.CanBeCanceled && !operation.Completion.Task.IsCompleted)
                {
                    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = cancellationToken.Register(() =>
                    {
                        lease.Dispose();
                        canceled.TrySetResult(true);
                    });
                    await Task.WhenAny(operation.Completion.Task, canceled.Task);
                }
                cancellationToken.ThrowIfCancellationRequested();
                await operation.Completion.Task;
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private async Task CompleteLoadAsync(TKey key, SharedContentLoad<TResource> operation)
        {
            TResource resource;
            try
            {
                resource = await _load(key);
            }
            catch (Exception exception)
            {
                lock (_gate)
                    RemoveCurrentLoad(key, operation);
                if (exception is OperationCanceledException)
                    operation.Completion.SetCanceled();
                else
                {
                    operation.Completion.SetException(exception);
                    // An abandoned load can fail after every consumer has stopped awaiting it.
                    _ = operation.Completion.Task.Exception;
                }
                return;
            }

            bool release;
            lock (_gate)
            {
                operation.Completion.SetResult(resource);
                release = operation.Consumers == 0;
            }
            if (release)
                ReleaseResource(key, operation);
        }

        private void ReleaseConsumer(TKey key, SharedContentLoad<TResource> operation)
        {
            bool release;
            lock (_gate)
            {
                if (--operation.Consumers != 0)
                    return;
                // The provider may still finish. This entry owns its late result, and a new consumer gets a new entry.
                RemoveCurrentLoad(key, operation);
                release = operation.Completion.Task.Status == TaskStatus.RanToCompletion;
            }
            if (release)
                ReleaseResource(key, operation);
        }

        private void RemoveCurrentLoad(TKey key, SharedContentLoad<TResource> operation)
        {
            if (_loads.TryGetValue(key, out var current) && ReferenceEquals(current, operation))
                _loads.Remove(key);
        }

        private void ReleaseResource(TKey key, SharedContentLoad<TResource> operation)
        {
            if (operation.Context != null && Environment.CurrentManagedThreadId != operation.ThreadId)
                operation.Context.Post(_ => ReleaseResourceNow(key, operation.Completion.Task.Result), null);
            else
                ReleaseResourceNow(key, operation.Completion.Task.Result);
        }

        private void ReleaseResourceNow(TKey key, TResource resource)
        {
            try
            {
                _release(resource);
            }
            catch (Exception exception)
            {
                Debug.LogException(new InvalidOperationException($"Could not release shared content resource '{key}'.", exception));
            }
        }
    }

    /// <summary>A separately disposable right to a successfully acquired resource.</summary>
    public class ContentResourceLease<TResource> : IDisposable
    {
        private SharedContentLoad<TResource> _operation;

        public TResource Resource
        {
            get
            {
                var operation = Volatile.Read(ref _operation) ?? throw new ObjectDisposedException(nameof(ContentResourceLease<TResource>));
                return operation.Completion.Task.Result;
            }
        }

        internal ContentResourceLease(SharedContentLoad<TResource> operation) => _operation = operation;

        public void Dispose()
        {
            var operation = Interlocked.Exchange(ref _operation, null);
            operation?.Release(operation);
        }
    }

    internal class SharedContentLoad<TResource>
    {
        public readonly TaskCompletionSource<TResource> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SynchronizationContext Context = SynchronizationContext.Current;
        public readonly int ThreadId = Environment.CurrentManagedThreadId;
        public readonly Action<SharedContentLoad<TResource>> Release;
        public int Consumers;

        public SharedContentLoad(Action<SharedContentLoad<TResource>> release) => Release = release;
    }
}
