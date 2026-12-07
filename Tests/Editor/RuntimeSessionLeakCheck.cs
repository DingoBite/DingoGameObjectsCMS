using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using Unity.Entities;
using UnityEngine.TestRunner;

[assembly: TestRunCallback(typeof(RuntimeSessionLeakCheck))]

namespace DingoGameObjectsCMS.Tests.Fixtures
{
    public sealed class RuntimeSessionLeakCheck : ITestRunCallback
    {
        private readonly Dictionary<string, Snapshot> _before = new();

        public void RunStarted(ITest testsToRun) => _before.Clear();

        public void RunFinished(ITestResult testResults) => _before.Clear();

        public void TestStarted(ITest test)
        {
            if (test.IsSuite)
                return;

            var snapshot = new Snapshot();
            foreach (var info in RuntimeSessionDirectory.Capture())
                snapshot.SessionIds.Add(info.SessionId);
            foreach (var world in World.All)
                snapshot.Worlds.Add(world);
            _before.Add(test.Id, snapshot);
        }

        public void TestFinished(ITestResult result)
        {
            if (!_before.Remove(result.Test.Id, out var before))
                return;

            var leaked = new Dictionary<ulong, string>();
            foreach (var info in RuntimeSessionDirectory.Capture())
            {
                if (!before.SessionIds.Contains(info.SessionId))
                    leaked[info.SessionId] = info.Label ?? info.World?.Name ?? "(unlabelled session)";
            }

            var attached = new List<(World World, RuntimeSessionContext Session)>();
            foreach (var world in World.All)
            {
                var session = RuntimeSessionWorldBinding.GetAttachedContextForTests(world);
                if (session is not { SessionId: > 0 } || before.SessionIds.Contains(session.SessionId))
                    continue;
                leaked[session.SessionId] = session.Label ?? world.Name;
                attached.Add((world, session));
            }

            if (leaked.Count == 0)
                return;

            var failures = new List<Exception>();
            foreach (var (world, session) in attached)
            {
                RuntimeSessionCleanup.Run(failures, session.Dispose);
                if (!before.Worlds.Contains(world) && world.IsCreated)
                    RuntimeSessionCleanup.Run(failures, world.Dispose);
            }

            var descriptions = string.Join(", ", leaked.Select(entry => $"{entry.Value} ({entry.Key})"));
            var diagnostics = string.Join("\n", failures.Select(error => error.ToString()));
            var message = $"Runtime session leak in '{result.Test.FullName}': {descriptions}.";
            if (!string.IsNullOrEmpty(diagnostics))
                message += "\n" + diagnostics;
            if (!string.IsNullOrEmpty(result.Message))
                message += "\n" + result.Message;
            ((TestResult)result).SetResult(ResultState.Failure, message, result.StackTrace);
        }

        private sealed class Snapshot
        {
            public readonly HashSet<ulong> SessionIds = new();
            public readonly HashSet<World> Worlds = new();
        }
    }

    public class RuntimeSessionLeakDetectorSelfTests
    {
        [Test, Explicit, Category("A8LeakDetector")]
        public void A8_1_ExpectedLeakNamesThisTest()
        {
            var scope = new RuntimeSessionTestScope(label: "A8 intentionally leaked context");
            scope.Session.Closed += session => scope.Dispose();
        }

        [Test, Explicit, Category("A8LeakDetector")]
        public void A8_2_NeighborStartsWithEmptyDirectory()
        {
            Assert.That(RuntimeSessionDirectory.Capture(), Is.Empty);
            using var scope = new RuntimeSessionTestScope(label: "A8 clean neighbor");
            Assert.That(scope.Life.IsCurrent, Is.True);
        }
    }
}
