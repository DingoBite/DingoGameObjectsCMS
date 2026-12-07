using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [RuntimePlacementPolicy("measurement-source")]
    public class MeasurementPlacementSpawner : IRuntimePlacementSpawner
    {
        public readonly PlacementMeasurementWorld World;
        public int Created;
        public int Released;
        public MeasurementPlacementSpawner(PlacementMeasurementWorld world) => World = world;

        public bool TryPrepare(RuntimePlacementRequest request, out RuntimePlacementSource source, out string reason)
        {
            var target = World.Create();
            Created++;
            source = new RuntimePlacementSource(World.Store, target.InstanceId, RuntimePlacementOwnership.Created, release: () =>
            {
                if (World.Store.Remove(target.InstanceId))
                    Released++;
            });
            reason = null;
            return true;
        }
    }

    public class RuntimePlacementMeasurementTests
    {
        [UnityTest]
        public IEnumerator MeasureRegistryPreparationIndexedLookupAndPublicationHistory()
        {
            yield return new EnterPlayMode();
            using (var world = new PlacementMeasurementWorld())
                yield return MeasureRegistry(world);
            yield return new ExitPlayMode();
        }

        private static IEnumerator MeasureRegistry(PlacementMeasurementWorld world)
        {
            var series = new RuntimePlacementMeasurements("sdk-placement-inspector");
            var registry = world.Sessions.Life.GetPlacements();
            var spawner = new MeasurementPlacementSpawner(world);
            var observerCounter = typeof(RuntimeStore).GetField("_collectionObserverCount", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(observerCounter, Is.Not.Null);
            foreach (var count in new[] { 0, 1, 16 })
            {
                var views = new GameObject[count];
                var keys = new string[count];
                var scene = SceneManager.CreateScene($"A22-selected-{count}");
                AsyncOperation unload = null;
                try
                {
                    for (var j = 0; j < count; j++)
                    {
                        keys[j] = $"sampling:{j}";
                        views[j] = new GameObject(keys[j]);
                        SceneManager.MoveGameObjectToScene(views[j], scene);
                    }
                    for (var repetition = -5; repetition < 20; repetition++)
                    {
                        var start = world.Store.Entries.Count;
                        var created = spawner.Created;
                        var released = spawner.Released;
                        RuntimePlacementScope scope = null;
                        string Counts() => $"gro={world.Store.Entries.Count}|bindings={registry.BindingCount}|scopes={registry.ScopeCount}|created={spawner.Created - created}|released={spawner.Released - released}|subscriptions={observerCounter.GetValue(world.Store)}";
                        try
                        {
                            series.Measure("Registry", "load-source-and-bind", count, repetition, () =>
                            {
                                scope = registry.OpenScope("measured");
                                Prepare(scope, keys, views, spawner);
                                world.Store.FlushToQuiescence();
                            }, Counts);
                            series.Measure("Registry", "repeat-preparation", count, repetition, () =>
                            {
                                Prepare(scope, keys, views, spawner);
                                world.Store.FlushToQuiescence();
                            }, Counts);
                            Assert.That(spawner.Created - created, Is.EqualTo(count));
                            Assert.That(registry.BindingCount, Is.EqualTo(count));
                            series.Measure("Registry", "unload-to-quiescence", count, repetition, () =>
                            {
                                scope.Dispose();
                                world.Store.FlushToQuiescence();
                            }, Counts);
                            Assert.That(world.Store.Entries.Count, Is.EqualTo(start));
                            Assert.That(registry.BindingCount, Is.Zero);
                            Assert.That(registry.ScopeCount, Is.Zero);
                            Assert.That(spawner.Released - released, Is.EqualTo(count));
                        }
                        finally
                        {
                            scope?.Dispose();
                        }
                    }
                }
                finally
                {
                    unload = SceneManager.UnloadSceneAsync(scene);
                }
                yield return unload;
            }
            yield return MeasureLookup(series, world, spawner);
            MeasureReadAndHistory(series, world, observerCounter);
            TestContext.Out.WriteLine("Placement and inspector CSV: " + series.Save());
        }

        private static void Prepare(RuntimePlacementScope scope, string[] keys, GameObject[] views, MeasurementPlacementSpawner spawner)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (!scope.TryPrepare(keys[i], views[i], spawner, out _, out var reason))
                    throw new InvalidOperationException(reason);
            }
        }

        private static IEnumerator MeasureLookup(RuntimePlacementMeasurements series, PlacementMeasurementWorld world, MeasurementPlacementSpawner spawner)
        {
            using var selectedScope = world.Sessions.Life.GetPlacements().OpenScope("measured");
            RuntimePlacementBinding selected = null;
            for (var i = 0; i < 16; i++)
            {
                if (!selectedScope.TryPrepare($"sampling:{i}", null, spawner, out var binding, out var reason))
                    throw new InvalidOperationException(reason);
                selected ??= binding;
            }
            var registry = selectedScope.Registry;
            foreach (var count in new[] { 0, 8 })
            {
                using var noise = new PlacementMeasurementScenes(world, count);
                var noiseAreas = new List<RuntimePlacementScope>();
                try
                {
                    for (var i = 0; i < noise.Views.Count; i++)
                    {
                        if (i % 16 == 0)
                            noiseAreas.Add(registry.OpenScope("noise"));
                        var area = noiseAreas[noiseAreas.Count - 1];
                        var source = new RuntimePlacementSource(world.Store, noise.Sources[i].InstanceId, RuntimePlacementOwnership.Borrowed);
                        if (!area.TryBind<FixturePlacementProjection>($"other:{i % 16}", noise.Views[i], source, out _, out var reason))
                            throw new InvalidOperationException(reason);
                    }
                    for (var repetition = -5; repetition < 20; repetition++)
                    {
                        var visits = 0;
                        var hits = 0;
                        string Counts() => $"areas={registry.ScopeCount}|bindings={registry.BindingCount}|candidates={visits}|returned={hits}|calls=1000";
                        series.Measure("Registry", $"forward-1000-scenes-{count}", 16, repetition, () =>
                        {
                            for (var i = 0; i < 1000; i++)
                            {
                                if (registry.TryResolve(selected.Address, out var found, out var candidates) && ReferenceEquals(found, selected))
                                    hits++;
                                visits += candidates;
                            }
                        }, Counts);
                        Assert.That((hits, visits), Is.EqualTo((1000, 1000)));
                        visits = hits = 0;
                        series.Measure("Registry", $"reverse-1000-scenes-{count}", 16, repetition, () =>
                        {
                            for (var i = 0; i < 1000; i++)
                            {
                                var found = registry.Find(world.Store, selected.Source.ObjectId, out var candidates);
                                hits += found.Count;
                                visits += candidates;
                            }
                        }, Counts);
                        Assert.That((hits, visits), Is.EqualTo((1000, 1000)));
                    }
                }
                finally
                {
                    foreach (var area in noiseAreas)
                    {
                        area.Dispose();
                    }
                }
                noise.Dispose();
                yield return noise.WaitForUnload();
            }
            var old = selected.Address;
            selectedScope.Dispose();
            Assert.That(registry.TryResolve(old, out _), Is.False);
        }

        private static void MeasureReadAndHistory(RuntimePlacementMeasurements series, PlacementMeasurementWorld world, FieldInfo observerCounter)
        {
            var life = world.Sessions.Life;
            var store = world.Store;
            var targets = new List<GameRuntimeObject>();
            for (var i = 0; i < 16; i++)
            {
                targets.Add(world.Create());
            }
            store.FlushToQuiescence();
            var selected = targets[0];
            var neighbor = targets[1];
            var request = RuntimeInspectionResult.Address(life, store, selected);
            var originalSubscribers = (int)observerCounter.GetValue(store);
            foreach (var mode in new[] { "off", "selected", "history" })
            {
                for (var repetition = -5; repetition < 20; repetition++)
                {
                    const string CONSUMER = "A22-measurement";
                    var start = store.DirtyPublishVersion;
                    request["afterVersion"] = start;
                    if (mode == "history")
                        Assert.That(life.GetInspection().StartHistory(store, CONSUMER), Is.True);
                    series.Measure("Inspector", mode + "-publish-65", 16, repetition, () => world.Publish(selected, neighbor, 65), () => $"mutations=65|published={store.DirtyPublishVersion - start}|subscriptions={observerCounter.GetValue(store)}");
                    var version = store.DirtyPublishVersion;
                    Assert.That(version - start, Is.EqualTo(65));
                    if (mode != "off")
                    {
                        JObject response = null;
                        series.Measure("Inspector", mode + "-read-selected-object", 16, repetition, () => response = RuntimeInspector.Read("object", request), () => $"resultBytes={Utf8Size(response)}|readPublications={store.DirtyPublishVersion - version}");
                        Assert.That((bool)response["ok"], Is.True, response.ToString());
                    }
                    JObject history = null;
                    series.Measure("Inspector", mode + "-query-history", 16, repetition, () => history = RuntimeInspector.Read("history", request), () => $"retained={(int)history["retained"]}|returned={((JArray)history["rows"]).Count}|unavailableThrough={(ulong?)history["unavailableThrough"]}|resultBytes={Utf8Size(history)}");
                    Assert.That((bool)history["enabled"], Is.EqualTo(mode == "history"));
                    Assert.That((int)history["retained"], Is.EqualTo(mode == "history" ? 32 : 0));
                    if (mode == "history")
                    {
                        Assert.That((bool)history["truncated"], Is.True);
                        Assert.That((ulong)history["unavailableThrough"], Is.EqualTo(start + 33));
                        Assert.That(((JArray)history["rows"]).Count, Is.EqualTo(16));
                        life.GetInspection().StopHistory(store, CONSUMER);
                    }
                    Assert.That(store.DirtyPublishVersion, Is.EqualTo(version));
                    Assert.That(observerCounter.GetValue(store), Is.EqualTo(originalSubscribers));
                    series.Measure("Inspector", mode + "-publish-16-disconnected", 16, repetition, () => world.Publish(selected, neighbor, 16), () => $"published={store.DirtyPublishVersion - version}|retained={life.GetInspection().History(store, version, selected.InstanceId)["retained"]}|subscriptions={observerCounter.GetValue(store)}");
                    Assert.That(store.DirtyPublishVersion - version, Is.EqualTo(16));
                }
            }
        }

        private static int Utf8Size(JObject value) => Encoding.UTF8.GetByteCount(value.ToString(Formatting.None));
    }
}
