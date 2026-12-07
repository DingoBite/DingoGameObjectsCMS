using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Observation;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeStoreObserverTests
    {
        [Test]
        public void ReadsExistingValuesAndCoalescesScopedPublicationsThroughLifeEnd()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var peer = scope.AddPeer(RuntimeExecutionRole.OfflineAuthoritative);
            var first = scope.Session.Stores.GetOrAddRuntimeStore("observed");
            var second = peer.Stores.GetOrAddRuntimeStore("observed");
            var firstTarget = Add(first, 7);
            var secondTarget = Add(second, 21);
            var unrelated = Add(first, 5);
            Assert.That(firstTarget.Id, Is.EqualTo(secondTarget.Id));

            var firstValues = new List<int?>();
            var secondValues = new List<int?>();
            using var firstObserver = Create(firstTarget, first, firstValues);
            using var secondObserver = Create(secondTarget, second, secondValues);
            firstObserver.Bind(first, scope.Life);
            firstObserver.Bind(first, scope.Life);
            secondObserver.Bind(second, peer.CurrentLife);

            Assert.That(firstObserver.TryRead(firstTarget, out ObservationValue_GRC firstValue), Is.True);
            Assert.That(firstValue.Value, Is.EqualTo(7));
            Assert.That(secondObserver.TryRead(secondTarget, out ObservationValue_GRC secondValue), Is.True);
            Assert.That(secondValue.Value, Is.EqualTo(21));

            Set(first, unrelated, 10);
            first.TakeRW(firstTarget.Id).AddOrReplace(new ObservationOther_GRC());
            first.FlushToQuiescence();
            Assert.That(firstValues, Is.Empty);
            Assert.That(secondValues, Is.Empty);

            Set(first, firstTarget, 8);
            Set(first, firstTarget, 9);
            Assert.That(firstValues, Is.Empty);
            first.FlushToQuiescence();
            Assert.That(firstValues, Is.EqualTo(new int?[] { 9 }));
            Assert.That(secondValues, Is.Empty);

            first.TakeRW(firstTarget.Id).Remove<ObservationValue_GRC>();
            first.FlushToQuiescence();
            Assert.That(firstValues, Is.EqualTo(new int?[] { 9, null }));
            first.TakeRW(firstTarget.Id).AddOrReplace(new ObservationValue_GRC { Value = 11 });
            first.FlushToQuiescence();
            first.All.AddListener(_ => firstObserver.SourcesChanged());
            first.Remove(firstTarget.Id);
            first.FlushToQuiescence();
            Assert.That(firstValues, Is.EqualTo(new int?[] { 9, null, 11, null }));

            scope.Life.StopConsumers();
            Assert.That(firstObserver.HasSource, Is.False);
            Assert.That(firstValues, Is.EqualTo(new int?[] { 9, null, 11, null, null }));
            Set(second, secondTarget, 22);
            second.FlushToQuiescence();
            Assert.That(secondValues, Is.EqualTo(new int?[] { 22 }));
            secondObserver.Dispose();
            Set(second, secondTarget, 23);
            second.FlushToQuiescence();
            Assert.That(secondValues, Is.EqualTo(new int?[] { 22 }));
        }

        [Test]
        public void CapturedCallbackCannotDeliverForReplacementStore()
        {
            using var types = InstallTypes();
            using var scope = new RuntimeSessionTestScope(preserveInstalledRuntimeTypes: true);
            var oldStore = scope.Session.Stores.GetOrAddRuntimeStore("old");
            var newStore = scope.Session.Stores.GetOrAddRuntimeStore("new");
            var oldAddress = Add(oldStore, 7);
            var newAddress = Add(newStore, 21);
            var source = oldStore;
            var address = oldAddress;
            var values = new List<int?>();
            RuntimeStoreObserver observer = null;
            oldStore.ComponentChanges += _ =>
            {
                source = newStore;
                address = newAddress;
                observer.Bind(newStore, scope.Life);
            };
            using var binding = observer = new RuntimeStoreObserver(Plan(), selection => selection.Include("Value", address), store => ReferenceEquals(store, source), () => values.Add(Read(observer, address)));
            observer.Bind(oldStore, scope.Life);

            Set(oldStore, oldAddress, 8);
            oldStore.FlushToQuiescence();
            Assert.That(values, Is.Empty);
            Assert.That(Read(observer, address), Is.EqualTo(21));
            Set(newStore, newAddress, 22);
            newStore.FlushToQuiescence();
            Assert.That(values, Is.EqualTo(new int?[] { 22 }));
        }

        private static RuntimeStoreObserver Create(RuntimeInstance address, RuntimeStore source, List<int?> values)
        {
            RuntimeStoreObserver observer = null;
            observer = new RuntimeStoreObserver(Plan(), selection => selection.Include("Value", address), store => ReferenceEquals(store, source), () => values.Add(Read(observer, address)));
            return observer;
        }

        private static RuntimeStoreObservationPlan Plan() => new(new RuntimeStoreObservationRole("Value", typeof(ObservationValue_GRC)));

        private static RuntimeInstance Add(RuntimeStore store, int value)
        {
            var target = store.Create();
            target.AddOrReplace(new ObservationValue_GRC { Value = value });
            store.FlushToQuiescence();
            return target.RuntimeInstance;
        }

        private static void Set(RuntimeStore store, RuntimeInstance address, int value) => store.TakeRW(address.Id).TakeRW<ObservationValue_GRC>().Value = value;

        private static int? Read(RuntimeStoreObserver observer, RuntimeInstance address) => observer.TryRead(address, out ObservationValue_GRC value) ? value.Value : null;

        private static IDisposable InstallTypes() => RuntimeComponentTypeRegistry.InitializeScoped(new Manifest
        {
            Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION,
            Types = new List<Entry>
            {
                new() { Id = 1, RuntimeType = typeof(ObservationValue_GRC) },
                new() { Id = 2, RuntimeType = typeof(ObservationOther_GRC) },
            },
        });
    }

    [Serializable, Preserve]
    public class ObservationValue_GRC : GameRuntimeComponent<ObservationValue_GRC>, IStoreDataDirty
    {
        public int Value;
    }

    [Serializable, Preserve]
    public class ObservationOther_GRC : GameRuntimeComponent<ObservationOther_GRC>, IStoreDataDirty
    {
    }
}
