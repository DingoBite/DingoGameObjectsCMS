#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class RuntimeInterestReferenceTestComponent : GameRuntimeComponent, IStoreDataDirty
    {
        public RuntimeInstance Target;
        public int Value;
    }

    public class RuntimeInterestReferenceTestCodec : RuntimeComponentPatchCodec<RuntimeInterestReferenceTestComponent>
    {
        public override uint FieldCount => 2;

        public RuntimeInterestReferenceTestCodec(uint componentTypeId) : base(componentTypeId) { }
        public override bool HasField(uint fieldId) => fieldId is 1 or 2;

        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field)
        {
            field = fieldId == 1 ? typeof(RuntimeInterestReferenceTestComponent).GetField(nameof(RuntimeInterestReferenceTestComponent.Target)) : fieldId == 2 ? typeof(RuntimeInterestReferenceTestComponent).GetField(nameof(RuntimeInterestReferenceTestComponent.Value)) : null;
            return field != null;
        }

        protected override RuntimeInterestReferenceTestComponent CloneTyped(RuntimeInterestReferenceTestComponent value) => new() { Target = value.Target, Value = value.Value };

        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInterestReferenceTestComponent value, RuntimePatchCodecContext context)
        {
            context.WriteRuntimeInstance(writer, value.Target);
            writer.WriteInt32(value.Value);
        }

        protected override RuntimeInterestReferenceTestComponent ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Target = context.ReadRuntimeInstance(reader), Value = reader.ReadInt32() };

        protected override void CollectFieldPatchesTyped(RuntimeInterestReferenceTestComponent baseline, RuntimeInterestReferenceTestComponent current, List<FieldPatch> fields, RuntimePatchCodecContext context)
        {
            if (!context.RuntimeInstancesEqual(baseline.Target, current.Target))
            {
                using var writer = new CanonicalPatchBinaryWriter();
                context.WriteRuntimeInstance(writer, current.Target);
                fields.Add(new FieldPatch(1, FieldPatchKind.Set, writer.ToArray()));
            }
            if (baseline.Value != current.Value)
            {
                using var writer = new CanonicalPatchBinaryWriter();
                writer.WriteInt32(current.Value);
                fields.Add(new FieldPatch(2, FieldPatchKind.Set, writer.ToArray()));
            }
        }

        protected override void ApplyFieldPatchTyped(RuntimeInterestReferenceTestComponent target, FieldPatch fieldPatch, RuntimePatchCodecContext context)
        {
            var reader = new CanonicalPatchBinaryReader(fieldPatch.Payload);
            if (fieldPatch.FieldId == 1)
                target.Target = context.ReadRuntimeInstance(reader);
            else
                target.Value = reader.ReadInt32();
            reader.RequireEnd();
        }
    }

    public class RuntimeInterestReferenceClosureTests
    {
        private const uint COMPONENT_TYPE_ID = 1;
        private RuntimeSessionTestScope _scope;
        private IDisposable _registryScope;
        private GameAsset _asset;
        private GameAssetKey _assetKey;
        private GameAssetLibraryLock _assetLock;
        private GameAssetTemplateCache _templates;
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeProtocolContext _context;
        private RuntimeSessionDescriptor _descriptor;
        private RuntimeProtocolServerCoordinator _coordinator;
        private RuntimeStore _first;
        private RuntimeStore _second;
        private int _nextGuid;
        private readonly HashSet<(int Connection, FixedString32Bytes Store, long Object)> _hidden = new();
        private readonly Dictionary<int, RuntimeSessionManifestSnapshot> _manifests = new();
        private readonly List<(int Connection, RuntimeBaselineChunk Chunk)> _baselines = new();
        private readonly List<(int Connection, RuntimeClientDeltaEnvelope Envelope)> _deltas = new();
        private readonly List<int> _rejected = new();

        [SetUp]
        public void SetUp()
        {
            _hidden.Clear();
            _manifests.Clear();
            _baselines.Clear();
            _deltas.Clear();
            _rejected.Clear();
            _nextGuid = 0;
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry((int)COMPONENT_TYPE_ID, typeof(RuntimeInterestReferenceTestComponent)) }, ReservedIds = new List<int>() });
            _scope = new RuntimeSessionTestScope(RuntimeExecutionRole.ServerAuthoritative, preserveInstalledRuntimeTypes: true);
            _first = _scope.Session.Stores.GetOrAddRuntimeStore("interest-referrers");
            _second = _scope.Session.Stores.GetOrAddRuntimeStore("interest-targets");
            _codecs = new RuntimePatchCodecRegistry("interest-reference-closure-tests");
            _codecs.Register(new RuntimeInterestReferenceTestCodec(COMPONENT_TYPE_ID));
            _templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            _assetKey = new GameAssetKey("test", "runtime", "interest_reference", "1.0.0");
            _asset = ScriptableObject.CreateInstance<GameAsset>();
            _asset.ResetToDefault(_assetKey, Hash128.Compute("interest-reference-asset"));
            var blueprint = _templates.GetOrCreate(new GameAssetReference(_assetKey), _asset);
            _assetLock = new GameAssetLibraryLock();
            _assetLock.Set(_assetKey, new GameAssetLibraryLockEntry(_assetKey, _asset.GUID, blueprint.Asset.MaterializedContentHash, _asset));
            _assetLock.Seal();
            var catalog = RuntimeSessionAssetCatalog.FromLock(_assetLock);
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Register(COMPONENT_TYPE_ID, RuntimeReplicationPolicy.BaselineAndReliableOverrides);
            policies.Seal(new[] { COMPONENT_TYPE_ID });
            _descriptor = new RuntimeSessionDescriptor { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "interest-reference-closure-tests", RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), ResourceCatalogHash = "resources", StateStreamCatalogHash = streams.CatalogHash };
            var manifest = new RuntimeSessionManifestTemplate(_descriptor, catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _first.Id, StoreGeneration = _first.StoreGeneration }, new RuntimeStoreCatalogEntry { StoreId = _second.Id, StoreGeneration = _second.StoreGeneration } });
            _context = new RuntimeProtocolContext(manifest, catalog, _assetLock, _templates, _codecs, policies, _scope.World, streams, isObjectVisible: (connection, store, objectId) => !_hidden.Contains((connection, store.Id, objectId)), life: _scope.Life);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                _coordinator?.Dispose();
                _coordinator = null;
            }
            finally
            {
                try
                {
                    _scope?.Dispose();
                    if (_asset != null)
                        UnityEngine.Object.DestroyImmediate(_asset);
                }
                finally
                {
                    _registryScope?.Dispose();
                    _registryScope = null;
                }
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void RetainedCrossStoreReferenceRejectsHideWithoutPublishing(bool storeRoot, bool needsBaseline)
        {
            var target = Spawn(_second);
            AddReference(_first, storeRoot ? _first.TakeRootRW() : Spawn(_first), target);
            Connect(1);
            Connect(2);
            var state = State(1, _second);
            var other = State(2, _second);
            if (needsBaseline)
                Assert.That(state.TryEnqueueDelta(state.ProjectedRevision, state.StoreRevision + 2, Array.Empty<byte>(), Array.Empty<NetObjectRef>(), Array.Empty<NetObjectRef>(), out _), Is.EqualTo(RuntimeConnectionDeltaEnqueueResult.RevisionGap));
            var sequence = state.HighestDeliverySequence;
            var baseline = state.BaselineId;
            var pending = state.PendingReliableCount;
            var revision = state.ProjectedRevision;
            var baselineCount = _baselines.Count;
            _deltas.Clear();
            _hidden.Add((1, _second.Id, target.InstanceId));

            var result = _coordinator.RefreshInterest(1, Reference(_second));

            Assert.That(result.Status, Is.EqualTo(RuntimeInterestRefreshStatus.InvalidProjection), result.Detail);
            Assert.That(result.Detail, Does.Contain("escapes connection 1 projected membership"));
            Assert.That(_deltas, Is.Empty);
            Assert.That(_baselines.Count, Is.EqualTo(baselineCount));
            Assert.That(_rejected, Is.Empty);
            Assert.That(state.HighestDeliverySequence, Is.EqualTo(sequence));
            Assert.That(state.BaselineId, Is.EqualTo(baseline));
            Assert.That(state.PendingReliableCount, Is.EqualTo(pending));
            Assert.That(state.ProjectedRevision, Is.EqualTo(revision));
            Assert.That(state.IsProjected(Reference(target)), Is.True);
            Assert.That(state.IsAcknowledged(Reference(target)), Is.True);
            Assert.That(other.HighestDeliverySequence, Is.EqualTo(1));
            Assert.That(other.IsProjected(Reference(target)), Is.True);
            if (needsBaseline)
                return;

            _hidden.Remove((1, _second.Id, target.InstanceId));
            Assert.That(_coordinator.RefreshInterest(1, Reference(_second)).Status, Is.EqualTo(RuntimeInterestRefreshStatus.NoChange), "A rejected hide must leave the connection shadow intact.");
            _second.TakeRW(target.InstanceId).AddOrReplace(new RuntimeInterestReferenceTestComponent { Value = 42 });
            _second.FlushToQuiescence();
            Assert.That(_deltas.Select(value => value.Connection), Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(_rejected, Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RetainedSameStoreReferenceStillRejectsHide(bool storeRoot)
        {
            var target = Spawn(_second);
            AddReference(_second, storeRoot ? _second.TakeRootRW() : Spawn(_second), target);
            Connect(1);
            _deltas.Clear();
            _hidden.Add((1, _second.Id, target.InstanceId));

            var result = _coordinator.RefreshInterest(1, Reference(_second));

            Assert.That(result.Status, Is.EqualTo(RuntimeInterestRefreshStatus.InvalidProjection), result.Detail);
            Assert.That(_deltas, Is.Empty);
            Assert.That(State(1, _second).IsProjected(Reference(target)), Is.True);
        }

        [Test]
        public void ReferrerAlreadyHiddenAtBaselineDoesNotPreventTargetHide()
        {
            var target = Spawn(_second);
            var referrer = Spawn(_first);
            AddReference(_first, referrer, target);
            _hidden.Add((1, _first.Id, referrer.InstanceId));
            Connect(1);
            Connect(2);
            Assert.That(State(1, _first).IsProjected(Reference(referrer)), Is.False);
            _deltas.Clear();
            _hidden.Add((1, _second.Id, target.InstanceId));

            var result = _coordinator.RefreshInterest(1, Reference(_second));

            Assert.That(result.Status, Is.EqualTo(RuntimeInterestRefreshStatus.Enqueued), result.Detail);
            Assert.That(_deltas.Select(value => value.Connection), Is.EqualTo(new[] { 1 }));
            Assert.That(State(1, _second).IsProjected(Reference(target)), Is.False);
            Assert.That(State(2, _second).IsProjected(Reference(target)), Is.True);
            Assert.That(_rejected, Is.Empty);
        }

        [Test]
        public void HiddenMutationReentersWithCurrentValuesAndDoesNotAffectOtherConnection()
        {
            var target = Spawn(_second);
            _second.TakeRW(target.InstanceId).AddOrReplace(new RuntimeInterestReferenceTestComponent { Value = 7 });
            var unrelated = Spawn(_first);
            _first.TakeRW(unrelated.InstanceId).AddOrReplace(new RuntimeInterestReferenceTestComponent { Value = 11 });
            Connect(1);
            Connect(2);
            var spawnFactory = new RuntimeReplicaBaselineSpawnFactory(_context.AssetCatalog, _assetLock, _templates, _context.ReplicationPolicies);
            var replicaOwner = _scope.AddPeer(RuntimeExecutionRole.ClientReplica);
            var replicaContext = new RuntimeProtocolContext(_context.ClientExpectation, _context.AssetCatalog, _assetLock, _templates, _codecs, _context.ReplicationPolicies, replicaOwner.World, _context.StateStreamProfiles, life: replicaOwner.CurrentLife);
            var stagingRealms = new RuntimeReplicaStagingRealms(replicaOwner);
            var stager = RuntimeReplicaBaselineStager.ForSession(replicaOwner, new RuntimeStoreBaselineCodec(_codecs), spawnFactory, stagingRealms);
            var baselinePayload = _baselines.Where(value => value.Connection == 1 && value.Chunk.Store == Reference(_second)).OrderBy(value => value.Chunk.ChunkIndex).SelectMany(value => value.Chunk.Payload).ToArray();
            var stage = stager.Prepare(baselinePayload);
            stage.Build();
            var replica = stage.Publish();
            RuntimeCheckpointProjectionBarrier.Playback(replicaOwner.World);
            Assert.That(replica.TryTakeRO(target.InstanceId, out var initialReplicaObject), Is.True);
            Assert.That(initialReplicaObject.TakeRO<RuntimeInterestReferenceTestComponent>().Value, Is.EqualTo(7));
            var originalReference = NetObjectRef.FromRuntimeInstance(initialReplicaObject.RuntimeInstance, replica.StoreGeneration);
            var originalGuid = initialReplicaObject.GUID;
            var transaction = new RuntimeReplicaDeltaTransaction(replicaContext, stager, spawnFactory, stagingRealms);
            var state = State(1, _second);
            var baseline = state.BaselineId;
            _deltas.Clear();
            _hidden.Add((1, _second.Id, target.InstanceId));
            Assert.That(_coordinator.RefreshInterest(1, Reference(_second)).Status, Is.EqualTo(RuntimeInterestRefreshStatus.Enqueued));
            var removalEnvelope = _deltas.Single(value => value.Connection == 1).Envelope;
            var removal = Decode(removalEnvelope);
            Assert.That(removal.Operations.Single().Kind, Is.EqualTo(RuntimeStoreDeltaOperationKind.Remove));
            Assert.That(transaction.TryApply(removalEnvelope), Is.True, transaction.LastFailure?.ToString());
            RuntimeCheckpointProjectionBarrier.Playback(replicaOwner.World);
            Assert.That(replica.TryTakeRO(target.InstanceId, out _), Is.False);
            Assert.That(_second.TryTakeRO(target.InstanceId, out var authoritativeObject), Is.True);
            Assert.That(authoritativeObject, Is.SameAs(target));
            Assert.That(target.TakeRO<RuntimeInterestReferenceTestComponent>().Value, Is.EqualTo(7));
            Assert.That(state.IsProjected(Reference(target)), Is.False);
            Acknowledge(1, _second);
            Assert.That(state.IsAcknowledged(Reference(target)), Is.False);
            _deltas.Clear();

            _second.TakeRW(target.InstanceId).TakeRW<RuntimeInterestReferenceTestComponent>().Value = 91;
            _second.FlushToQuiescence();

            Assert.That(_deltas.Select(value => value.Connection), Is.EqualTo(new[] { 2 }));
            Assert.That(State(2, _second).IsProjected(Reference(target)), Is.True);
            Assert.That(replica.TryTakeRO(target.InstanceId, out _), Is.False);
            _deltas.Clear();
            _hidden.Remove((1, _second.Id, target.InstanceId));
            var result = _coordinator.RefreshInterest(1, Reference(_second));
            Assert.That(result.Status, Is.EqualTo(RuntimeInterestRefreshStatus.Enqueued), result.Detail);
            var reentryEnvelope = _deltas.Single(value => value.Connection == 1).Envelope;
            var reentry = Decode(reentryEnvelope);
            var spawn = reentry.Operations.Single();
            Assert.That(spawn.Kind, Is.EqualTo(RuntimeStoreDeltaOperationKind.Spawn));
            Assert.That(spawn.ObjectId, Is.EqualTo(target.InstanceId));
            var component = (RuntimeInterestReferenceTestComponent)_codecs.Get(COMPONENT_TYPE_ID).DecodeCanonical(spawn.Patch.Components.Single().Payload, RuntimeNetworkPatchCodecContext.ForLife(_scope.Life, StoreRealm.Server));
            Assert.That(component.Value, Is.EqualTo(91), "Reentry must use current state rather than the shadow from before hide.");
            Assert.That(transaction.TryApply(reentryEnvelope), Is.True, transaction.LastFailure?.ToString());
            RuntimeCheckpointProjectionBarrier.Playback(replicaOwner.World);
            Assert.That(replica.TryTakeRO(target.InstanceId, out var restored), Is.True);
            Assert.That(restored, Is.Not.SameAs(initialReplicaObject));
            Assert.That(restored.GUID, Is.EqualTo(originalGuid));
            Assert.That(NetObjectRef.FromRuntimeInstance(restored.RuntimeInstance, replica.StoreGeneration), Is.EqualTo(originalReference));
            Assert.That(restored.TakeRO<RuntimeInterestReferenceTestComponent>().Value, Is.EqualTo(91));
            Assert.That(replicaOwner.Stores.GetRuntimeStore(_second.Id, StoreRealm.Client), Is.SameAs(replica));
            Assert.That(_second.TryTakeRO(target.InstanceId, out authoritativeObject), Is.True);
            Assert.That(authoritativeObject, Is.SameAs(target));
            Assert.That(state.BaselineId, Is.EqualTo(baseline));
            Assert.That(state.IsProjected(Reference(target)), Is.True);
            Assert.That(state.IsAcknowledged(Reference(target)), Is.False);
            Acknowledge(1, _second);
            Assert.That(state.IsAcknowledged(Reference(target)), Is.True);
            Assert.That(State(1, _first).IsProjected(Reference(unrelated)), Is.True);
            _deltas.Clear();
            _second.TakeRW(target.InstanceId).TakeRW<RuntimeInterestReferenceTestComponent>().Value = 117;
            _second.FlushToQuiescence();
            var nextMutation = _deltas.Single(value => value.Connection == 1).Envelope;
            Assert.That(nextMutation.Kind, Is.EqualTo(RuntimeStoreDeltaKind.Mutation));
            Assert.That(transaction.TryApply(nextMutation), Is.True, transaction.LastFailure?.ToString());
            RuntimeCheckpointProjectionBarrier.Playback(replicaOwner.World);
            Assert.That(replica.TakeRO(target.InstanceId).TakeRO<RuntimeInterestReferenceTestComponent>().Value, Is.EqualTo(117));
            Assert.That(replica.StoreRevision, Is.EqualTo(_second.StoreRevision));
            Assert.That(_rejected, Is.Empty);
        }

        [Test]
        public void OrdinaryMutationCannotRemoveCrossStoreReferencedTargetFromInterest()
        {
            var target = Spawn(_second);
            AddReference(_first, _first.TakeRootRW(), target);
            _first.FlushToQuiescence();
            _second.FlushToQuiescence();
            var projection = new RuntimeServerStoreProjection(_context);
            var shadow = new RuntimeConnectionStoreShadow();
            var state = new RuntimeConnectionStoreReplicationState(Reference(_second), _second.StoreRevision);
            var baseline = projection.BuildBaseline(_second, 1, 1, shadow, out var membership);
            state.BeginBaseline(baseline.StoreRevision, new RuntimeStoreBaselineCodec(_codecs).Encode(baseline), membership);
            RuntimeStoreRevisionRecord revision = null;
            void Capture(RuntimeStoreCommittedBatch batch) => revision = RuntimeStoreRevisionRecord.CopyFrom(batch);
            _second.CommittedBatch += Capture;
            _hidden.Add((1, _second.Id, target.InstanceId));
            _second.TakeRW(target.InstanceId).AddOrReplace(new RuntimeInterestReferenceTestComponent { Value = 17 });
            _second.FlushToQuiescence();
            _second.CommittedBatch -= Capture;
            Assert.That(revision, Is.Not.Null);

            Assert.Throws<InvalidOperationException>(() => projection.BuildDelta(_second, revision, 1, state, shadow, state.HighestDeliverySequence + 1, out _, out _));

            Assert.That(shadow.TryGet(target.InstanceId, out _), Is.True, "Reference validation must precede mutation of the connection shadow.");
            Assert.That(state.IsProjected(Reference(target)), Is.True);
        }

        private GameRuntimeObject Spawn(RuntimeStore store) => store.Spawn(new GameAssetInstance(Hash128.Compute("interest-reference-instance-" + ++_nextGuid), new GameAssetReference(_assetKey), null), _assetLock, _templates);

        private void AddReference(RuntimeStore store, GameRuntimeObject referrer, GameRuntimeObject target) => store.TakeRW(referrer.InstanceId).AddOrReplace(new RuntimeInterestReferenceTestComponent { Target = target.RuntimeInstance });

        private void Connect(int connection)
        {
            _first.FlushToQuiescence();
            _second.FlushToQuiescence();
            _coordinator ??= new RuntimeProtocolServerCoordinator(_context, new RuntimeProtocolServerOutput((id, manifest) => _manifests[id] = manifest, (id, _, _) => _rejected.Add(id), (id, chunk) => _baselines.Add((id, chunk)), (id, envelope) => _deltas.Add((id, envelope)), (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope envelope) => true, (in RuntimeBaselineChunk chunk) => RuntimeProtocol.BASELINE_CHUNK_BYTES));
            _coordinator.AddConnection(connection);
            Assert.That(_coordinator.ReceiveHello(connection, _descriptor, (ulong)connection + 1).Accepted, Is.True);
            Assert.That(_coordinator.ReceiveReady(connection, _manifests[connection].SessionId).Accepted, Is.True);
            Acknowledge(connection, _first);
            Acknowledge(connection, _second);
        }

        private RuntimeConnectionStoreReplicationState State(int connection, RuntimeStore store)
        {
            Assert.That(_coordinator.TryGetConnectionStoreState(connection, Reference(store), out var state), Is.True);
            return state;
        }

        private void Acknowledge(int connection, RuntimeStore store)
        {
            var state = State(connection, store);
            Assert.That(_coordinator.ReceiveAck(connection, new RtStoreAckData(_manifests[connection].SessionId, Reference(store), state.BaselineId, state.HighestDeliverySequence)).Accepted, Is.True);
        }

        private RuntimeStoreDeltaPayload Decode(RuntimeClientDeltaEnvelope envelope) => new RuntimeStoreDeltaCodec(_codecs).Decode(envelope.Payload);
        private NetStoreRef Reference(RuntimeStore store) => new(store.Id, store.StoreGeneration);
        private NetObjectRef Reference(GameRuntimeObject value) => NetObjectRef.FromRuntimeInstance(value.RuntimeInstance, _scope.Session.Stores.GetRuntimeStore(value.RuntimeInstance.StoreId, StoreRealm.Server).StoreGeneration);
    }
}

#endif
