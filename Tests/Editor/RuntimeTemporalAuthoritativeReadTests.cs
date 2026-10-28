#if UNITY_EDITOR && MIRROR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using NUnit.Framework;
using Unity.Entities;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalAuthoritativeReadTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private RuntimePatchCodecRegistry _codecs;
        private IDisposable _registryScope;
        private RuntimeTemporalHistory _history;
        private RuntimeTemporalState _state;
        private RuntimeTemporalComponentHandle _selected;
        private RuntimeStore _store;
        private GameRuntimeObject _root;
        private World _world;
        private GameObject _ownedCoroutineParent;
        private uint _selectedType;
        private uint _ordinaryType;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return _generated.CompileGeneratedCodecs();
            _codecs = _generated.GetGeneratedRegistry();
            _selectedType = _codecs.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _ordinaryType = _codecs.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            RuntimeStores.ResetState();
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(checked((int)_selectedType), typeof(RuntimeSnapshotFixture_GRC)), RuntimeComponentTypeRegistry.CreateEntry(checked((int)_ordinaryType), typeof(RuntimeSnapshotReadonlyFixture_GRC)) }, ReservedIds = new List<int>() });
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeTemporalAuthoritativeReadTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _world = new World(nameof(RuntimeTemporalAuthoritativeReadTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore("authoritative-read");
            _root = _store.TakeRootRW();
            _root.AddOrReplaceById(_selectedType, Value(10));
            _root.AddOrReplaceById(_ordinaryType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(70) });
            _store.FlushToQuiescence();
        }

        [TearDown]
        public void TearDown()
        {
            _state?.Dispose();
            _history?.Dispose();
            _state = null;
            _history = null;
            RuntimeStores.ResetState();
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            _registryScope?.Dispose();
            _registryScope = null;
            if (_ownedCoroutineParent != null)
                Object.DestroyImmediate(_ownedCoroutineParent);
            _ownedCoroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseCompilerFiles() => _generated.ReleaseCompilerFiles();

        [Test]
        public void OrdinaryReadKeepsObjectAndComponentIdentity()
        {
            Assert.That(_store.TakeAuthoritativeReadObject(_root), Is.SameAs(_root));
            Assert.That(_store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId), Is.SameAs(_root.TakeRO<RuntimeSnapshotFixture_GRC>()));
            Assert.That(_store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(long.MaxValue), Is.Null);
            Assert.That(_store.TakeAuthoritativeRO<RuntimeSnapshotDerivedFixture_GRC>(_root.InstanceId), Is.Null);
        }

        [Test]
        public void RetiredStoreCannotExportValuesAfterTemporalOwnershipWasCleared()
        {
            CreateState();
            Seed();
            Assert.That(RuntimeStores.RemoveRuntimeStore(_store.Id, _store.Realm), Is.True);

            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeReadObject(_root));
            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId));
        }

        [Test]
        public void ConfirmedProjectionOwnsSelectedValuesPreservesOrdinaryValuesAndDoesNotPublish()
        {
            CreateState();
            Seed();
            var revision = _store.StoreRevision;
            var dirtyVersion = _store.DirtyPublishVersion;
            var live = _root.TakeRO<RuntimeSnapshotFixture_GRC>();
            var ordinary = _root.TakeRO<RuntimeSnapshotReadonlyFixture_GRC>();
            var lifecycle = live.LifecycleCalls;
            var projection = _store.TakeAuthoritativeReadObject(_root);

            Assert.That(projection, Is.Not.SameAs(_root));
            Assert.That(projection.InstanceId, Is.EqualTo(_root.InstanceId));
            Assert.That(projection.GUID, Is.EqualTo(_root.GUID));
            Assert.That(projection.StoreId, Is.EqualTo(_root.StoreId));
            Assert.That(projection.Origin, Is.EqualTo(_root.Origin));
            Assert.That(projection.TakeRO<RuntimeSnapshotReadonlyFixture_GRC>(), Is.SameAs(ordinary));
            var selected = projection.TakeRO<RuntimeSnapshotFixture_GRC>();
            Assert.That(selected.Count, Is.EqualTo(100));
            Assert.That(selected, Is.Not.SameAs(live));
            selected.Count = -1;
            selected.Numbers[0] = -2;
            var fresh = _store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId);
            Assert.That(fresh.Count, Is.EqualTo(100));
            Assert.That(fresh.Numbers, Is.EqualTo(new[] { 101 }));
            Assert.That(live.Count, Is.EqualTo(10));
            Assert.That(live.LifecycleCalls, Is.EqualTo(lifecycle));
            _store.FlushToQuiescence();
            Assert.That(_store.StoreRevision, Is.EqualTo(revision));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(dirtyVersion));
        }

        [Test]
        public void MissingConfirmedBaselineRefusesReadAndNetworkExport()
        {
            CreateState();
            var projection = CreateProjection();

            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeReadObject(_root));
            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId));
            Assert.Throws<InvalidOperationException>(() => projection.BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _));
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
        }

        [Test]
        public void RetiredConfirmedProviderCannotFallBackToPublishedPredictedValues()
        {
            CreateState();
            Seed();
            var projection = CreateProjection();
            Assert.That(_store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId).Count, Is.EqualTo(100));
            _state.Dispose();

            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeReadObject(_root));
            Assert.Throws<InvalidOperationException>(() => projection.BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _));
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
        }

        [Test]
        public void BaselineAndIndependentOrdinaryDeltaUseConfirmedSelectedValues()
        {
            CreateState();
            Seed();
            var projection = CreateProjection();
            var shadow = new RuntimeConnectionStoreShadow();
            var baseline = projection.BuildBaseline(_store, 1, 1, shadow, out var membership);
            var baselineValues = ReadPatch(null, baseline.RootPatch);
            Assert.That(((RuntimeSnapshotFixture_GRC)baselineValues[_selectedType]).Count, Is.EqualTo(100));
            Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)baselineValues[_ordinaryType]).Value.Number, Is.EqualTo(70));
            var replication = new RuntimeConnectionStoreReplicationState(baseline.Store, baseline.StoreRevision);
            replication.BeginBaseline(baseline.StoreRevision, new RuntimeStoreBaselineCodec(_codecs).Encode(baseline), membership);
            var revisions = new List<RuntimeStoreRevisionRecord>();
            void Capture(RuntimeStoreCommittedBatch batch) => revisions.Add(RuntimeStoreRevisionRecord.CopyFrom(batch));
            _store.CommittedBatch += Capture;
            try
            {
                _root.TakeRO<RuntimeSnapshotReadonlyFixture_GRC>().Value = new RuntimeSnapshotReadonlyValue(71);
                _store.SetDirty(_root.InstanceId, _ordinaryType);
                _store.FlushToQuiescence();
            }
            finally
            {
                _store.CommittedBatch -= Capture;
            }
            var delta = projection.BuildDelta(_store, revisions.Single(), 1, replication, shadow, 1, out _, out _);
            Assert.That(delta, Is.Not.Null);
            var operation = delta.Operations.Single();
            Assert.That(operation.Kind, Is.EqualTo(RuntimeStoreDeltaOperationKind.Patch));
            var after = ReadPatch(baselineValues, operation.Patch);
            Assert.That(((RuntimeSnapshotFixture_GRC)after[_selectedType]).Count, Is.EqualTo(100));
            Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)after[_ordinaryType]).Value.Number, Is.EqualTo(71));
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
        }

        [Test]
        public void CheckpointCaptureUsesConfirmedValuesWithoutRelabelingRevision()
        {
            CreateState();
            Seed();
            var assetLock = new GameAssetLibraryLock().Seal();
            var templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            var participant = new RuntimeStoresReplayCheckpointParticipant(_world, _store.Realm, assetLock, templates, new RuntimeReplayStoreScope(new[] { _store.Id }));
            using var writer = new RuntimeReplayCheckpointWriter();
            participant.Capture(writer);
            using var reader = new RuntimeReplayCheckpointReader(writer.ToArray());
            Assert.That(reader.ReadInt32(), Is.EqualTo(1));
            Assert.That(reader.ReadString(), Is.EqualTo(_store.Id.ToString()));
            Assert.That(reader.ReadByte(), Is.EqualTo((byte)_store.Realm));
            reader.ReadByte();
            Assert.That(reader.ReadUInt64(), Is.EqualTo(_store.StoreRevision));
            reader.ReadInt64();
            Assert.That(reader.ReadBoolean(), Is.True);
            var patch = new RuntimeObjectPatchBinaryCodec().Decode(reader.ReadBytes());
            var values = ReadPatch(null, patch);
            Assert.That(((RuntimeSnapshotFixture_GRC)values[_selectedType]).Count, Is.EqualTo(100));
            Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)values[_ordinaryType]).Value.Number, Is.EqualTo(70));
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(10));
        }

        private void CreateState()
        {
            _history = new RuntimeTemporalHistory(_codecs, new RuntimeTemporalHistoryBudget(1_000_000, 64), 4, 4, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC)));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, _root.InstanceId, out _selected));
            AssertSuccess(_history.CaptureCompleted(1, out var captured));
            AssertSuccess(_history.TryCreateState(captured, out _state));
        }

        private void Seed()
        {
            AssertSuccess(_state.BeginConfirmed(default, 2, new[] { new RuntimeTemporalStoreRevision(_store, _store.StoreRevision) }, out var workspace));
            using (workspace)
            {
                AssertSuccess(workspace.Set(_selected, Value(100)));
                AssertSuccess(workspace.CommitConfirmed(out _));
            }
        }

        private RuntimeServerStoreProjection CreateProjection()
        {
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Register(_selectedType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Register(_ordinaryType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Seal(new[] { _selectedType, _ordinaryType });
            var assetLock = new GameAssetLibraryLock().Seal();
            var catalog = RuntimeSessionAssetCatalog.FromLock(assetLock);
            var templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = nameof(RuntimeTemporalAuthoritativeReadTests), RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), ResourceCatalogHash = "resources", StateStreamCatalogHash = streams.CatalogHash };
            var manifest = new RuntimeSessionManifestTemplate(descriptor, catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _store.Id, StoreGeneration = _store.StoreGeneration } });
            return new RuntimeServerStoreProjection(new RuntimeProtocolContext(manifest, catalog, assetLock, templates, _codecs, policies, _world, streams));
        }

        private Dictionary<uint, GameRuntimeComponent> ReadPatch(IReadOnlyDictionary<uint, GameRuntimeComponent> baseline, RuntimeObjectPatch patch) => new RuntimeObjectPatchEngine(_codecs, RuntimeTemplatePatchCodecContext.Instance).ApplyPatch(baseline, patch);
        private RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { count + 1 }, Patch = new RuntimeObjectPatch(_codecs.SchemaHash) };
        private static void AssertSuccess(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }
}

#endif
