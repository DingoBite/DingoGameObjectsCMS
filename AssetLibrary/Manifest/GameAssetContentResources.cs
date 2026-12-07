using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.Modding;

namespace DingoGameObjectsCMS.AssetLibrary
{
    // One instance per prepared environment. Unrequested resources stay in the module inventory.
    public class GameAssetContentResources
    {
        private readonly Dictionary<string, ModPackage> _modules;
        private readonly SharedContentLoader<GameAssetResourceRef, GameAssetLoadedResource> _loader;
        private readonly Func<GameAssetResourceRef, Task> _waitForResourceReady;
        private int _startedLoadCount;
        private int _releasedLoadCount;
        private long _verifiedByteCount;

        public int OperationCount => _loader.OperationCount;
        public int StartedLoadCount => Volatile.Read(ref _startedLoadCount);
        public int ReleasedLoadCount => Volatile.Read(ref _releasedLoadCount);
        public long VerifiedByteCount => Interlocked.Read(ref _verifiedByteCount);

        internal GameAssetContentResources(IReadOnlyList<ModPackage> modules, Func<GameAssetResourceRef, Task> waitForResourceReady)
        {
            _waitForResourceReady = waitForResourceReady;
            _modules = modules.ToDictionary(module => module.ModuleId, StringComparer.Ordinal);
            _loader = new SharedContentLoader<GameAssetResourceRef, GameAssetLoadedResource>(OpenFile, ReleaseFile);
        }

        public int GetConsumerCount(GameAssetResourceRef resource) => _loader.GetConsumerCount(resource);

        internal async Task<GameAssetContentGroupLease> AcquireAsync(GameAssetContentGroupPlan plan, bool includePresentation, CancellationToken cancellation)
        {
            if (plan == null)
                throw new ArgumentNullException(nameof(plan));
            cancellation.ThrowIfCancellationRequested();
            var issues = plan.Issues.Where(issue => issue.IsRequired || includePresentation).Select(issue => issue.ToString()).ToArray();
            if (issues.Length != 0)
                throw new InvalidDataException(string.Join(Environment.NewLine, issues));

            var resources = includePresentation ? plan.RequiredResources.Concat(plan.PresentationResources).Distinct() : plan.RequiredResources;
            var acquired = new Dictionary<GameAssetResourceRef, ContentResourceLease<GameAssetLoadedResource>>();
            try
            {
                foreach (var resource in resources)
                {
                    try
                    {
                        acquired.Add(resource, await _loader.AcquireAsync(resource, cancellation));
                    }
                    catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        throw WithResourceFailure(plan, resource, includePresentation, exception);
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                return new GameAssetContentGroupLease(plan, includePresentation, acquired);
            }
            catch
            {
                foreach (var lease in acquired.Values)
                {
                    lease.Dispose();
                }
                throw;
            }
        }

        internal static Exception WithResourceFailure(GameAssetContentGroupPlan plan, GameAssetResourceRef resource, bool includePresentation, Exception cause)
        {
            var issues = plan.DescribeResourceFailure(resource, includePresentation, cause.Message);
            var message = string.Join(Environment.NewLine, issues);
            Exception failure = cause is InvalidDataException ? new InvalidDataException(message, cause) : new IOException(message, cause);
            failure.Data[nameof(GameAssetContentDependencyIssue)] = issues;
            return failure;
        }

        private async Task<GameAssetLoadedResource> OpenFile(GameAssetResourceRef resource)
        {
            if (!_modules.TryGetValue(resource.ModuleId, out var module))
                throw new FileNotFoundException($"Content resource '{resource}' names an unmounted module.");

            Interlocked.Increment(ref _startedLoadCount);
            var file = module.RequireFile(resource);
            var opened = new GameAssetLoadedResource(file.OpenRead());
            Interlocked.Add(ref _verifiedByteCount, file.Size);
            try
            {
                if (_waitForResourceReady != null)
                    await _waitForResourceReady(resource);
                return opened;
            }
            catch
            {
                ReleaseFile(opened);
                throw;
            }
        }

        private void ReleaseFile(GameAssetLoadedResource resource)
        {
            resource.Release();
            Interlocked.Increment(ref _releasedLoadCount);
        }
    }

    public class GameAssetContentGroupLease : IDisposable
    {
        private readonly GameAssetContentGroupPlan _plan;
        private readonly bool _includePresentation;
        private Dictionary<GameAssetResourceRef, ContentResourceLease<GameAssetLoadedResource>> _resources;

        internal GameAssetContentGroupLease(GameAssetContentGroupPlan plan, bool includePresentation, Dictionary<GameAssetResourceRef, ContentResourceLease<GameAssetLoadedResource>> resources)
        {
            _plan = plan;
            _includePresentation = includePresentation;
            _resources = resources;
        }

        public byte[] ReadResource(GameAssetResourceRef resource)
        {
            var resources = _resources ?? throw new ObjectDisposedException(nameof(GameAssetContentGroupLease));
            try
            {
                return resources[resource].Resource.ReadBytes();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw GameAssetContentResources.WithResourceFailure(_plan, resource, _includePresentation, exception);
            }
        }

        public void Dispose()
        {
            var resources = Interlocked.Exchange(ref _resources, null);
            if (resources == null)
                return;
            foreach (var lease in resources.Values)
            {
                lease.Dispose();
            }
        }
    }

    internal class GameAssetLoadedResource
    {
        private readonly Stream _stream;
        private bool _released;

        internal GameAssetLoadedResource(Stream stream) => _stream = stream;

        public byte[] ReadBytes()
        {
            lock (_stream)
            {
                if (_released)
                    throw new ObjectDisposedException(nameof(GameAssetLoadedResource));
                _stream.Position = 0;
                using var buffer = new MemoryStream();
                _stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        internal void Release()
        {
            lock (_stream)
            {
                if (_released)
                    return;
                _released = true;
                _stream.Dispose();
            }
        }
    }
}
