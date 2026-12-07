using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class SharedContentLoaderTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public async Task SharedCompletionReleasesOnceAfterTheLastLease(bool stopFirstLeaseFirst)
        {
            var pending = new TaskCompletionSource<object>();
            var releases = new List<object>();
            var loads = 0;
            var loader = new SharedContentLoader<string, object>(_ =>
            {
                loads++;
                return pending.Task;
            }, releases.Add);
            var firstDemand = loader.AcquireAsync("common");
            var secondDemand = loader.AcquireAsync("common");

            Assert.That(loads, Is.EqualTo(1));
            Assert.That(loader.OperationCount, Is.EqualTo(1));
            Assert.That(loader.GetConsumerCount("common"), Is.EqualTo(2));

            var resource = new object();
            pending.SetResult(resource);
            using var first = await firstDemand;
            using var second = await secondDemand;
            var ending = stopFirstLeaseFirst ? first : second;
            var remaining = stopFirstLeaseFirst ? second : first;

            ending.Dispose();
            ending.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = ending.Resource);
            Assert.That(remaining.Resource, Is.SameAs(resource));
            Assert.That(loader.GetConsumerCount("common"), Is.EqualTo(1));
            Assert.That(releases, Is.Empty);

            remaining.Dispose();
            remaining.Dispose();
            Assert.That(loader.GetConsumerCount("common"), Is.Zero);
            Assert.That(loader.OperationCount, Is.Zero);
            Assert.That(releases, Is.EqualTo(new[] { resource }));
        }

        [Test]
        public async Task CancellationOfOneConsumerLeavesTheSharedLoadAndOtherConsumerLive()
        {
            var pending = new TaskCompletionSource<object>();
            var releases = new List<object>();
            var loads = 0;
            var loader = new SharedContentLoader<string, object>(_ =>
            {
                loads++;
                return pending.Task;
            }, releases.Add);
            using var firstLife = new CancellationTokenSource();
            var firstDemand = loader.AcquireAsync("common", firstLife.Token);
            var secondDemand = loader.AcquireAsync("common");

            firstLife.Cancel();
            Assert.That(loader.GetConsumerCount("common"), Is.EqualTo(1));
            await AssertCanceled(firstDemand);
            Assert.That(secondDemand.IsCompleted, Is.False);

            var resource = new object();
            pending.SetResult(resource);
            using var second = await secondDemand;
            Assert.That(second.Resource, Is.SameAs(resource));
            Assert.That(loads, Is.EqualTo(1));
            Assert.That(releases, Is.Empty);

            second.Dispose();
            Assert.That(releases, Is.EqualTo(new[] { resource }));
        }

        [Test]
        public async Task LastPendingCancellationSeparatesRetryFromLateCompletion()
        {
            var oldResult = new TaskCompletionSource<object>();
            var newResult = new TaskCompletionSource<object>();
            var oldReleased = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldResource = new object();
            var newResource = new object();
            var releases = new List<object>();
            var loads = 0;
            var loader = new SharedContentLoader<string, object>(_ => loads++ == 0 ? oldResult.Task : newResult.Task, resource =>
            {
                releases.Add(resource);
                if (ReferenceEquals(resource, oldResource))
                    oldReleased.SetResult(resource);
            });
            using var originalLife = new CancellationTokenSource();
            var oldDemand = loader.AcquireAsync("common", originalLife.Token);

            originalLife.Cancel();
            Assert.That(loader.GetConsumerCount("common"), Is.Zero);
            Assert.That(loader.OperationCount, Is.Zero);
            var retry = loader.AcquireAsync("common");
            Assert.That(loads, Is.EqualTo(2));
            await AssertCanceled(oldDemand);

            oldResult.SetResult(oldResource);
            Assert.That(await Task.WhenAny(oldReleased.Task, Task.Delay(5000)), Is.SameAs(oldReleased.Task));
            Assert.That(retry.IsCompleted, Is.False);
            Assert.That(loader.GetConsumerCount("common"), Is.EqualTo(1));
            Assert.That(releases, Is.EqualTo(new[] { oldResource }));

            newResult.SetResult(newResource);
            using var live = await retry;
            Assert.That(live.Resource, Is.SameAs(newResource));
            live.Dispose();
            Assert.That(releases, Is.EqualTo(new[] { oldResource, newResource }));
        }

        [Test]
        public async Task FailedSharedLoadDoesNotPoisonSynchronousRetry()
        {
            var pending = new TaskCompletionSource<object>();
            var resource = new object();
            var failure = new InvalidOperationException("Provider failed.");
            var loads = 0;
            var releases = new List<object>();
            var loader = new SharedContentLoader<string, object>(_ => loads++ == 0 ? pending.Task : Task.FromResult(resource), releases.Add);
            var first = loader.AcquireAsync("common");
            var second = loader.AcquireAsync("common");

            pending.SetException(failure);
            await AssertFailed(first, failure);
            await AssertFailed(second, failure);
            Assert.That(loader.OperationCount, Is.Zero);
            Assert.That(releases, Is.Empty);

            using var life = new CancellationTokenSource();
            var retry = loader.AcquireAsync("common", life.Token);
            var sharedRetry = loader.AcquireAsync("common", life.Token);
            Assert.That(retry.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            Assert.That(sharedRetry.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            using var retryLease = await retry;
            using var sharedRetryLease = await sharedRetry;
            Assert.That(retryLease.Resource, Is.SameAs(resource));
            Assert.That(sharedRetryLease.Resource, Is.SameAs(resource));
            Assert.That(loads, Is.EqualTo(2));
        }

        [Test]
        public void WorkerReleaseRunsOnTheProvidersContext()
        {
            var releasedThread = 0;
            var loader = new SharedContentLoader<string, object>(_ => Task.FromResult(new object()), _ => releasedThread = Environment.CurrentManagedThreadId);
            var origin = new SharedContentReleaseContext();
            var previous = SynchronizationContext.Current;
            ContentResourceLease<object> lease;
            SynchronizationContext.SetSynchronizationContext(origin);
            try
            {
                lease = loader.AcquireAsync("common").GetAwaiter().GetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            var worker = new Thread(lease.Dispose);
            worker.Start();
            worker.Join();
            Assert.That(releasedThread, Is.Zero);
            origin.RunPostedRelease();
            Assert.That(releasedThread, Is.EqualTo(Environment.CurrentManagedThreadId));
        }

        private static async Task AssertCanceled(Task pending)
        {
            try
            {
                await pending;
                Assert.Fail("Expected cancellation for the retired consumer.");
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static async Task AssertFailed(Task pending, Exception expected)
        {
            try
            {
                await pending;
                Assert.Fail("Expected the provider's original error.");
            }
            catch (InvalidOperationException failure)
            {
                Assert.That(failure, Is.SameAs(expected));
            }
        }
    }

    class SharedContentReleaseContext : SynchronizationContext
    {
        private SendOrPostCallback _release;
        private object _state;

        public override void Post(SendOrPostCallback callback, object state)
        {
            _release = callback;
            _state = state;
        }

        public void RunPostedRelease() => _release(_state);
    }
}
