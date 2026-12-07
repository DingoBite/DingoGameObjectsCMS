using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor;
using NUnit.Framework;
using Unity.Entities;

namespace DingoGameObjectsCMS.Tests.Fixtures
{
    public sealed class RuntimeSessionTestScope : IDisposable
    {
        private readonly RuntimeSessionTestContent _content;
        private readonly List<RuntimeSessionContext> _sessions = new();
        private bool _disposed;

        public RuntimeSessionContext Session { get; }
        public World World => Session.World;
        public RuntimeSessionLife Life => Session.CurrentLife;

        public RuntimeSessionTestScope(RuntimeExecutionRole role = RuntimeExecutionRole.OfflineAuthoritative, string label = null, RuntimeDeterministicIdentityState? identity = null, bool preserveInstalledRuntimeTypes = false)
        {
            _content = new RuntimeSessionTestContent(preserveInstalledRuntimeTypes);
            try
            {
                Session = AddPeer(role, label, identity);
            }
            catch
            {
                _content.Dispose();
                throw;
            }
        }

        public RuntimeSessionContext AddPeer(RuntimeExecutionRole role, string label = null, RuntimeDeterministicIdentityState? identity = null)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeSessionTestScope));
            var worldLabel = label ?? $"{TestContext.CurrentContext.Test.Name}/{_sessions.Count + 1}";
            var world = new World(worldLabel);
            RuntimeSessionContext session = null;
            try
            {
                world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
                session = _content.CreateContext(world, role, identity, worldLabel);
                session.BeginLife();
                _sessions.Add(session);
                return session;
            }
            catch
            {
                try
                {
                    session?.Dispose();
                }
                finally
                {
                    if (world.IsCreated)
                        world.Dispose();
                }
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var failures = new List<Exception>();
            for (var i = _sessions.Count - 1; i >= 0; i--)
            {
                var session = _sessions[i];
                RuntimeSessionCleanup.Run(failures, session.Dispose);
                RuntimeSessionCleanup.Run(failures, () =>
                {
                    if (ReferenceEquals(RuntimeSessionWorldBinding.GetAttachedContextForTests(session.World), session))
                        Assert.Fail($"Runtime session {session.Label} remained bound to its World.");
                    foreach (var live in RuntimeSessionDirectory.Capture())
                    {
                        if (live.SessionId == session.SessionId)
                            Assert.Fail($"Runtime session {session.Label} remained in the live directory.");
                    }
                });
                if (session.World.IsCreated)
                    RuntimeSessionCleanup.Run(failures, session.World.Dispose);
            }
            _sessions.Clear();
            RuntimeSessionCleanup.Run(failures, _content.Dispose);
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }
    }
}
