using System;
using System.Collections;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Uses only the accepted 3.2 APIs. Run the same sources in the pinned and delivery worktrees.</summary>
    public class RuntimePlacementBaselineMeasurementTests
    {
        [UnityTest]
        public IEnumerator MeasureExistingStoreCreationExactReadAndCompletedPublications()
        {
            yield return new EnterPlayMode();
            using (var world = new PlacementMeasurementWorld())
                yield return MeasureStore(world);
            yield return new ExitPlayMode();
        }

        private static IEnumerator MeasureStore(PlacementMeasurementWorld world)
        {
            var series = new RuntimePlacementMeasurements("sdk-store-control-" + (Environment.GetEnvironmentVariable("DINGOCMS_STAGE4_MEASUREMENT_LABEL") ?? "current"));
            var store = world.Store;
            foreach (var count in new[] { 0, 1, 16 })
            {
                var objects = new GameRuntimeObject[count];
                for (var repetition = -5; repetition < 20; repetition++)
                {
                    var start = store.Entries.Count;
                    series.Measure("Store", "load-source", count, repetition, () =>
                    {
                        for (var i = 0; i < count; i++)
                        {
                            objects[i] = world.Create();
                        }
                        store.FlushToQuiescence();
                    }, () => $"gro={store.Entries.Count}|added={count}");
                    series.Measure("Store", "resolve-existing-sources", count, repetition, () =>
                    {
                        foreach (var source in objects)
                        {
                            if (!store.TryTakeRO(source.InstanceId, out var found) || !ReferenceEquals(found, source))
                                throw new InvalidOperationException("The existing Store source changed.");
                        }
                    }, () => $"gro={store.Entries.Count}|results={count}");
                    series.Measure("Store", "release-source", count, repetition, () =>
                    {
                        foreach (var source in objects)
                        {
                            store.Remove(source.InstanceId);
                        }
                        store.FlushToQuiescence();
                    }, () => $"gro={store.Entries.Count}|residual={store.Entries.Count - start}");
                    Assert.That(store.Entries.Count, Is.EqualTo(start));
                }
            }
            var selected = world.Create();
            var neighbor = world.Create();
            var others = new List<GameRuntimeObject>();
            for (var i = 2; i < 16; i++)
            {
                others.Add(world.Create());
            }
            store.FlushToQuiescence();
            foreach (var areas in new[] { 0, 8 })
            {
                using var noise = new PlacementMeasurementScenes(world, areas);
                for (var repetition = -5; repetition < 20; repetition++)
                {
                    var foundCount = 0;
                    series.Measure("Store", $"exact-object-1000-scenes-{areas}", 16, repetition, () =>
                    {
                        for (var i = 0; i < 1000; i++)
                        {
                            if (store.TryTakeRO(selected.InstanceId, out var current) && ReferenceEquals(current, selected))
                                foundCount++;
                        }
                    }, () => $"scenes={areas}|noise={noise.Views.Count}|results={foundCount}|lookups=1000");
                    Assert.That(foundCount, Is.EqualTo(1000));
                }
                noise.Dispose();
                yield return noise.WaitForUnload();
            }
            for (var repetition = -5; repetition < 20; repetition++)
            {
                var start = store.DirtyPublishVersion;
                series.Measure("Store", "publish-65-without-reader", 16, repetition, () => world.Publish(selected, neighbor, 65), () => $"publications={store.DirtyPublishVersion - start}|history=N/A");
                Assert.That(store.DirtyPublishVersion - start, Is.EqualTo(65));
                start = store.DirtyPublishVersion;
                series.Measure("Store", "publish-16-disconnected", 16, repetition, () => world.Publish(selected, neighbor, 16), () => $"publications={store.DirtyPublishVersion - start}|history=N/A");
                Assert.That(store.DirtyPublishVersion - start, Is.EqualTo(16));
            }
            TestContext.Out.WriteLine("Store control CSV: " + series.Save());
        }
    }

    public class PlacementMeasurementWorld : IDisposable
    {
        private readonly IDisposable _types;
        public readonly RuntimeSessionTestScope Sessions;
        public readonly RuntimeStore Store;

        public PlacementMeasurementWorld()
        {
            _types = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
            {
                Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
                Types = new List<Entry> { new() { Id = 1, RuntimeType = typeof(ObservationValue_GRC) } }
            });
            Sessions = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            Store = Sessions.Session.Stores.GetOrAddRuntimeStore("placement-cost");
            Store.FlushToQuiescence();
        }

        public GameRuntimeObject Create()
        {
            var obj = Store.Create();
            obj.AddOrReplace(new ObservationValue_GRC());
            return obj;
        }

        public void Publish(GameRuntimeObject selected, GameRuntimeObject neighbor, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var source = (i & 1) == 0 ? selected : neighbor;
                Store.TakeRW(source.InstanceId).TakeRW<ObservationValue_GRC>().Value++;
                Store.FlushToQuiescence();
            }
        }

        public void Dispose()
        {
            try
            {
                Sessions.Dispose();
            }
            finally
            {
                _types.Dispose();
            }
        }
    }

    public class PlacementMeasurementScenes : IDisposable
    {
        private readonly PlacementMeasurementWorld _world;
        private readonly List<Scene> _scenes = new();
        private readonly List<AsyncOperation> _unloads = new();
        private bool _closed;
        public readonly List<GameObject> Views = new();
        public readonly List<GameRuntimeObject> Sources = new();

        public PlacementMeasurementScenes(PlacementMeasurementWorld world, int count)
        {
            _world = world;
            for (var i = 0; i < count; i++)
            {
                var scene = SceneManager.CreateScene($"A22-unrelated-{i}");
                _scenes.Add(scene);
                for (var j = 0; j < 16; j++)
                {
                    var root = new GameObject($"unrelated-{j}");
                    SceneManager.MoveGameObjectToScene(root, scene);
                    Views.Add(root);
                    Sources.Add(world.Create());
                }
            }
            world.Store.FlushToQuiescence();
        }

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            for (var i = _scenes.Count - 1; i >= 0; i--)
            {
                _unloads.Add(SceneManager.UnloadSceneAsync(_scenes[i]));
            }
            foreach (var source in Sources)
            {
                _world.Store.Remove(source.InstanceId);
            }
            _world.Store.FlushToQuiescence();
        }

        public IEnumerator WaitForUnload()
        {
            foreach (var pending in _unloads)
            {
                yield return pending;
            }
        }
    }
}
