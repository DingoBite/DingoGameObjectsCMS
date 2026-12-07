using System.Linq;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Tests.Fixtures;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [RuntimePlacementPolicy("inspector-level-element")]
    public class RuntimeInspectorSelectionTests
    {
        [Test]
        public void WindowUsesIndexedHierarchySelectionAndRetiredPlacementCannotSelectItsSuccessor()
        {
            using var fixture = new RuntimeSessionTestScope();
            var store = fixture.Session.Stores.GetOrAddRuntimeStore("selection");
            var owner = store.Create();
            store.FlushToQuiescence();
            var a = new GameObject("Same name");
            var aRoot = new GameObject("Authored root");
            var authoring = aRoot.AddComponent<GameAssetAuthoring>();
            a.transform.SetParent(aRoot.transform);
            var b = new GameObject("Same name");
            var selectedBefore = Selection.activeObject;
            var inspector = new EntityInspectorTarget();
            try
            {
                using var first = fixture.Life.GetPlacements().OpenScope("shared-level");
                using var second = fixture.Life.GetPlacements().OpenScope("shared-level");
                Assert.That(first.TryBind<RuntimeInspectorSelectionTests>("same-authored-id", a, new RuntimePlacementSource(store, owner.InstanceId, RuntimePlacementOwnership.Borrowed, "floor-1"), out _, out var reason, authoring), Is.True, reason);
                Assert.That(second.TryBind<RuntimeInspectorSelectionTests>("same-authored-id", b, new RuntimePlacementSource(store, owner.InstanceId, RuntimePlacementOwnership.Borrowed, "floor-2"), out _, out reason), Is.True, reason);
                var selectedA = (JObject)RuntimeInspector.Find(a).Single();
                Assert.That(RuntimeInspector.Find(aRoot), Is.Empty);
                Assert.That(JToken.DeepEquals(RuntimeInspector.FindAuthoring(aRoot).Single(), selectedA), Is.True);
                var selectedB = (JObject)RuntimeInspector.Find(b).Single();
                inspector.OpenMatch(selectedA);
                Assert.That(JToken.DeepEquals(inspector.ReadSelectedCard(), RuntimeInspector.Read("object", (JObject)selectedA["address"])), Is.True);
                Assert.That(inspector.ReadSelectedCard()["placements"].Count(), Is.EqualTo(2));
                var unityCard = RuntimeInspector.ReadUnityObject((JObject)selectedA["address"], out var snapshot);
                Assert.That(unityCard.Value<bool>("ok"), Is.True);
                Assert.That(unityCard["components"], Is.Null);
                Assert.That(snapshot.Value, Is.SameAs(owner));
                Assert.That(JToken.DeepEquals(unityCard["placements"], inspector.ReadSelectedCard()["placements"]), Is.True);
                Assert.That(inspector.SelectPlacement((JObject)selectedB["placement"]), Is.True);
                Assert.That(Selection.activeGameObject, Is.SameAs(b));
                second.Dispose();
                Assert.That(inspector.ReadSelectedCard().Value<string>("reason"), Is.EqualTo("placement-unavailable"));
                Assert.That(inspector.SelectPlacement((JObject)selectedB["placement"]), Is.False);
                inspector.OpenMatch(selectedA);
                Assert.That(inspector.SelectPlacement((JObject)selectedA["placement"]), Is.True);
                Assert.That(Selection.activeGameObject, Is.SameAs(aRoot));
                Assert.That(RuntimeInspectorSelection.PreferredMatch(aRoot)?["placement"], Is.EqualTo(selectedA["placement"]));
                Assert.That(inspector.ReadSelectedCard()["placements"].Count(), Is.EqualTo(1));
                first.Dispose();
                Assert.That(RuntimeInspector.FindAuthoring(aRoot), Is.Empty);
                Assert.That(store.TryTakeRO(owner.InstanceId, out _), Is.True);
            }
            finally
            {
                Selection.activeObject = selectedBefore;
                Object.DestroyImmediate(b);
                Object.DestroyImmediate(aRoot);
            }
        }
    }
}
