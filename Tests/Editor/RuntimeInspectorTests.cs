using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeInspectorTests
    {
        private sealed class CountingAction : IRuntimeInspectorAction
        {
            public string Operation => "fixture.count";
            public int Requests;
            public JObject Describe(RuntimeStore store, GameRuntimeObject target) => new();
            public JObject Request(RuntimeStore store, GameRuntimeObject target, JObject request)
            {
                Requests++;
                return new JObject { ["ok"] = true };
            }
        }

        [Test]
        public void RetiredLifeReleasesItsFeaturesAndRefusesToRecreateThem()
        {
            using var scope = new RuntimeSessionTestScope();
            var life = scope.Life;
            var feature = life.GetOrCreateFeature(static _ => new object());
            var placements = life.GetPlacements();
            var inspection = life.GetInspection();
            Assert.That(life.FindFeature<object>(), Is.SameAs(feature));

            scope.Session.BeginLife();

            Assert.That(life.FindFeature<object>(), Is.Null);
            Assert.That(life.FindFeature<RuntimePlacementRegistry>(), Is.Null);
            Assert.That(life.FindFeature<RuntimeInspectionSession>(), Is.Null);
            Assert.Throws<InvalidOperationException>(() => life.GetOrCreateFeature(static _ => new object()));
            Assert.Throws<InvalidOperationException>(() => life.GetInspection());
            Assert.That(inspection.Register(new CountingAction()), Is.False);
            Assert.That(placements.BindingCount, Is.Zero);
            Assert.That(life.GetPlacements().ScopeCount, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => life.GetPlacements().OpenScope("retired"));
            Assert.That(scope.Life.GetOrCreateFeature(static _ => new object()), Is.Not.SameAs(feature));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClosedInspectionOwnerCannotObserveOrDispatchAfterDisposeOrLifeReplacement(bool replaceLife)
        {
            using var scope = new RuntimeSessionTestScope();
            var retired = scope.Life.GetInspection();
            var store = scope.Session.Stores.GetOrAddRuntimeStore("retained-inspector");
            var target = store.Create();
            var action = new CountingAction();
            Assert.That(retired.Register(action), Is.True);
            Assert.That(retired.StartHistory(store, "old"), Is.True);
            store.FlushToQuiescence();
            Assert.That(retired.History(store, 0, null).Value<int>("retained"), Is.GreaterThan(0));
            Assert.That(retired.Request(action.Operation, store, target, new JObject()).Value<bool>("ok"), Is.True);
            if (replaceLife)
                scope.Session.BeginLife();
            else
                retired.Dispose();

            var current = scope.Session.Stores.GetOrAddRuntimeStore("retained-inspector");
            var currentTarget = current.Create();
            Assert.That(retired.StartHistory(current, "late"), Is.False);
            Assert.That(retired.Register(action), Is.False);
            retired.ReadServerReplication = (_, _) => new JObject();
            retired.ReadClientReplication = (_, _) => new JObject();
            Assert.That(retired.ReadServerReplication, Is.Null);
            Assert.That(retired.ReadClientReplication, Is.Null);
            Assert.That(retired.Actions(current, currentTarget, new JObject()), Is.Empty);
            Assert.That(retired.Request(action.Operation, current, currentTarget, new JObject()).Value<string>("reason"), Is.EqualTo("action-unavailable"));
            Assert.That(action.Requests, Is.EqualTo(1));
            Assert.That(retired.History(store, 0, null).Value<bool>("enabled"), Is.False);
            Assert.That(retired.History(current, 0, null).Value<bool>("enabled"), Is.False);
            if (replaceLife)
            {
                var successor = scope.Life.GetInspection();
                Assert.That(successor.StartHistory(current, "late"), Is.True);
                Assert.That(successor.Register(action), Is.True);
                retired.StopHistory(current, "late");
                retired.Unregister(action);
                retired.Dispose();
                current.FlushToQuiescence();
                Assert.That(successor.History(current, 0, null).Value<int>("retained"), Is.GreaterThan(0));
                Assert.That(successor.Request(action.Operation, current, currentTarget, new JObject()).Value<bool>("ok"), Is.True);
            }
            retired.Dispose();
        }

        [Test]
        public void CapturedInspectionIdentityFencesReusedProcessLocalAddress()
        {
            using var scope = new RuntimeSessionTestScope();
            var peer = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("restart-address");
            store.FlushToQuiescence();
            var target = RuntimeInspector.Read("stores", new JObject { ["sessionId"] = scope.Session.SessionId, ["lifeGeneration"] = scope.Life.LifeGeneration })["rows"].OfType<JObject>().Single();
            Assert.That(target.Value<string>("inspectionSessionId"), Is.EqualTo(scope.Session.InspectionSessionId));
            Assert.That(RuntimeInspector.Read("replication", target).Value<bool>("ok"), Is.True);
            target["inspectionSessionId"] = peer.InspectionSessionId;
            Assert.That(RuntimeInspector.Read("replication", target).Value<string>("reason"), Is.EqualTo("session-unavailable"));
        }

        [Test]
        public void ObjectTreeAndLockMatchOwnerAndStalePagesNeverReadReplacement()
        {
            using var scope = new RuntimeSessionTestScope();
            var peer = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("inspect");
            var parent = store.Create();
            var child = store.CreateChild(parent.InstanceId);
            var address = Selector(scope.Life, store);
            address["objectId"] = child.InstanceId;
            address["objectGuid"] = child.GUID.ToString();
            Assert.That(RuntimeInspector.Read("tree", address).Value<string>("reason"), Is.EqualTo("publication-pending"));
            store.FlushToQuiescence();
            var completed = store.DirtyPublishVersion;
            address["expectedPublication"] = completed;
            var sessions = (JArray)RuntimeInspector.Read("sessions", new JObject())["rows"];
            Assert.That(sessions.Select(row => row.Value<ulong>("sessionId")), Does.Contain(peer.SessionId));
            var tree = RuntimeInspector.Read("tree", address);
            Assert.That(tree.Value<bool>("ok"), Is.True, tree.ToString());
            Assert.That(tree["rows"].Single(row => row.Value<long>("id") == child.InstanceId).Value<long>("parentId"), Is.EqualTo(parent.InstanceId));
            address["knownPublication"] = completed;
            var unchanged = RuntimeInspector.Read("tree", address);
            Assert.That(unchanged.Value<bool>("unchanged"), Is.True);
            Assert.That(unchanged["rows"], Is.Null);
            var card = RuntimeInspector.Read("object", address);
            Assert.That(card.Value<string>("guid"), Is.EqualTo(child.GUID.ToString()));
            Assert.That(card["placements"], Is.Empty);
            Assert.That(card.Value<string>("placementReason"), Is.EqualTo("no-registered-placement"));
            Assert.That(card.Value<string>("sourceKeyReason"), Is.EqualTo("no-source-definition"));
            Assert.That(card.Value<string>("effectiveKeyReason"), Is.EqualTo("no-materialized-asset"));
            Assert.That(card.Value<ulong>("publicationVersion"), Is.EqualTo(completed));
            Assert.That(RuntimeInspector.Read("lock", address)["modules"].Count(), Is.EqualTo(scope.Session.Content.LibraryLock.Mods.Count));
            Assert.That(RuntimeInspector.Read("replication", address).Value<string>("state"), Is.EqualTo("offline"));
            Assert.That(store.DirtyPublishVersion, Is.EqualTo(completed));
            store.Create();
            store.FlushToQuiescence();
            Assert.That(RuntimeInspector.Read("tree", address).Value<string>("reason"), Is.EqualTo("publication-changed"));
            scope.Session.BeginLife();
            Assert.That(RuntimeInspector.Read("object", address).Value<string>("reason"), Is.EqualTo("life-unavailable"));
        }

        [Test]
        public void HistoryKeepsCompleteBatchesAndLeasesAcrossConsumersAndCutsAtCapacity()
        {
            using var scope = new RuntimeSessionTestScope();
            var store = scope.Session.Stores.GetOrAddRuntimeStore("history");
            store.FlushToQuiescence();
            var address = Selector(scope.Life, store);
            Assert.That(RuntimeInspector.Read("history", address).Value<bool>("enabled"), Is.False);
            address["consumerId"] = "window:first";
            Assert.That(RuntimeInspector.Execute("history.start", address).Value<bool>("ok"), Is.True);
            address["consumerId"] = "mcp:reader";
            Assert.That(RuntimeInspector.Execute("history.start", address).Value<bool>("ok"), Is.True);
            var target = store.Create();
            var neighbor = store.Create();
            store.FlushToQuiescence();
            var first = RuntimeInspector.Read("history", address)["rows"].Last;
            Assert.That(first.Value<string>("lane"), Is.EqualTo("ordinary"));
            Assert.That(first["changes"].Select(row => row.Value<long>("id")), Does.Contain(target.InstanceId));
            Assert.That(first["changes"].Select(row => row.Value<long>("id")), Does.Contain(neighbor.InstanceId));
            var changes = new[] { new ObjectComponentDirty(target.InstanceId, new ComponentDirty(17)) };
            for (var i = 0; i <= RuntimeInspectionHistory.CAPACITY; i++)
            {
                using var local = new RuntimeStoreLocalPublication(store, changes);
                local.Advance();
                if (i == 0)
                    Assert.That(RuntimeInspector.Read("tree", address).Value<string>("reason"), Is.EqualTo("publication-pending"));
                local.Notify();
            }
            var result = RuntimeInspector.Read("history", address);
            Assert.That(result.Value<bool>("truncated"), Is.True);
            Assert.That(result.Value<int>("retained"), Is.EqualTo(RuntimeInspectionHistory.CAPACITY));
            Assert.That(result["rows"].Last.Value<ulong>("version"), Is.EqualTo(store.DirtyPublishVersion));
            Assert.That(result["rows"].Last.Value<string>("lane"), Is.EqualTo("local"));
            Assert.That(result["rows"].Last["changes"].Single().Value<uint>("componentTypeId"), Is.EqualTo(17u));
            RuntimeInspector.Execute("history.stop", address);
            Assert.That(RuntimeInspector.Read("history", address).Value<bool>("enabled"), Is.True);
            address["consumerId"] = "window:first";
            RuntimeInspector.Execute("history.stop", address);
            Assert.That(RuntimeInspector.Read("history", address).Value<int>("retained"), Is.Zero);
        }

        [Test]
        public void HistoryMatchesOwnerBatchesIncludingLateMutationPeerNoiseAndEviction()
        {
            using var types = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
            {
                Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
                Types = new List<Entry> { new() { Id = 1, RuntimeType = typeof(ObservationValue_GRC) } }
            });
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var peer = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var store = scope.Session.Stores.GetOrAddRuntimeStore("history-diff");
            var other = peer.Stores.GetOrAddRuntimeStore("history-diff");
            var parent = store.Create();
            store.CreateChild(parent.InstanceId);
            var target = store.Create();
            target.AddOrReplace(new ObservationValue_GRC());
            var late = store.Create();
            late.AddOrReplace(new ObservationValue_GRC());
            store.FlushToQuiescence();
            var start = store.DirtyPublishVersion;
            var address = Selector(scope.Life, store);
            address["consumerId"] = "owner-diff";
            address["afterVersion"] = start;
            Assert.That(RuntimeInspector.Execute("history.start", address).Value<bool>("ok"), Is.True);
            var owner = new List<RuntimeStoreCollectionPublication>();
            using var sink = store.ObserveCollectionChanges(batch =>
            {
                owner.Add(batch);
                if (batch.Publication.Version == start + 1)
                    store.TakeRW(late.InstanceId).TakeRW<ObservationValue_GRC>().Value++;
            });

            Assert.That(store.AttachChild(parent.InstanceId, target.InstanceId), Is.True);
            Assert.That(store.MoveChild(parent.InstanceId, target.InstanceId, 0), Is.True);
            store.TakeRW(target.InstanceId).Remove<ObservationValue_GRC>();
            var spawned = store.Create();
            spawned.AddOrReplace(new ObservationValue_GRC());
            Assert.That(store.FlushToQuiescence(), Is.EqualTo(2));
            Assert.That(owner[0].Changes.Any(c => c.Id == late.InstanceId), Is.False);
            Assert.That(owner[1].Changes.Single().Id, Is.EqualTo(late.InstanceId));
            store.Remove(spawned.InstanceId);
            store.FlushToQuiescence();
            var first = RuntimeInspector.Read("history", address);
            Assert.That(first.Value<bool>("truncated"), Is.False);
            Assert.That(JToken.DeepEquals(OwnerRows(owner), first["rows"]), Is.True);
            var kinds = owner.SelectMany(batch => batch.Changes).Select(c => c.Kind).Distinct();
            Assert.That(kinds, Is.EquivalentTo(Enum.GetValues(typeof(RuntimeStoreCollectionChangeKind))));
            TestContext.Out.WriteLine(new JObject { ["address"] = address.DeepClone(), ["ownerOrdinary"] = OwnerRows(owner), ["inspectionOrdinary"] = first });

            using (var peerSink = other.ObserveCollectionChanges(batch => Assert.That(batch.Store, Is.SameAs(other))))
            {
                other.Create();
                other.FlushToQuiescence();
            }
            Assert.That(JToken.DeepEquals(first, RuntimeInspector.Read("history", address)), Is.True);
            var changes = new[] { new ObjectComponentDirty(late.InstanceId, new ComponentDirty(1)) };
            for (var index = 0; index < RuntimeInspectionHistory.CAPACITY + 1; index++)
            {
                using var local = new RuntimeStoreLocalPublication(store, changes);
                local.Advance();
                local.Notify();
            }
            var result = RuntimeInspector.Read("history", address);
            var evicted = owner.Count - RuntimeInspectionHistory.CAPACITY;
            var retained = OwnerRows(owner.Skip(evicted));
            Assert.That(result.Value<bool>("truncated"), Is.True);
            Assert.That(result.Value<ulong>("unavailableThrough"), Is.EqualTo(owner[evicted - 1].Publication.Version));
            Assert.That(JToken.DeepEquals(retained, result["rows"]), Is.True);
            TestContext.Out.WriteLine(new JObject { ["ownerRetained"] = retained, ["inspectionRetained"] = result });
            RuntimeInspector.Execute("history.stop", address);
            var stopped = RuntimeInspector.Read("history", address);
            store.Create();
            store.FlushToQuiescence();
            Assert.That(RuntimeInspector.Read("history", address).Value<bool>("enabled"), Is.False);
            Assert.That(stopped.Value<int>("retained"), Is.Zero);
            scope.Session.BeginLife();
            Assert.That(RuntimeInspector.Read("history", address).Value<string>("reason"), Is.EqualTo("life-unavailable"));
        }

        private static JArray OwnerRows(IEnumerable<RuntimeStoreCollectionPublication> batches) =>
            new(batches.Select(batch => new JObject
            {
                ["version"] = batch.Publication.Version, ["kinds"] = batch.Publication.Kinds.ToString(),
                ["lane"] = batch.Publication.IsLocalPublication ? "local" : "ordinary",
                ["changes"] = new JArray(batch.Changes.Select(change => new JObject
                {
                    ["id"] = change.Id, ["kind"] = change.Kind.ToString(), ["componentTypeId"] = change.ComponentTypeId
                }))
            }));

        private static JObject Selector(RuntimeSessionLife life, RuntimeStore store) => new()
        {
            ["sessionId"] = life.Context.SessionId, ["lifeGeneration"] = life.LifeGeneration, ["storeId"] = store.Id.ToString(),
            ["realm"] = store.Realm.ToString(), ["epoch"] = store.Epoch, ["storeGeneration"] = store.StoreGeneration
        };
    }
}
