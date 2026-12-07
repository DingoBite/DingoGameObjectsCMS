#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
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
        private RuntimeSessionTestScope _session;
        private GameObject _ownedCoroutineParent;
        private uint _selectedType;
        private uint _ordinaryType;

        [UnityOneTimeSetUp]
        public IEnumerator CompileGeneratedCodecs() => _generated.CompileGeneratedCodecs();

        [SetUp]
        public void SetUp()
        {
            _codecs = _generated.GetGeneratedRegistry();
            _selectedType = _codecs.Get(typeof(RuntimeSnapshotFixture_GRC)).ComponentTypeId;
            _ordinaryType = _codecs.Get(typeof(RuntimeSnapshotReadonlyFixture_GRC)).ComponentTypeId;
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(checked((int)_selectedType), typeof(RuntimeSnapshotFixture_GRC)), RuntimeComponentTypeRegistry.CreateEntry(checked((int)_ordinaryType), typeof(RuntimeSnapshotReadonlyFixture_GRC)) }, ReservedIds = new List<int>() });
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeTemporalAuthoritativeReadTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _session = new RuntimeSessionTestScope(label: nameof(RuntimeTemporalAuthoritativeReadTests), preserveInstalledRuntimeTypes: true);
            _store = _session.Session.Stores.GetOrAddRuntimeStore("authoritative-read");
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
            _session?.Dispose();
            _session = null;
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
            Assert.That(_session.Session.Stores.RemoveRuntimeStore(_store.Id, _store.Realm), Is.True);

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
            var participant = RuntimeStoresReplayCheckpointParticipant.ForSession(_session.Session, _store.Realm, assetLock, templates, new RuntimeReplayStoreScope(new[] { _store.Id }));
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

        [TestCase(false)]
        [TestCase(true)]
        public void ConfirmedComponentPresenceOverridesOppositeLivePresenceWithoutChangingOrdinaryComponents(bool confirmedPresent)
        {
            if (confirmedPresent)
            {
                Assert.That(_root.RemoveByTypeId(_selectedType), Is.True);
                _store.FlushToQuiescence();
            }
            var ordinary = _root.TakeRO<RuntimeSnapshotReadonlyFixture_GRC>();
            var owner = new object();
            var ownership = _store.TemporalOwnership;
            ownership.Register(owner, () => { });
            Assert.That(ownership.TryClaimPresence(owner, _root.InstanceId, _selectedType), Is.True);
            ownership.RegisterAuthoritativeSource(owner, (objectId, typeId) => confirmedPresent ? Value(100) : null);
            var revision = _store.StoreRevision;
            var version = _store.DirtyPublishVersion;

            var projected = _store.TakeAuthoritativeReadObject(_root);
            var selected = _store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId);
            var baseline = CreateProjection().BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _);
            var values = ReadPatch(null, baseline.RootPatch);

            Assert.That(projected.TakeRO<RuntimeSnapshotFixture_GRC>() != null, Is.EqualTo(confirmedPresent));
            Assert.That(selected != null, Is.EqualTo(confirmedPresent));
            Assert.That(values.ContainsKey(_selectedType), Is.EqualTo(confirmedPresent));
            if (confirmedPresent)
                Assert.That(selected.Count, Is.EqualTo(100));
            Assert.That(projected.TakeRO<RuntimeSnapshotReadonlyFixture_GRC>(), Is.SameAs(ordinary));
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>() != null, Is.EqualTo(!confirmedPresent));
            Assert.That(_store.StoreRevision, Is.EqualTo(revision));
            Assert.That(_store.DirtyPublishVersion, Is.EqualTo(version));
            ownership.UnregisterAuthoritativeSource(owner);
            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeReadObject(_root));
            ownership.Unregister(owner);
        }

        [Test]
        public void ConfirmedStructureSuppliesMissingLiveObjectAndSuppressesPredictedObjectBeforeVisibilityAndReferenceEncoding()
        {
            var confirmed = _store.Create();
            var confirmedId = confirmed.InstanceId;
            var confirmedMetadata = confirmed.CreateReadProjection(new Dictionary<uint, GameRuntimeComponent> { [_selectedType] = Value(100) });
            Assert.That(_store.Remove(confirmedId), Is.True);
            var predicted = _store.Create();
            predicted.AddOrReplaceById(_selectedType, Value(999));
            var ordinary = _store.Create();
            Assert.That(_store.AttachChild(_root.InstanceId, predicted.InstanceId), Is.True);
            Assert.That(_store.AttachChild(_root.InstanceId, ordinary.InstanceId), Is.True);
            _store.FlushToQuiescence();
            var owner = new object();
            var ownership = _store.TemporalOwnership;
            ownership.Register(owner, () => { });
            Assert.That(ownership.TryClaimStructure(owner, confirmedId), Is.True);
            Assert.That(ownership.TryClaimStructure(owner, predicted.InstanceId), Is.True);
            var sourceCalls = 0;
            ownership.RegisterAuthoritativeStructureSource(owner, () =>
            {
                sourceCalls++;
                return new[]
                {
                    new RuntimeStoreAuthoritativeObject(confirmedId, confirmedMetadata.CreateReadProjection(new Dictionary<uint, GameRuntimeComponent> { [_selectedType] = Value(100) }), _root.InstanceId, 1),
                    new RuntimeStoreAuthoritativeObject(predicted.InstanceId, null, _root.InstanceId, 0),
                };
            });
            var visibleIds = new List<long>();

            var topology = RuntimeProjectedStoreSnapshotBuilder.Build(_store, 1, (connectionId, store, objectId) =>
            {
                visibleIds.Add(objectId);
                return objectId != ordinary.InstanceId;
            });

            Assert.That(sourceCalls, Is.EqualTo(1));
            Assert.That(topology.Count, Is.EqualTo(1));
            Assert.That(topology.TryGet(confirmedId, out var node), Is.True);
            Assert.That(node.ParentObjectId, Is.EqualTo(_root.InstanceId));
            Assert.That(node.SiblingIndex, Is.Zero);
            Assert.That(visibleIds.Contains(predicted.InstanceId), Is.False);
            Assert.That(topology.Authority.TryTakeRO(confirmedId, out var confirmedRead), Is.True);
            Assert.That(confirmedRead.TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(100));
            Assert.That(topology.Authority.TryTakeRO(predicted.InstanceId, out _), Is.False);
            Assert.That(topology.Authority.TryTakeRO(ordinary.InstanceId, out var ordinaryRead), Is.True);
            Assert.That(ordinaryRead, Is.SameAs(ordinary));
            Assert.That(_store.TryTakeRO(confirmedId, out _), Is.False);
            Assert.That(_store.TryTakeRO(predicted.InstanceId, out _), Is.True);
            var network = RuntimeNetworkPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm);
            var confirmedReference = new RuntimeInstance { StoreId = _store.Id, Id = confirmedId, Epoch = _store.Epoch };
            Assert.That(network.RuntimeInstancesEqual(confirmedReference, confirmedReference), Is.True);
            var predictedReference = predicted.RuntimeInstance;
            Assert.Throws<InvalidOperationException>(() => network.RuntimeInstancesEqual(predictedReference, predictedReference));
            ownership.UnregisterAuthoritativeStructureSource(owner);
            Assert.Throws<InvalidOperationException>(() => _store.TakeAuthoritativeReadView());
            ownership.Unregister(owner);
        }

        [Test]
        public void HiddenPairOwnerWithoutConfirmedValuesDoesNotBlockVisibleBaselineOrUnrelatedRead()
        {
            var hidden = _store.Create();
            hidden.AddOrReplaceById(_selectedType, Value(999));
            _store.FlushToQuiescence();
            var owner = new object();
            var ownership = _store.TemporalOwnership;
            ownership.Register(owner, () => { });
            Assert.That(ownership.TryClaim(owner, hidden.InstanceId, _selectedType), Is.True);
            var sourceCalls = 0;
            ownership.RegisterAuthoritativeSource(owner, (objectId, typeId) =>
            {
                sourceCalls++;
                throw new InvalidOperationException("Injected unavailable hidden confirmed baseline.");
            });

            var topology = RuntimeProjectedStoreSnapshotBuilder.Build(_store, 1, (connectionId, store, objectId) => objectId != hidden.InstanceId);
            var baseline = CreateProjection((connectionId, store, objectId) => objectId != hidden.InstanceId).BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _);

            Assert.That(topology.Count, Is.Zero);
            Assert.That(baseline.Spawns, Is.Empty);
            Assert.That(_store.TakeAuthoritativeReadObject(_root), Is.SameAs(_root));
            Assert.That(sourceCalls, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => topology.Authority.TryTakeRO(hidden.InstanceId, out _));
            Assert.That(sourceCalls, Is.EqualTo(1));
            ownership.Unregister(owner);
        }

        [Test]
        public void AuthoritativeViewCachesValuesAndRejectsConfirmedVersionChangesBeforeMaterialization()
        {
            var owner = new object();
            var ownership = _store.TemporalOwnership;
            ownership.Register(owner, () => { });
            Assert.That(ownership.TryClaim(owner, _root.InstanceId, _selectedType), Is.True);
            var confirmedVersion = 1UL;
            var sourceCalls = 0;
            ownership.RegisterAuthoritativeSource(owner, (objectId, typeId) =>
            {
                sourceCalls++;
                return Value(100);
            }, () => confirmedVersion);
            var first = _store.TakeAuthoritativeReadView();
            var stale = _store.TakeAuthoritativeReadView();

            Assert.That(first.TryTakeRO(_root.InstanceId, out var value), Is.True);
            Assert.That(first.TryTakeRO(_root.InstanceId, out var repeated), Is.True);
            Assert.That(repeated, Is.SameAs(value));
            Assert.That(sourceCalls, Is.EqualTo(1));
            confirmedVersion++;
            Assert.Throws<InvalidOperationException>(() => stale.TryTakeRO(_root.InstanceId, out _));
            Assert.That(sourceCalls, Is.EqualTo(1));
            ownership.Unregister(owner);
        }

        [Test]
        public void RepeatedStructuralUndoFailureReturnsRecoveryFailedUntilH0CanBeRestored()
        {
            var lifecycle = new RuntimeTemporalReadLifecycleProbe { FailApply = true, UndoFailures = 2 };
            var budget = CreateLifecycleState(lifecycle);
            var head = _state.Head;
            var original = _root.TakeRO<RuntimeSnapshotFixture_GRC>();
            using var candidate = RemoveCandidate();
            AssertSuccess(_state.PreparePublication(candidate, RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm), out var prepared));
            using var plan = prepared;

            Assert.That(plan.Commit(), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));
            var retainedBytes = budget.RetainedBytes;
            var retainedReaders = budget.ActiveReadLeases;
            Assert.That(_state.Recover(RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm)), Is.EqualTo(RuntimeTemporalHistoryResult.RecoveryFailed));

            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.RecoveryFailed));
            Assert.That(_state.Head, Is.EqualTo(head));
            Assert.That(_state.StructuralRecovery, Is.Not.Null);
            Assert.That(budget.RetainedBytes, Is.EqualTo(retainedBytes));
            Assert.That(budget.ActiveReadLeases, Is.EqualTo(retainedReaders));
            Assert.That(lifecycle.NativeBalance, Is.EqualTo(1));
            Assert.That(lifecycle.DisposeCalls, Is.Zero);
            AssertSuccess(_state.Recover(RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm)));
            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(_state.StructuralRecovery, Is.Null);
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>(), Is.SameAs(original));
            Assert.That(original.Count, Is.EqualTo(10));
            Assert.That(_store.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(_root.InstanceId).Count, Is.EqualTo(100));
            Assert.That(lifecycle.NativeBalance, Is.Zero);
            Assert.That(lifecycle.DisposeCalls, Is.EqualTo(1));
            Assert.That(budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void ThrowingPreparedLifecycleDisposeCannotLeaveCommittedPublicationOrBudgetOpen()
        {
            var lifecycle = new RuntimeTemporalReadLifecycleProbe { FailDispose = true };
            var budget = CreateLifecycleState(lifecycle);
            using var candidate = RemoveCandidate();
            AssertSuccess(_state.PreparePublication(candidate, RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, _store.Realm), out var prepared));
            using var plan = prepared;
            LogAssert.Expect(LogType.Exception, new Regex("Injected prepared lifecycle disposal failure"));

            AssertSuccess(plan.Commit());

            Assert.That(plan.State, Is.EqualTo(RuntimeTemporalPublicationState.Committed));
            Assert.That(_state.Status, Is.EqualTo(RuntimeTemporalStateStatus.Ready));
            Assert.That(_store.TemporalOwnership.IsPublishing(_history), Is.False);
            Assert.That(_store.TemporalOwnership.HasClosedWrites, Is.False);
            Assert.That(_root.TakeRO<RuntimeSnapshotFixture_GRC>(), Is.Null);
            Assert.That(lifecycle.DisposeCalls, Is.EqualTo(1));
            Assert.That(budget.ActiveReadLeases, Is.Zero);
            _state.Dispose();
            _history.Dispose();
            Assert.That(budget.RetainedBytes, Is.Zero);
        }

        private RuntimeTemporalHistoryBudget CreateLifecycleState(RuntimeTemporalReadLifecycleProbe lifecycle)
        {
            var budget = new RuntimeTemporalHistoryBudget(1_000_000, 64);
            _history = new RuntimeTemporalHistory(_codecs, budget, 4, 4, new RuntimeTemporalStoreSelection(_store, typeof(RuntimeSnapshotFixture_GRC)));
            AssertSuccess(_history.TryEnrol<RuntimeSnapshotFixture_GRC>(_store, _root.InstanceId, out _selected));
            AssertSuccess(_history.TryBindLifecycle(_store, _root.InstanceId, lifecycle, out _));
            AssertSuccess(_history.CaptureCompleted(1, out var captured));
            AssertSuccess(_history.TryCreateState(captured, out _state));
            AssertSuccess(_history.TryRead(captured, out var initial));
            using (initial)
            {
                AssertSuccess(_state.BeginConfirmed(default, 2, new[] { new RuntimeTemporalStoreRevision(_store, _store.StoreRevision) }, out var workspace));
                using (workspace)
                {
                    AssertSuccess(workspace.RestoreStructure(initial));
                    AssertSuccess(workspace.Set(_selected, Value(100)));
                    AssertSuccess(workspace.CommitConfirmed(out _));
                }
            }
            return budget;
        }

        private RuntimeTemporalCandidate RemoveCandidate()
        {
            AssertSuccess(_state.BeginPrediction(_state.Confirmed, 3, out var workspace));
            using (workspace)
            {
                AssertSuccess(workspace.Remove(_selected));
                AssertSuccess(workspace.Seal(out var candidate));
                return candidate;
            }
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

        private RuntimeServerStoreProjection CreateProjection(RuntimeObjectVisibility visibility = null)
        {
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Register(_selectedType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Register(_ordinaryType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Seal(new[] { _selectedType, _ordinaryType });
            var assetLock = new GameAssetLibraryLock().Seal();
            var catalog = RuntimeSessionAssetCatalog.FromLock(assetLock);
            var templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            var descriptor = new RuntimeSessionDescriptor { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = nameof(RuntimeTemporalAuthoritativeReadTests), RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), ResourceCatalogHash = "resources", StateStreamCatalogHash = streams.CatalogHash };
            var manifest = new RuntimeSessionManifestTemplate(descriptor, catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _store.Id, StoreGeneration = _store.StoreGeneration } });
            return new RuntimeServerStoreProjection(new RuntimeProtocolContext(manifest, catalog, assetLock, templates, _codecs, policies, _session.World, streams, isObjectVisible: visibility, life: _session.Life));
        }

        private Dictionary<uint, GameRuntimeComponent> ReadPatch(IReadOnlyDictionary<uint, GameRuntimeComponent> baseline, RuntimeObjectPatch patch) => new RuntimeObjectPatchEngine(_codecs, RuntimeTemplatePatchCodecContext.Instance).ApplyPatch(baseline, patch);
        private RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { count + 1 }, Patch = new RuntimeObjectPatch(_codecs.SchemaHash) };
        private static void AssertSuccess(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));
    }

    public class RuntimeTemporalReadLifecycleProbe : RuntimeTemporalLifecycleOwner
    {
        public bool FailApply;
        public bool FailDispose;
        public int UndoFailures;
        public int NativeBalance;
        public int DisposeCalls;
        public override RuntimeTemporalPreparedLifecycle Prepare(RuntimeTemporalLifecycleRequest request) => new RuntimeTemporalReadPreparedProbe(this, request);
    }

    public class RuntimeTemporalReadPreparedProbe : RuntimeTemporalPreparedLifecycle
    {
        private readonly RuntimeTemporalReadLifecycleProbe _owner;
        private readonly RuntimeTemporalLifecycleRequest _request;
        private bool _applied;
        private bool _disposed;
        public override GameRuntimeObject TargetObject => _request.CurrentObject;
        public override long EstimatedBytes => 128;

        public RuntimeTemporalReadPreparedProbe(RuntimeTemporalReadLifecycleProbe owner, RuntimeTemporalLifecycleRequest request)
        {
            _owner = owner;
            _request = request;
        }

        public override GameRuntimeComponent Component(uint typeId) => null;

        public override void Apply()
        {
            _applied = true;
            _owner.NativeBalance++;
            if (_owner.FailApply)
                throw new InvalidOperationException("Injected partial native application failure.");
        }

        public override void Undo()
        {
            if (_owner.UndoFailures > 0)
            {
                _owner.UndoFailures--;
                throw new InvalidOperationException("Injected repeated native undo failure.");
            }
            if (!_applied)
                return;
            _applied = false;
            _owner.NativeBalance--;
        }

        public override void Complete() { }

        public override void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _owner.DisposeCalls++;
            if (_owner.FailDispose)
                throw new InvalidOperationException("Injected prepared lifecycle disposal failure.");
        }
    }
}

#endif
