using System;
using System.Collections;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [RuntimePlacementPolicy("fixture.body")]
    public class FixturePlacementSpawner : IRuntimePlacementSpawner
    {
        public RuntimeStore Store;
        public int Created;
        public int Released;
        public bool Fail;
        public bool InvalidReceipt;
        public bool Local;

        public bool TryPrepare(RuntimePlacementRequest request, out RuntimePlacementSource source, out string reason)
        {
            reason = null;
            if (Fail)
            {
                reason = "Fixture refused required placement";
                source = default;
                return false;
            }
            if (Local || request.Life.Context.Role == RuntimeExecutionRole.ClientReplica)
            {
                source = Local ? RuntimePlacementSource.Local : RuntimePlacementSource.Pending;
                return true;
            }
            var store = Store;
            var target = store.Create();
            Created++;
            source = new RuntimePlacementSource(store, InvalidReceipt ? long.MaxValue : target.InstanceId, RuntimePlacementOwnership.Created, release: () =>
            {
                Released++;
                if (!store.Retired && store.TryTakeRO(target.InstanceId, out var current) && ReferenceEquals(target, current))
                    store.Remove(target.InstanceId);
            });
            return true;
        }
    }

    [RuntimePlacementPolicy("fixture.projection")]
    public class FixturePlacementProjection { }

    public class RuntimePlacementRegistryTests
    {
        private const string COMPOSITION = "fixture/gameplay-level";
        private const string PLACEMENT_A = "level:1001";
        private const string PLACEMENT_B = "level:1002";

        [UnityTest]
        public IEnumerator AdditiveAreasRepeatUnloadAndTwoSessionsResolveOnlyTheirExactTargets()
        {
            yield return new EnterPlayMode();
            using (var world = new RuntimeSessionTestScope())
                yield return CheckAdditiveAreas(world);
            yield return new ExitPlayMode();
        }

        private static IEnumerator CheckAdditiveAreas(RuntimeSessionTestScope world)
        {
            var peer = world.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var registry = world.Life.GetPlacements();
            var local = new FixturePlacementSpawner { Store = world.Session.Stores.GetOrAddRuntimeStore("actors") };
            var remote = new FixturePlacementSpawner { Store = peer.Stores.GetOrAddRuntimeStore("actors") };
            var firstScene = SceneManager.CreateScene("A06-first");
            var secondScene = SceneManager.CreateScene("A06-second");
            Scene newFirst = default;
            try
            {
                var firstRoot = MoveToScene("first", firstScene);
                var secondRoot = MoveToScene("second", secondScene);
                var otherView = MoveToScene("first-b", firstScene);
                var peerView = MoveToScene("peer-first", secondScene);
                using var first = registry.OpenScope(COMPOSITION);
                using var second = registry.OpenScope(COMPOSITION);
                using var otherSession = peer.CurrentLife.GetPlacements().OpenScope(COMPOSITION);
                Assert.That(first.TryPrepare(PLACEMENT_A, firstRoot, local, out var a, out var failure), Is.True, failure);
                Assert.That(first.TryPrepare(PLACEMENT_B, otherView, local, out var b, out failure), Is.True, failure);
                Assert.That(first.TryPrepare(PLACEMENT_A, firstRoot, local, out var repeat, out failure), Is.True, failure);
                Assert.That(repeat, Is.SameAs(a));
                Assert.That(first.TryPrepare(PLACEMENT_A, secondRoot, local, out _, out failure), Is.False);
                Assert.That(failure, Does.Contain(PLACEMENT_A));
                Assert.That(second.TryPrepare(PLACEMENT_A, secondRoot, local, out var neighbor, out failure), Is.True, failure);
                Assert.That(otherSession.TryPrepare(PLACEMENT_A, peerView, remote, out var independent, out failure), Is.True, failure);
                Assert.That(local.Created, Is.EqualTo(3));
                Assert.That(remote.Created, Is.EqualTo(1));
                Assert.That(independent.Source.ObjectId, Is.EqualTo(a.Source.ObjectId));
                Assert.That(registry.TryResolve(independent.Address, out _), Is.False);
                Assert.That(registry.Find(remote.Store, independent.Source.ObjectId), Is.Empty);
                Assert.That(first.TryBind<FixturePlacementProjection>(PLACEMENT_A, firstRoot, new RuntimePlacementSource(a.Source.Store, a.Source.ObjectId, RuntimePlacementOwnership.Borrowed, "floor:2"), out var projection, out failure), Is.True, failure);
                Assert.That(registry.Find(a.Source.Store, a.Source.ObjectId), Is.EquivalentTo(new[] { a, projection }));
                Assert.That(registry.Find(firstRoot), Is.EquivalentTo(new[] { a, projection }));
                Assert.That(registry.Find(b.Source.Store, b.Source.ObjectId), Is.EqualTo(new[] { b }));
                Assert.That(registry.TryResolve(a.Address, out var found), Is.True);
                Assert.That(found, Is.SameAs(a));
                Assert.That(projection.Source.ElementId, Is.EqualTo("floor:2"));
                var oldAddress = a.Address;
                first.Dispose();
                Assert.That(local.Released, Is.EqualTo(2));
                Assert.That(registry.Find(firstRoot), Is.Empty);
                yield return SceneManager.UnloadSceneAsync(firstScene);
                Assert.That(firstScene.IsValid() && firstScene.isLoaded, Is.False);
                Assert.That(peer.CurrentLife.GetPlacements().Find(peerView), Is.EqualTo(new[] { independent }));
                Assert.That(neighbor.IsCurrent, Is.True);
                Assert.That(registry.TryResolve(oldAddress, out _), Is.False);
                using var reloaded = registry.OpenScope(COMPOSITION);
                newFirst = SceneManager.CreateScene("A06-first");
                var reloadedView = MoveToScene("first", newFirst);
                Assert.That(reloaded.TryPrepare(PLACEMENT_A, reloadedView, local, out var replacement, out failure), Is.True, failure);
                Assert.That(replacement.Address.AuthoredId, Is.EqualTo(oldAddress.AuthoredId));
                Assert.That(replacement.Address.ScopeId, Is.Not.EqualTo(oldAddress.ScopeId));
                a.Dispose();
                Assert.That(replacement.IsCurrent, Is.True);
                TestContext.Out.WriteLine($"A06/A08 session={oldAddress.SessionId} life={oldAddress.LifeGeneration} oldScope={oldAddress.ScopeId} newScope={replacement.Address.ScopeId} peerSession={independent.Address.SessionId}; created={local.Created} released={local.Released}");
                world.Session.BeginLife();
                Assert.That(registry.BindingCount, Is.Zero);
                Assert.That(registry.ScopeCount, Is.Zero);
                Assert.That(local.Released, Is.EqualTo(local.Created));
                Assert.That(independent.IsCurrent, Is.True);
            }
            finally
            {
                if (firstScene.IsValid() && firstScene.isLoaded)
                    SceneManager.UnloadSceneAsync(firstScene);
                if (secondScene.IsValid() && secondScene.isLoaded)
                    SceneManager.UnloadSceneAsync(secondScene);
                if (newFirst.IsValid() && newFirst.isLoaded)
                    SceneManager.UnloadSceneAsync(newFirst);
            }
            yield return null;
        }

        [Test]
        public void FailedGroupRollsBackOnlyNewResourcesAndRetryKeepsBorrowedObject()
        {
            using var world = new RuntimeSessionTestScope();
            var store = world.Session.Stores.GetOrAddRuntimeStore("actors");
            var owner = new FixturePlacementSpawner { Store = store };
            var foreign = store.Create();
            using var scope = world.Life.GetPlacements().OpenScope(COMPOSITION);
            Assert.That(scope.TryBind<FixturePlacementProjection>("external", null, new RuntimePlacementSource(store, foreign.InstanceId, RuntimePlacementOwnership.Borrowed), out var external, out var failure), Is.True, failure);
            Assert.That(scope.TryPrepare("previous", null, owner, out var previous, out failure), Is.True, failure);
            var before = store.Entries.Count;
            using (var abandoned = scope.BeginPreparation())
            {
                Assert.That(abandoned.TryPrepare("previous", null, owner, out _, out failure), Is.True, failure);
                Assert.That(abandoned.TryPrepare(PLACEMENT_A, null, owner, out var first, out failure), Is.True, failure);
                owner.Fail = true;
                Assert.That(abandoned.TryPrepare(PLACEMENT_B, null, owner, out _, out failure), Is.False);
                Assert.That(failure, Does.Contain(PLACEMENT_B).And.Contain("refused"));
                Assert.That(first.IsCurrent, Is.False);
                Assert.That(abandoned.Commit(), Is.False);
            }
            Assert.That(scope.Count, Is.EqualTo(2));
            Assert.That(store.Entries.Count, Is.EqualTo(before));
            Assert.That(previous.IsCurrent && external.IsCurrent, Is.True);
            owner.Fail = false;
            using (var success = scope.BeginPreparation())
            {
                Assert.That(success.TryPrepare(PLACEMENT_A, null, owner, out _, out failure), Is.True, failure);
                Assert.That(success.TryPrepare(PLACEMENT_B, null, owner, out _, out failure), Is.True, failure);
                Assert.That(success.Commit(), Is.True);
            }
            TestContext.Out.WriteLine($"A07 before={before} ready={scope.Count} created={owner.Created} rollbackReleases={owner.Released}");
            scope.Dispose();
            external.Dispose();
            Assert.That(owner.Released, Is.EqualTo(owner.Created));
            Assert.That(store.TryTakeRO(foreign.InstanceId, out var remaining), Is.True);
            Assert.That(remaining, Is.SameAs(foreign));
        }

        [Test]
        public void InvalidReceiptCompensatesDomainCreationBeforePublishingEitherIndex()
        {
            using var world = new RuntimeSessionTestScope();
            var store = world.Session.Stores.GetOrAddRuntimeStore("actors");
            using var scope = world.Life.GetPlacements().OpenScope(COMPOSITION);
            var owner = new FixturePlacementSpawner { Store = store, InvalidReceipt = true };
            var before = store.Entries.Count;
            Assert.That(scope.TryPrepare(PLACEMENT_A, null, owner, out var rejected, out var reason), Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(reason, Does.Contain(PLACEMENT_A).And.Contain("unavailable"));
            Assert.That(scope.Count, Is.Zero);
            Assert.That(scope.Registry.BindingCount, Is.Zero);
            Assert.That(store.Entries.Count, Is.EqualTo(before));
            Assert.That((owner.Created, owner.Released), Is.EqualTo((1, 1)));
            owner.InvalidReceipt = false;
            Assert.That(scope.TryPrepare(PLACEMENT_A, null, owner, out var current, out reason), Is.True, reason);
            Assert.That(current.IsCurrent, Is.True);
            Assert.That(scope.Registry.Find(store, current.Source.ObjectId), Is.EqualTo(new[] { current }));
            TestContext.Out.WriteLine($"A07 rejected receipt: prior={before}, compensation=1; retry={current.Address.BindingId}, created={owner.Created}, released={owner.Released}.");
        }

        [Test]
        public void RestoreRebindsTheKnownGuidToAnExistingObjectWithoutSpawning()
        {
            using var world = new RuntimeSessionTestScope();
            var session = world.Session;
            var oldLife = session.CurrentLife;
            var oldStore = session.Stores.GetOrAddRuntimeStore("actors");
            var identity = Hash128.Parse("139176953f5e400c8ae01644447286fd");
            var input = new GameAssetInstance(identity, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null);
            var original = oldStore.Spawn(input, session.Content.LibraryLock, session.Content.Templates);
            using var oldScope = oldLife.GetPlacements().OpenScope(COMPOSITION);
            Assert.That(oldScope.TryBind<FixturePlacementProjection>(PLACEMENT_A, null, new RuntimePlacementSource(oldStore, original.InstanceId, RuntimePlacementOwnership.Borrowed), out var old, out var failure), Is.True, failure);
            var oldHandle = old.StoreHandle;
            var restored = session.Stores.PrepareRestoreStore(oldStore.Id, oldStore.Realm);
            var restoredSource = restored.Spawn(original.InstanceId, input, session.Content.LibraryLock, session.Content.Templates);
            session.Stores.FinalizeRestoredSnapshot(restored, 17UL);
            session.Stores.PublishPreparedRestoreStores(new[] { restored }, null, replaceRealm: true, beginNewLife: true);
            var before = restored.Entries.Count;
            Assert.That(restored.TryTakeRO(identity, out var byGuid), Is.True);
            Assert.That(byGuid, Is.SameAs(restoredSource));
            Assert.That(byGuid, Is.Not.SameAs(original));
            using var current = session.CurrentLife.GetPlacements().OpenScope(COMPOSITION);
            Assert.That(current.TryBind<FixturePlacementProjection>(PLACEMENT_A, null, new RuntimePlacementSource(restored, byGuid.InstanceId, RuntimePlacementOwnership.Borrowed), out var binding, out failure), Is.True, failure);
            Assert.That(oldHandle.TryResolve(session, out _), Is.False);
            Assert.That(current.Registry.TryResolve(old.Address, out _), Is.False);
            Assert.That(current.Registry.TryResolve(binding.Address, out var forward), Is.True);
            Assert.That(forward, Is.SameAs(binding));
            Assert.That(current.Registry.Find(restored, byGuid.InstanceId), Is.EqualTo(new[] { binding }));
            Assert.That(restored.Entries.Count, Is.EqualTo(before));
            TestContext.Out.WriteLine($"A06 restore GUID={identity} priorLife={old.Address.LifeGeneration} life={binding.Address.LifeGeneration} GRO={binding.Source.ObjectId} extraGRO={restored.Entries.Count - before}");
        }

        [Test]
        public void ReplicaWaitsForPublishedSourceAndLocalPolicyCreatesNoObject()
        {
            using var world = new RuntimeSessionTestScope();
            var replica = world.AddPeer(RuntimeExecutionRole.ClientReplica);
            using var scope = replica.CurrentLife.GetPlacements().OpenScope(COMPOSITION);
            var spawner = new FixturePlacementSpawner();
            Assert.That(scope.TryPrepare(PLACEMENT_A, null, spawner, out var pending, out var failure), Is.True, failure);
            Assert.That(pending.Source.Ownership, Is.EqualTo(RuntimePlacementOwnership.Pending));
            spawner.Local = true;
            Assert.That(scope.TryPrepare(PLACEMENT_B, null, spawner, out var decoration, out failure), Is.True, failure);
            Assert.That(decoration.Source.Ownership, Is.EqualTo(RuntimePlacementOwnership.Local));
            Assert.That(spawner.Created, Is.Zero);
            var foreign = world.Session.Stores.GetOrAddRuntimeStore("actors");
            var source = foreign.Create();
            Assert.That(pending.TryAttach(new RuntimePlacementSource(foreign, source.InstanceId, RuntimePlacementOwnership.Borrowed), out failure), Is.False);
            Assert.That(pending.Source.Ownership, Is.EqualTo(RuntimePlacementOwnership.Pending));
            var store = replica.Stores.PrepareReplicaStore(foreign.Id, foreign.StoreGeneration);
            var input = new GameAssetInstance(source.GUID, new GameAssetReference(RuntimeSessionTestContent.AssetKey), null);
            var received = store.Spawn(source.InstanceId, input, replica.Content.LibraryLock, replica.Content.Templates);
            replica.Stores.PublishPreparedReplicaStore(store, StoreNetDir.None);
            Assert.That(pending.TryAttach(new RuntimePlacementSource(store, received.InstanceId, RuntimePlacementOwnership.Borrowed), out failure), Is.True, failure);
            Assert.That(scope.Registry.Find(store, received.InstanceId), Is.EqualTo(new[] { pending }));
            Assert.That(scope.Registry.TryResolve(pending.Address, out var current), Is.True);
            Assert.That(current.Source.Ownership, Is.EqualTo(RuntimePlacementOwnership.Borrowed));
            pending.Dispose();
            Assert.That(scope.Registry.Find(store, received.InstanceId), Is.Empty);
            Assert.That(store.TryTakeRO(received.InstanceId, out _), Is.True);
            Assert.That(spawner.Created, Is.Zero);
            Assert.That(spawner.Released, Is.Zero);
            TestContext.Out.WriteLine($"A08 replica={replica.SessionId} life={scope.Life.LifeGeneration} received={received.InstanceId}; localCreated={spawner.Created}; borrowedReleases={spawner.Released}");
        }

        private static GameObject MoveToScene(string name, Scene scene)
        {
            var root = new GameObject(name);
            SceneManager.MoveGameObjectToScene(root, scene);
            return root;
        }
    }
}
