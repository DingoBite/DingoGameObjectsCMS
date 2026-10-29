#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>The existing generated fixture is used solely as a value schema; no command is executed or added to a product Store catalog.</summary>
    public class RuntimeCoherentSampleIntegrationTests
    {
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeCoherentStreamIdentity _stream;
        private RuntimeStore _firstStore;
        private RuntimeStore _secondStore;
        private GameRuntimeObject _first;
        private GameRuntimeObject _second;
        private RuntimeTemporalHistory _history;
        private RuntimeCoherentSampleCache _server;
        private RuntimeCoherentSampleCache _client;
        private RuntimeCoherentSampleCodec _sender;
        private RuntimeCoherentSampleCodec _receiver;
        private World _world;
        private GameObject _coroutineParent;

        [SetUp]
        public void SetUp()
        {
            _codecs = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
            _codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            _profile = new RuntimeCoherentSampleProfile("test/integration", 1, _codecs.SchemaHash, "cms/canonical", 1, Hash(), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile);
            _profiles.Seal();
            _stream = new RuntimeCoherentStreamIdentity(10, 20, 30, 40);
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentSampleIntegrationTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            RuntimeStores.ResetState();
            _world = new World(nameof(RuntimeCoherentSampleIntegrationTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _firstStore = RuntimeStores.GetOrAddRuntimeStore("sample-first");
            _secondStore = RuntimeStores.GetOrAddRuntimeStore("sample-second");
            _first = _firstStore.Create();
            _second = _secondStore.Create();
            _first.AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand { Grid = new int2(10, 0), Target = _second.RuntimeInstance });
            _second.AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand { Grid = new int2(20, 0), Target = _first.RuntimeInstance });
            _firstStore.SetDirty(_first.InstanceId, 1);
            _secondStore.SetDirty(_second.InstanceId, 1);
            _firstStore.FlushToQuiescence();
            _secondStore.FlushToQuiescence();
            _history = Own(new RuntimeTemporalHistory(_codecs, Budget(), 8, 16, new RuntimeTemporalStoreSelection(_firstStore, typeof(RuntimeInputConsumptionAtomTestCommand)), new RuntimeTemporalStoreSelection(_secondStore, typeof(RuntimeInputConsumptionAtomTestCommand))));
            Enrol(_firstStore, _first);
            Enrol(_secondStore, _second);
            _server = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, Budget(), 4, 8));
            _client = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, Budget(), 1, 8));
            _sender = new RuntimeCoherentSampleCodec(_codecs, _profiles, _server);
            _receiver = new RuntimeCoherentSampleCodec(_codecs, _profiles, _client);
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
        }

        [Test]
        public void CompletedMultistoreCaptureSurvivesReorderAndUsesPinnedB10AfterB12EvictsItsIndex()
        {
            var baseline = Capture(10);
            Success(_receiver.Decode(_sender.Encode(baseline), ClientReferences(baseline.Frame.Manifest), null, out var clientBase));
            Own(clientBase);
            Mutate(11, 21);
            var delta = Capture(11, baseline);
            var encodedDelta = _sender.Encode(delta, baseline);
            Mutate(12, 22);
            var latest = Capture(12);
            Success(_receiver.Decode(_sender.Encode(latest), ClientReferences(latest.Frame.Manifest), null, out var clientLatest));
            Own(clientLatest);
            Assert.That(_client.TryRead(clientBase.Frame.Manifest.Sample, clientBase.Frame.Manifest.ManifestHash, out _), Is.EqualTo(RuntimeTemporalHistoryResult.HistoryUnavailable));
            var fragments = RuntimeCoherentSampleTransportBudget.Split(delta.Frame.Manifest.Sample, delta.Frame.Manifest.ManifestHash, encodedDelta, 400);
            Assert.That(fragments.Count, Is.GreaterThan(1));
            var assembler = Own(new RuntimeCoherentSampleAssembler(_stream, Budget(), new RuntimeCoherentSampleAssemblyLimits(8, 4, 1_000_000, 1024, 10)));
            RuntimeCoherentSampleAssemblyLease complete = null;
            for (var i = fragments.Count - 1; i >= 0; i--)
            {
                var result = assembler.Receive(RuntimeCoherentSampleWireTests.RoundTrip(fragments[i]), 0, out complete);
                Assert.That(result, Is.EqualTo(i == 0 ? RuntimeCoherentSampleAssemblyResult.Complete : RuntimeCoherentSampleAssemblyResult.Staged));
                if (i != 0)
                    Assert.That(complete, Is.Null);
            }
            Own(complete);
            var header = _receiver.ReadHeader(complete.CopyPayload());
            Assert.That(header.Sample, Is.EqualTo(complete.Sample));
            Assert.That(header.SampleBase.Sample.Sequence, Is.EqualTo(10));
            Assert.That(_receiver.Decode(complete, ClientReferences(delta.Frame.Manifest), clientLatest, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Success(_receiver.Decode(complete, ClientReferences(delta.Frame.Manifest), clientBase, out var decoded));
            Own(decoded);
            Assert.That(decoded.Frame.Manifest.Stores.Count, Is.EqualTo(2));
            Assert.That(decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(FirstRef(), _first.InstanceId).Grid.x, Is.EqualTo(11));
            var restoredSecond = decoded.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(SecondRef(), _second.InstanceId);
            Assert.That(restoredSecond.Grid.x, Is.EqualTo(21));
            Assert.That(restoredSecond.Target.Epoch, Is.EqualTo(101));
            Assert.That(restoredSecond.Target.StoreId, Is.EqualTo(_firstStore.Id));
            Assert.That(clientBase.Frame.Copy<RuntimeInputConsumptionAtomTestCommand>(FirstRef(), _first.InstanceId).Grid.x, Is.EqualTo(10));
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)_first.GetById(1)).Grid.x, Is.EqualTo(12), "Decode must not mutate the live authoritative Store.");
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)_second.GetById(1)).Grid.x, Is.EqualTo(22));
        }

        [Test]
        public void MissingBaseKeepsBoundedAssemblyForExplicitRetryWithoutClaimingPublication()
        {
            var baseline = Capture(10);
            Mutate(11, 21);
            var delta = Capture(11, baseline);
            var encoded = _sender.Encode(delta, baseline);
            var budget = Budget();
            var assembler = Own(new RuntimeCoherentSampleAssembler(_stream, budget, new RuntimeCoherentSampleAssemblyLimits(4, 2, 1_000_000, 1024, 10)));
            var parts = RuntimeCoherentSampleFragmenter.Split(delta.Frame.Manifest.Sample, delta.Frame.Manifest.ManifestHash, encoded, encoded.Length);
            Assert.That(assembler.Receive(parts[0], 0, out var pending), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            Own(pending);
            var bytes = budget.RetainedBytes;
            Assert.That(_receiver.Decode(pending, ClientReferences(delta.Frame.Manifest), null, out _), Is.EqualTo(RuntimeTemporalHistoryResult.BaselineMismatch));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(pending.IsReleased, Is.False);
            Assert.That(budget.RetainedBytes, Is.EqualTo(bytes));
            Success(_receiver.Decode(_sender.Encode(baseline), ClientReferences(baseline.Frame.Manifest), null, out var clientBase));
            Own(clientBase);
            Success(_receiver.Decode(pending, ClientReferences(delta.Frame.Manifest), clientBase, out var decoded));
            Own(decoded);
            Assert.That(decoded.Frame.Manifest.CanonicalStateHash, Is.EqualTo(delta.Frame.Manifest.CanonicalStateHash));
        }

        [Test]
        public void OuterIdentityMismatchAndCorruptLastValueCannotAdmitPartOfTheCohort()
        {
            var captured = Capture(10);
            var encoded = _sender.Encode(captured);
            var assembler = Own(new RuntimeCoherentSampleAssembler(_stream, Budget(), new RuntimeCoherentSampleAssemblyLimits(4, 2, 1_000_000, 1024, 10)));
            var wrongId = new RuntimeCoherentSampleIdentity(_stream, 20);
            var parts = RuntimeCoherentSampleFragmenter.Split(wrongId, captured.Frame.Manifest.ManifestHash, encoded, encoded.Length);
            Assert.That(assembler.Receive(parts[0], 0, out var completed), Is.EqualTo(RuntimeCoherentSampleAssemblyResult.Complete));
            Own(completed);
            Assert.Throws<FormatException>(() => _receiver.Decode(completed, ClientReferences(captured.Frame.Manifest), null, out _));
            Assert.That(_client.IndexedCount, Is.Zero);
            encoded[encoded.Length - 1] ^= 0x80;
            Assert.Throws<FormatException>(() => _receiver.Decode(encoded, ClientReferences(captured.Frame.Manifest), null, out _));
            Assert.That(_client.IndexedCount, Is.Zero);
            Assert.That(_client.Budget.ActiveReadLeases, Is.Zero);
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)_first.GetById(1)).Grid.x, Is.EqualTo(10));
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)_second.GetById(1)).Grid.x, Is.EqualTo(20));
        }

        private RuntimeCoherentSampleLease Capture(ulong tick, RuntimeCoherentSampleLease baseline = null)
        {
            Success(_history.CaptureCompleted(tick, out var capture));
            var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
            Success(_server.TryCaptureCompleted(_history, capture, new RuntimeCoherentSampleIdentity(_stream, tick), new RuntimeCoherentSampleBoundary(1, 1, 1, tick), sampleBase, Array.Empty<RuntimeCoherentDependency>(), Hash(), out var sample));
            return Own(sample);
        }

        private void Enrol(RuntimeStore store, GameRuntimeObject value)
        {
            Success(_history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(store, value.InstanceId, out _));
            Success(_history.TryBindLifecycle(store, value.InstanceId, new RuntimeTemporalStructureOwnerProbe(), out _));
        }

        private void Mutate(int first, int second)
        {
            ((RuntimeInputConsumptionAtomTestCommand)_first.GetById(1)).Grid = new int2(first, 0);
            ((RuntimeInputConsumptionAtomTestCommand)_second.GetById(1)).Grid = new int2(second, 0);
            _firstStore.SetDirty(_first.InstanceId, 1);
            _secondStore.SetDirty(_second.InstanceId, 1);
            _firstStore.FlushToQuiescence();
            _secondStore.FlushToQuiescence();
        }

        private RuntimeCoherentSampleReferenceMap ClientReferences(RuntimeCoherentSampleManifest manifest) => new(new[] { new RuntimeCoherentStoreEpoch(FirstRef(), 101), new RuntimeCoherentStoreEpoch(SecondRef(), 202) }, manifest.Objects, manifest.Dependencies);
        private NetStoreRef FirstRef() => new(_firstStore.Id, _firstStore.StoreGeneration);
        private NetStoreRef SecondRef() => new(_secondStore.Id, _secondStore.StoreGeneration);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
        private static RuntimeTemporalHistoryBudget Budget() => new(64_000_000, 64);
        private static string Hash() => new('a', 64);
        private static void Success(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}
#endif
