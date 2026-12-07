#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeTemporalCompatibilityTests
    {
        private readonly RuntimeComponentValueSnapshotTests _generated = new();
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _codecs;
        private IDisposable _registryScope;
        private RuntimeStore _first;
        private RuntimeStore _second;
        private RuntimeTemporalComponentHandle _firstHandle;
        private RuntimeTemporalComponentHandle _secondHandle;
        private GameAssetTemplateCache _templates;
        private GameAssetLibraryLock _assetLock;
        private GameAsset _asset;
        private RuntimeSessionTestScope _session;
        private GameObject _coroutineParent;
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
                _coroutineParent = new GameObject(nameof(RuntimeTemporalCompatibilityTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _session = new RuntimeSessionTestScope(label: nameof(RuntimeTemporalCompatibilityTests), preserveInstalledRuntimeTypes: true);
            _first = _session.Session.Stores.GetOrAddRuntimeStore("compatibility-first");
            _second = _session.Session.Stores.GetOrAddRuntimeStore("compatibility-second");
            Initialize(_first, 10, 70);
            Initialize(_second, 20, 80);
            _templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            _assetLock = new GameAssetLibraryLock().Seal();
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            _session?.Dispose();
            _session = null;
            _registryScope?.Dispose();
            _registryScope = null;
            if (_asset != null)
                Object.DestroyImmediate(_asset);
            _asset = null;
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _coroutineParent = null;
        }

        [OneTimeTearDown]
        public void ReleaseGeneratedCompilerFiles() => _generated.ReleaseCompilerFiles();

        [TestCase(false)]
        [TestCase(true)]
        public void OrdinaryInputReceiptAndLocalTemporalPublicationHaveIndependentOrderingAndRevisions(bool receiptFirst)
        {
            var state = CreateState();
            var head = state.Head;
            var firstRevision = _first.StoreRevision;
            var secondRevision = _second.StoreRevision;
            var schema = InputSchema();
            var inputs = Own(new RuntimeInputCoordinator(schema, _session.Life));
            var receipts = new List<RuntimeInputReceipt>();
            RuntimeInputCompletion pending = null;
            var executions = 0;
            var committedTypes = new List<uint>();
            _first.CommittedBatch += batch =>
            {
                foreach (var change in batch.ComponentChanges)
                {
                    committedTypes.Add(change.Dirty.CompTypeId);
                }
            };
            _second.CommittedBatch += batch =>
            {
                foreach (var change in batch.ComponentChanges)
                {
                    committedTypes.Add(change.Dirty.CompTypeId);
                }
            };
            Own(inputs.Register<RuntimeInputCoordinatorTestCommand>((command, context, completion) => command.Executor = () =>
            {
                executions++;
                pending = completion;
                ChangeOrdinary(_first, 71);
                ChangeOrdinary(_second, 81);
            }, AcceptInput, 64, new RuntimeCommandRatePolicy(100, 100)));
            var authority = new RuntimeCommandAuthority(7, true, generation => generation == _first.StoreGeneration || generation == _second.StoreGeneration, _first.StoreGeneration);
            Assert.That(inputs.DispatchLocal(Input(1), authority, receipts.Add, () => true), Is.EqualTo(1));
            Assert.That(pending.IsPending, Is.True);
            Assert.That(receipts, Is.Empty);
            var candidate = Candidate(state, 111, 222, 9001);
            if (receiptFirst)
            {
                pending.Processed(_first, _second);
                inputs.FlushCompletions();
                Assert.That(state.Head, Is.EqualTo(head));
                Assert.That(receipts, Has.Count.EqualTo(1));
            }

            AssertSuccess(Prepare(state, candidate).Commit());

            Assert.That(state.Head.Version, Is.EqualTo(head.Version + 1));
            Assert.That(state.Head.Boundary, Is.EqualTo(9001));
            if (!receiptFirst)
            {
                Assert.That(receipts, Is.Empty, "A local head publication is not final Input completion.");
                Assert.That(_first.StoreRevision, Is.EqualTo(firstRevision));
                Assert.That(_second.StoreRevision, Is.EqualTo(secondRevision));
                pending.Processed(_first, _second);
                inputs.FlushCompletions();
            }
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(receipts, Has.Count.EqualTo(1));
            Assert.That(receipts[0].Accepted, Is.True);
            Assert.That(receipts[0].InputSequence, Is.EqualTo(1));
            Assert.That(receipts[0].CommittedThrough, Is.EqualTo(1));
            Assert.That(receipts[0].Stores, Has.Length.EqualTo(2));
            Assert.That(receipts[0].Stores.Single(value => value.Store.StoreId.Equals(_first.Id)).StoreRevision, Is.EqualTo(firstRevision + 1));
            Assert.That(receipts[0].Stores.Single(value => value.Store.StoreId.Equals(_second.Id)).StoreRevision, Is.EqualTo(secondRevision + 1));
            Assert.That(committedTypes, Is.EqualTo(new[] { _ordinaryType, _ordinaryType }));
            Assert.That(_first.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(RuntimeStore.STORE_ROOT_OBJECT_ID).Count, Is.EqualTo(100));
            Assert.That(_second.TakeAuthoritativeRO<RuntimeSnapshotFixture_GRC>(RuntimeStore.STORE_ROOT_OBJECT_ID).Count, Is.EqualTo(200));
            inputs.FlushCompletions();
            AssertSuccess(Prepare(state, Candidate(state, 333, 444, 9002)).Commit());
            Assert.That(receipts, Has.Count.EqualTo(1));
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(_first.StoreRevision, Is.EqualTo(firstRevision + 1));
            Assert.That(_second.StoreRevision, Is.EqualTo(secondRevision + 1));
        }

        [Test]
        public void CandidateAbortAndPublicationRetryCannotRewriteOrReplayAuthoritativeJournalEntries()
        {
            var state = CreateState();
            var scope = new RuntimeCommandJournalScope(_first.Id, _second.Id);
            var journal = new RuntimeCommandJournal(() => 1d);
            journal.ConfigureWindow("cohort", scope, new RuntimeCommandJournalRetentionPolicy(16, 4096, 60));
            var bus = new RuntimeCommandsBus(RuntimeCommandsBusMode.ExternalTickBarrier, journal: journal);
            var schema = InputSchema();
            var inputPayload = schema.Encode(Input(7), RuntimeNetworkPatchCodecContext.ForActiveRealm(_session.Session, StoreRealm.Server), out var typeId);
            var outcomePayload = schema.Encode(Input(8), RuntimeNetworkPatchCodecContext.ForActiveRealm(_session.Session, StoreRealm.Server), out _);
            journal.AppendInput(5, new RuntimeEncodedCommand(typeId, 1, inputPayload), scope);
            bus.AppendOutcomeBatch(5, new RuntimeEncodedCommand(typeId, 1, outcomePayload), scope);
            var recorded = journal.ReadAfter("cohort", 0).Entries.ToArray();
            var records = 0;
            var executions = 0;
            bus.JournalEntryRecorded += _ => records++;
            bus.BeforeExecute += _ => executions++;
            var originalHead = state.Head;
            var baseline = state.Confirmed;
            var discarded = Candidate(state, 111, 222);
            discarded.Dispose();
            var failed = Prepare(state, Candidate(state, 333, 444));

            Assert.That(failed.Commit(() => RuntimeTemporalHistoryResult.IncompleteState), Is.EqualTo(RuntimeTemporalHistoryResult.IncompleteState));
            Assert.That(state.Head, Is.EqualTo(originalHead));
            AssertSuccess(Prepare(state, Candidate(state, 555, 666)).Commit());

            var after = journal.ReadAfter("cohort", 0);
            Assert.That(after.Succeeded, Is.True);
            Assert.That(bus.JournalSequence, Is.EqualTo(2));
            Assert.That(after.Entries, Has.Count.EqualTo(2));
            for (var i = 0; i < recorded.Length; i++)
            {
                Assert.That(after.Entries[i].Sequence, Is.EqualTo(recorded[i].Sequence));
                Assert.That(after.Entries[i].ApplyBeforeTick, Is.EqualTo(5));
                Assert.That(after.Entries[i].Scope, Is.EqualTo(scope));
                Assert.That(after.Entries[i].EncodedCommand.TypeId, Is.EqualTo(recorded[i].EncodedCommand.TypeId));
                Assert.That(after.Entries[i].EncodedCommand.CodecVersion, Is.EqualTo(recorded[i].EncodedCommand.CodecVersion));
                Assert.That(after.Entries[i].EncodedCommand.Payload, Is.EqualTo(recorded[i].EncodedCommand.Payload));
            }
            Assert.That(records, Is.Zero);
            Assert.That(executions, Is.Zero);
            Assert.That(bus.QueuedCount, Is.Zero);
            Assert.That(state.Confirmed, Is.EqualTo(baseline));
            Assert.That(state.Head.Version, Is.EqualTo(originalHead.Version + 1));
        }

        [Test]
        public void FirstStoreCallbackExportsConfirmedCohortWhileCheckpointWaitsForPublicationGuard()
        {
            var state = CreateState();
            ChangeOrdinary(_first, 71);
            ChangeOrdinary(_second, 81);
            _first.FlushToQuiescence();
            _second.FlushToQuiescence();
            var firstRevision = _first.StoreRevision;
            var secondRevision = _second.StoreRevision;
            var projection = Projection();
            var checkpoint = Checkpoint();
            var callbacks = 0;
            _first.ComponentChanges += changes =>
            {
                callbacks++;
                Assert.That(_first.TakeRootRO().TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(111));
                Assert.That(_second.TakeRootRO().TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(222));
                var firstBaseline = projection.BuildBaseline(_first, 1, 1, new RuntimeConnectionStoreShadow(), out _);
                var secondBaseline = projection.BuildBaseline(_second, 1, 1, new RuntimeConnectionStoreShadow(), out _);
                AssertRoot(firstBaseline.RootPatch, 100, 71);
                AssertRoot(secondBaseline.RootPatch, 200, 81);
                Assert.That(firstBaseline.StoreRevision, Is.EqualTo(firstRevision));
                Assert.That(secondBaseline.StoreRevision, Is.EqualTo(secondRevision));
                using var blocked = new RuntimeReplayCheckpointWriter();
                Assert.Throws<RuntimeStoreWriteBusyException>(() => checkpoint.Capture(blocked));
                Assert.That(blocked.ToArray(), Is.Empty);
            };

            AssertSuccess(Prepare(state, Candidate(state, 111, 222)).Commit());

            Assert.That(callbacks, Is.EqualTo(1));
            using var writer = new RuntimeReplayCheckpointWriter();
            checkpoint.Capture(writer);
            var captured = ReadCheckpoint(writer.ToArray());
            Assert.That(captured, Has.Count.EqualTo(2));
            AssertRoot(Decode(captured[_first.Id.ToString()].RootPatchPayload), 100, 71);
            AssertRoot(Decode(captured[_second.Id.ToString()].RootPatchPayload), 200, 81);
            Assert.That(captured[_first.Id.ToString()].CapturedRevision, Is.EqualTo(firstRevision));
            Assert.That(captured[_second.Id.ToString()].CapturedRevision, Is.EqualTo(secondRevision));
            Assert.That(_first.StoreRevision, Is.EqualTo(firstRevision));
            Assert.That(_second.StoreRevision, Is.EqualTo(secondRevision));
        }

        [Test]
        public void ActualStructuralHeadCannotLeakOppositePresenceIntoVisibilityReplicationOrCheckpoint()
        {
            var assetKey = CreateAsset();
            var confirmedObject = _first.Spawn(new GameAssetInstance(Hash128.Compute("compatibility-confirmed"), new GameAssetReference(assetKey), null), _assetLock, _templates, parentId: RuntimeStore.STORE_ROOT_OBJECT_ID);
            var predictedObject = _first.Spawn(new GameAssetInstance(Hash128.Compute("compatibility-predicted"), new GameAssetReference(assetKey), null), _assetLock, _templates, parentId: RuntimeStore.STORE_ROOT_OBJECT_ID);
            confirmedObject.AddOrReplaceById(_selectedType, Value(10));
            predictedObject.AddOrReplaceById(_selectedType, Value(20));
            _first.FlushToQuiescence();
            var lifecycle = new RuntimeTemporalStructureOwnerProbe();
            var history = Own(new RuntimeTemporalHistory(_codecs, new RuntimeTemporalHistoryBudget(2_000_000, 128), 4, 8, new RuntimeTemporalStoreSelection(_first, typeof(RuntimeSnapshotFixture_GRC))));
            AssertSuccess(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_first, confirmedObject.InstanceId, out var confirmedComponent));
            AssertSuccess(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_first, predictedObject.InstanceId, out var predictedComponent));
            AssertSuccess(history.TryOwnObject(_first, confirmedObject.InstanceId, lifecycle, out var confirmedSlot));
            AssertSuccess(history.TryOwnObject(_first, predictedObject.InstanceId, lifecycle, out var predictedSlot));
            AssertSuccess(history.CaptureCompleted(1, out var capture));
            AssertSuccess(history.TryRead(capture, out var initial));
            using (initial)
            {
                AssertSuccess(history.TryCreateState(capture, out var created));
                var state = Own(created);
                AssertSuccess(state.BeginConfirmed(default, 2, new[] { new RuntimeTemporalStoreRevision(_first, _first.StoreRevision) }, out var ingest));
                using (ingest)
                {
                    AssertSuccess(ingest.RestoreStructure(initial));
                    AssertSuccess(ingest.Despawn(predictedSlot));
                    AssertSuccess(ingest.Set(confirmedComponent, Value(100)));
                    AssertSuccess(ingest.CommitConfirmed(out _));
                }
                var definition = Enumerable.Range(0, initial.ObjectCount).Select(initial.TakeObject).Single(value => value.Handle.Equals(predictedSlot)).WithPosition(RuntimeStore.STORE_ROOT_OBJECT_ID, 0, false);
                AssertSuccess(state.BeginPrediction(state.Confirmed, 3, out var prediction));
                using (prediction)
                {
                    AssertSuccess(prediction.Despawn(confirmedSlot));
                    AssertSuccess(prediction.Spawn(predictedSlot, definition));
                    AssertSuccess(prediction.Set(predictedComponent, Value(222)));
                    AssertSuccess(prediction.Seal(out var candidate));
                    Own(candidate);
                    AssertSuccess(Prepare(state, candidate).Commit());
                }
                Assert.That(_first.TryTakeRO(confirmedObject.InstanceId, out _), Is.False);
                Assert.That(_first.TakeRO(predictedObject.InstanceId).TakeRO<RuntimeSnapshotFixture_GRC>().Count, Is.EqualTo(222));
                var visible = true;
                var visibleIds = new List<long>();
                var projection = Projection((connectionId, store, objectId) =>
                {
                    visibleIds.Add(objectId);
                    return visible;
                });
                var shadow = new RuntimeConnectionStoreShadow();
                var baseline = projection.BuildBaseline(_first, 1, 1, shadow, out var membership);
                Assert.That(baseline.Spawns.Select(value => value.ObjectId), Is.EqualTo(new[] { confirmedObject.InstanceId }));
                Assert.That(ReadValues(baseline.Spawns.Single().Overrides)[_selectedType], Is.TypeOf<RuntimeSnapshotFixture_GRC>());
                Assert.That(((RuntimeSnapshotFixture_GRC)ReadValues(baseline.Spawns.Single().Overrides)[_selectedType]).Count, Is.EqualTo(100));
                Assert.That(visibleIds.Contains(predictedObject.InstanceId), Is.False);
                var replication = new RuntimeConnectionStoreReplicationState(baseline.Store, baseline.StoreRevision);
                replication.BeginBaseline(baseline.StoreRevision, new RuntimeStoreBaselineCodec(_codecs).Encode(baseline), membership);
                visible = false;
                var interest = projection.BuildInterestDelta(_first, 1, replication, shadow, 1, out var enters, out var leaves);
                Assert.That(interest, Is.Not.Null);
                Assert.That(enters, Is.Empty);
                Assert.That(leaves.Select(value => value.ObjectId), Is.EqualTo(new[] { confirmedObject.InstanceId }));
                Assert.That(interest.Operations.Single().ObjectId, Is.EqualTo(confirmedObject.InstanceId));
                using var writer = new RuntimeReplayCheckpointWriter();
                Checkpoint().Capture(writer);
                var checkpoint = ReadCheckpoint(writer.ToArray())[_first.Id.ToString()];
                Assert.That(checkpoint.Objects.Select(value => value.ObjectId), Is.EqualTo(new[] { confirmedObject.InstanceId }));
                Assert.That(checkpoint.Objects.Single().ParentObjectId, Is.EqualTo(RuntimeStore.STORE_ROOT_OBJECT_ID));
                Assert.That(checkpoint.Objects.Single().SiblingIndex, Is.Zero);
                Assert.That(((RuntimeSnapshotFixture_GRC)ReadValues(Decode(checkpoint.Objects.Single().PatchPayload))[_selectedType]).Count, Is.EqualTo(100));
                Assert.That(checkpoint.CapturedRevision, Is.EqualTo(_first.StoreRevision));
            }
        }

        private RuntimeTemporalState CreateState()
        {
            var history = Own(new RuntimeTemporalHistory(_codecs, new RuntimeTemporalHistoryBudget(2_000_000, 128), 4, 8, new RuntimeTemporalStoreSelection(_first, typeof(RuntimeSnapshotFixture_GRC)), new RuntimeTemporalStoreSelection(_second, typeof(RuntimeSnapshotFixture_GRC))));
            AssertSuccess(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_first, RuntimeStore.STORE_ROOT_OBJECT_ID, out _firstHandle));
            AssertSuccess(history.TryEnrol<RuntimeSnapshotFixture_GRC>(_second, RuntimeStore.STORE_ROOT_OBJECT_ID, out _secondHandle));
            AssertSuccess(history.CaptureCompleted(1, out var captured));
            AssertSuccess(history.TryCreateState(captured, out var created));
            var state = Own(created);
            AssertSuccess(state.BeginConfirmed(default, 2, Dependencies(), out var ingest));
            using (ingest)
            {
                AssertSuccess(ingest.Set(_firstHandle, Value(100)));
                AssertSuccess(ingest.Set(_secondHandle, Value(200)));
                AssertSuccess(ingest.CommitConfirmed(out _));
            }
            return state;
        }

        private RuntimeTemporalCandidate Candidate(RuntimeTemporalState state, int first, int second, ulong boundary = 3)
        {
            AssertSuccess(state.BeginPrediction(state.Confirmed, boundary, out var workspace));
            using (workspace)
            {
                AssertSuccess(workspace.Set(_firstHandle, Value(first)));
                AssertSuccess(workspace.Set(_secondHandle, Value(second)));
                AssertSuccess(workspace.Seal(out var candidate));
                return Own(candidate);
            }
        }

        private RuntimeTemporalPublication Prepare(RuntimeTemporalState state, RuntimeTemporalCandidate candidate)
        {
            AssertSuccess(state.PreparePublication(candidate, RuntimePersistentPatchCodecContext.ForActiveRealm(_session.Session, StoreRealm.Server), out var plan));
            return Own(plan);
        }

        private RuntimeServerStoreProjection Projection(RuntimeObjectVisibility visibility = null)
        {
            var catalog = RuntimeSessionAssetCatalog.FromLock(_assetLock);
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Register(_selectedType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Register(_ordinaryType, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Seal(new[] { _selectedType, _ordinaryType });
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            var descriptor = new RuntimeSessionDescriptor { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = nameof(RuntimeTemporalCompatibilityTests), RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), ResourceCatalogHash = "resources", StateStreamCatalogHash = streams.CatalogHash };
            var manifest = new RuntimeSessionManifestTemplate(descriptor, catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _first.Id, StoreGeneration = _first.StoreGeneration }, new RuntimeStoreCatalogEntry { StoreId = _second.Id, StoreGeneration = _second.StoreGeneration } });
            return new RuntimeServerStoreProjection(new RuntimeProtocolContext(manifest, catalog, _assetLock, _templates, _codecs, policies, _session.World, streams, isObjectVisible: visibility, life: _session.Life));
        }

        private RuntimeStoresReplayCheckpointParticipant Checkpoint() => RuntimeStoresReplayCheckpointParticipant.ForSession(_session.Session, StoreRealm.Server, _assetLock, _templates, new RuntimeReplayStoreScope(new[] { _first.Id, _second.Id }));
        private RuntimeTemporalStoreRevision[] Dependencies() => new[] { new RuntimeTemporalStoreRevision(_first, _first.StoreRevision), new RuntimeTemporalStoreRevision(_second, _second.StoreRevision) };

        private GameAssetKey CreateAsset()
        {
            _asset = ScriptableObject.CreateInstance<GameAsset>();
            var key = new GameAssetKey("tests", "runtime", "temporal_compatibility", "1.0.0");
            _asset.ResetToDefault(key, Hash128.Compute("temporal-compatibility-asset"));
            var blueprint = _templates.GetOrCreate(new GameAssetReference(key), _asset);
            _assetLock = new GameAssetLibraryLock();
            _assetLock.Set(key, new GameAssetLibraryLockEntry(key, _asset.GUID, blueprint.Asset.MaterializedContentHash, _asset));
            _assetLock.Seal();
            return key;
        }

        private void Initialize(RuntimeStore store, int selected, int ordinary)
        {
            var root = store.TakeRootRW();
            root.AddOrReplaceById(_selectedType, Value(selected));
            root.AddOrReplaceById(_ordinaryType, new RuntimeSnapshotReadonlyFixture_GRC { Value = new RuntimeSnapshotReadonlyValue(ordinary) });
            store.FlushToQuiescence();
        }

        private void ChangeOrdinary(RuntimeStore store, int number)
        {
            store.TakeRootRO().TakeRO<RuntimeSnapshotReadonlyFixture_GRC>().Value = new RuntimeSnapshotReadonlyValue(number);
            store.SetDirty(RuntimeStore.STORE_ROOT_OBJECT_ID, _ordinaryType);
        }

        private RuntimeCommandSchemaRegistry InputSchema()
        {
            var schema = new RuntimeCommandSchemaRegistry();
            schema.Register(new RuntimeInputCoordinatorTestCodec(), 1, new string('a', 64));
            schema.Seal();
            return schema;
        }

        private GameRuntimeCommand Input(int number)
        {
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputCoordinatorTestCommand { Value = number });
            return command;
        }

        private Dictionary<string, RuntimeStoresReplayStoreSnapshot> ReadCheckpoint(byte[] payload)
        {
            using var reader = new RuntimeReplayCheckpointReader(payload);
            var stores = new Dictionary<string, RuntimeStoresReplayStoreSnapshot>();
            var count = reader.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var id = reader.ReadString();
                var store = new RuntimeStoresReplayStoreSnapshot { StoreId = new FixedString32Bytes(id), Realm = (StoreRealm)reader.ReadByte(), NetDirection = (StoreNetDir)reader.ReadByte(), CapturedRevision = reader.ReadUInt64(), NextObjectId = reader.ReadInt64(), HasRoot = reader.ReadBoolean(), RootPatchPayload = reader.ReadBytes() };
                var objects = reader.ReadInt32();
                for (var c = 0; c < objects; c++)
                {
                    store.Objects.Add(new RuntimeStoresReplayObjectSnapshot { ObjectId = reader.ReadInt64(), InstanceGuid = Hash128.Parse(reader.ReadString()), ParentObjectId = reader.ReadInt64(), SiblingIndex = reader.ReadInt32(), ExactAssetKey = new GameAssetKey(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString()), AssetGuid = Hash128.Parse(reader.ReadString()), MaterializedContentHash = reader.ReadString(), PatchPayload = reader.ReadBytes() });
                }
                stores.Add(id, store);
            }
            return stores;
        }

        private void AssertRoot(RuntimeObjectPatch patch, int selected, int ordinary)
        {
            var values = ReadValues(patch);
            Assert.That(((RuntimeSnapshotFixture_GRC)values[_selectedType]).Count, Is.EqualTo(selected));
            Assert.That(((RuntimeSnapshotReadonlyFixture_GRC)values[_ordinaryType]).Value.Number, Is.EqualTo(ordinary));
        }

        private Dictionary<uint, GameRuntimeComponent> ReadValues(RuntimeObjectPatch patch) => new RuntimeObjectPatchEngine(_codecs, RuntimeTemplatePatchCodecContext.Instance).ApplyPatch(null, patch);
        private RuntimeObjectPatch Decode(byte[] payload) => new RuntimeObjectPatchBinaryCodec().Decode(payload);
        private RuntimeSnapshotFixture_GRC Value(int count) => new() { Count = count, Numbers = new List<int> { count + 1 }, Indices = new[] { 3, 5 }, Nested = new RuntimeSnapshotNestedValue { Entries = new List<int> { 7 } }, Patch = new RuntimeObjectPatch(_codecs.SchemaHash) };
        private RuntimeCommandRejectCode AcceptInput(in RuntimeInputCoordinatorTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None;
        private static void AssertSuccess(RuntimeTemporalHistoryResult result) => Assert.That(result, Is.EqualTo(RuntimeTemporalHistoryResult.Success));

        private T Own<T>(T value) where T : IDisposable
        {
            _owned.Add(value);
            return value;
        }
    }
}
#endif
