#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetObjects;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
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
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using Hash128 = UnityEngine.Hash128;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentServerProtocolTests
    {
        private readonly List<IDisposable> _owned = new();
        private readonly List<RuntimeBaselineChunk> _baselines = new();
        private readonly List<RuntimeClientDeltaEnvelope> _deltas = new();
        private readonly List<RuntimeCoherentSampleFragment> _fragments = new();
        private readonly List<RuntimeCoherentSampleRetirementReason> _retired = new();
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeSessionManifestTemplate _manifest;
        private RuntimeProtocolContext _context;
        private RuntimeProtocolServerCoordinator _server;
        private RuntimeCoherentSampleCache _cache;
        private RuntimeCoherentSampleCodec _codec;
        private RuntimeTemporalHistoryBudget _budget;
        private RuntimeStore _store;
        private long _actor;
        private GameAsset _asset;
        private GameAssetTemplateCache _templates;
        private World _world;
        private GameObject _coroutineParent;
        private bool _scopeAllowed;
        private bool _failReplication;
        private readonly RuntimeCoherentStreamIdentity _stream = new(7, 2, 3, 4);

        [SetUp]
        public void SetUp()
        {
            _owned.Clear(); _baselines.Clear(); _deltas.Clear(); _fragments.Clear(); _retired.Clear();
            _scopeAllowed = true;
            _failReplication = false;
            RuntimeStores.ResetState();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentServerProtocolTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _world = new World(nameof(RuntimeCoherentServerProtocolTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore(new FixedString32Bytes("coherent-server"));
            _codecs = new RuntimePatchCodecRegistry(new string('a', 64));
            _codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            _templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            var key = new GameAssetKey("test", "runtime", "coherent_server_actor", "1.0.0");
            _asset = ScriptableObject.CreateInstance<GameAsset>();
            _asset.ResetToDefault(key, Hash128.Compute("coherent-server-actor"));
            var blueprint = _templates.GetOrCreate(new GameAssetReference(key), _asset);
            var assets = new GameAssetLibraryLock();
            assets.Set(key, new GameAssetLibraryLockEntry(key, _asset.GUID, blueprint.Asset.MaterializedContentHash, _asset));
            assets.Seal();
            var catalog = RuntimeSessionAssetCatalog.FromLock(assets);
            _actor = _store.Spawn(new GameAssetInstance(Hash128.Compute("coherent-server-instance"), new GameAssetReference(key), null), assets, _templates).InstanceId;
            _store.FlushToQuiescence();
            var policies = new RuntimeReplicationPolicyRegistry();
            policies.Seal(Array.Empty<uint>());
            var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            _profile = new RuntimeCoherentSampleProfile("test/server-protocol", 1, _codecs.SchemaHash, "canonical", 1, new string('b', 64), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile); _profiles.Seal();
            var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "coherent-server-tests", RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), StateStreamCatalogHash = streams.CatalogHash, CoherentSampleCatalogHash = _profiles.CatalogHash, SupportedFeatures = RuntimeProtocolFeatures.CoherentSamples };
            _manifest = new RuntimeSessionManifestTemplate(descriptor, catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _store.Id, StoreGeneration = _store.StoreGeneration } });
            _context = new RuntimeProtocolContext(_manifest, catalog, assets, _templates, _codecs, policies, _world, streams, coherentSampleProfiles: _profiles);
            _budget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 256);
            _cache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, _stream, _budget, 4, 16));
            _codec = new RuntimeCoherentSampleCodec(_codecs, _profiles, _cache);
        }

        [TearDown]
        public void TearDown()
        {
            _server?.Dispose();
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            RuntimeStores.ResetState();
            _templates.Clear();
            Object.DestroyImmediate(_asset);
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _server = null;
            _coroutineParent = null;
            Assert.That(_budget.RetainedBytes, Is.Zero);
            Assert.That(_budget.ActiveReadLeases, Is.Zero);
        }

        [Test]
        public void SessionReadinessAndAcknowledgedInitialMembershipGateDeliveryButNotHotRevision()
        {
            Start();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.False);
            Assert.That(_server.ReceiveReady(1, 7).Accepted, Is.True);
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var frame = Frame(1, out var inputs);
            Assert.That(_server.SendCoherentSample(sender, frame, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            AckBaseline();
            Assert.That(_server.SendCoherentSample(sender, frame, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_fragments, Is.Not.Empty);
            Assert.That(_server.ReceiveCoherentDecoded(1, new RuntimeCoherentDecodedProof(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash), 0), Is.EqualTo(RuntimeCoherentSampleProofResult.Accepted));
            Assert.That(_server.ReceiveCoherentApplied(2, new RuntimeCoherentAppliedProof(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash), 0), Is.EqualTo(RuntimeCoherentSampleProofResult.InvalidProof));
        }

        [Test]
        public void PeerWithoutMutualCapabilityCannotRegisterAStream()
        {
            Start(peerSupports: false);
            _server.ReceiveReady(1, 7);
            AckBaseline();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.False);
            Assert.That(_server.ReceiveCoherentDecoded(1, new RuntimeCoherentDecodedProof(new RuntimeCoherentSampleIdentity(_stream, 1), new string('a', 64)), 0), Is.EqualTo(RuntimeCoherentSampleProofResult.InvalidProof));
        }

        [Test]
        public void StoreRootUsesTheAcknowledgedStoreBaselineInsteadOfObjectMembership()
        {
            Start(); _server.ReceiveReady(1, 7);
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var root = Frame(1, out var inputs, RuntimeStore.STORE_ROOT_OBJECT_ID);
            Assert.That(_server.SendCoherentSample(sender, root, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            AckBaseline();
            Assert.That(_server.TryGetConnectionStoreState(1, Store(), out var replication), Is.True);
            var rootReference = new NetObjectRef(Store(), RuntimeStore.STORE_ROOT_OBJECT_ID);
            Assert.That(replication.IsProjected(rootReference), Is.False);
            Assert.That(replication.IsAcknowledged(rootReference), Is.False);
            Assert.That(_server.SendCoherentSample(sender, root, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_fragments, Is.Not.Empty);
        }

        [Test]
        public void ExactHistoricalScopeSurvivesReliableDespawnButAuthorizationRevocationDoesNot()
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender(historical: true);
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var historical = Frame(1, out var inputs);
            Assert.That(_store.Remove(_actor), Is.True);
            _store.FlushToQuiescence();
            Assert.That(_server.TryGetConnectionStoreState(1, Store(), out var replication), Is.True);
            Assert.That(replication.IsProjected(new NetObjectRef(Store(), _actor)), Is.False);
            if (_deltas.Count != 0)
            {
                var delta = _deltas[_deltas.Count - 1];
                Assert.That(_server.ReceiveAck(1, new RtStoreAckData(7, Store(), delta.BaselineId, delta.DeliverySequence)).Accepted, Is.True);
            }
            Assert.That(_server.SendCoherentSample(sender, historical, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            _scopeAllowed = false;
            var denied = Frame(2, out var deniedInputs);
            var sent = _fragments.Count;
            Assert.That(_server.SendCoherentSample(sender, denied, deniedInputs), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            Assert.That(_fragments.Count, Is.EqualTo(sent));
            Assert.That(_server.RetireCoherentSampleStream(1, _stream, RuntimeCoherentSampleRetirementReason.AuthorizationChanged), Is.True);
            Assert.That(_retired, Is.EqualTo(new[] { RuntimeCoherentSampleRetirementReason.AuthorizationChanged }));
            _scopeAllowed = true;
            Assert.That(_server.RegisterCoherentSampleSender(1, Sender(historical: true)), Is.False, "A revoked stream lifetime cannot be reused in this session.");
        }

        [Test]
        public void ConservativeFallbackRejectsRemovedMembershipAndDisconnectReleasesSenderPins()
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var frame = Frame(1, out var inputs);
            Assert.That(_server.SendCoherentSample(sender, frame, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            _store.Remove(_actor); _store.FlushToQuiescence();
            var next = Frame(2, out var nextInputs);
            Assert.That(_server.SendCoherentSample(sender, next, nextInputs), Is.EqualTo(RuntimeCoherentSampleSendResult.NotReady));
            _server.RemoveConnection(1);
            Assert.That(sender.IsDisposed, Is.True);
            Assert.That(sender.EmittedCount, Is.Zero);
            Assert.That(_server.ReceiveCoherentDecoded(1, new RuntimeCoherentDecodedProof(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash), 0), Is.EqualTo(RuntimeCoherentSampleProofResult.InvalidProof));
        }

        [Test]
        public void RejectedConnectionCannotRegisterAReplacementFromItsRetirementObserver()
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var replacementStream = new RuntimeCoherentStreamIdentity(7, 2, 3, 5);
            var replacementCache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, replacementStream, _budget, 4, 16));
            var replacement = Own(new RuntimeCoherentSampleSender(replacementCache, new RuntimeCoherentSampleCodec(_codecs, _profiles, replacementCache), 1, new RuntimeCoherentSampleSenderLimits(16), new RuntimeCoherentSampleRecoveryLimits(8, 4, 0.25, 10), () => true));
            var attempts = 0;
            var registered = true;
            var invalidated = 0;
            sender.Retired += _ => { attempts++; registered = _server.RegisterCoherentSampleSender(1, replacement); };
            _server.ConnectionInvalidated += _ => invalidated++;
            _failReplication = true;
            Assert.That(_store.Remove(_actor), Is.True);
            _store.FlushToQuiescence();
            Assert.That(invalidated, Is.EqualTo(1), "Delta output and its replacement baseline must both fail through the real rejection path.");
            Assert.That(sender.IsDisposed, Is.True);
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(registered, Is.False, "Connection admission must close before invoking retirement observers.");
            Assert.That(_server.RegisterCoherentSampleSender(1, replacement), Is.False);
        }

        [Test]
        public void RecoveryAndCloseControlsRequireTheExactConnectionAndCannotAcknowledgeAbandonedSamples()
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var frame = Frame(1, out var inputs);
            Assert.That(_server.SendCoherentSample(sender, frame, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            var request = new RuntimeCoherentSampleRecoveryRequest(_stream, 1, RuntimeCoherentSampleRecoveryReason.MissingBase);
            Assert.That(_server.ReceiveCoherentRecovery(99, request, 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Invalid));
            Assert.That(_server.ReceiveCoherentSampleRetired(99, _stream, RuntimeCoherentSampleRetirementReason.OwnerRetired), Is.False);
            Assert.That(sender.NeedsAbsolute, Is.False);
            Assert.That(_server.ReceiveCoherentRecovery(1, request, 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            Assert.That(sender.NeedsAbsolute, Is.True);
            Assert.That(_server.ReceiveCoherentDecoded(1, new RuntimeCoherentDecodedProof(frame.Frame.Manifest.Sample, frame.Frame.Manifest.ManifestHash), 0), Is.EqualTo(RuntimeCoherentSampleProofResult.Stale));
            _server.MaintainCoherentSamples(11);
            Assert.That(sender.IsDisposed, Is.True);
            Assert.That(_server.RegisterCoherentSampleSender(1, Sender()), Is.False);
        }

        [Test]
        public void ConnectionIdCannotBeReusedInsideOldSenderRetirementCallbacks()
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender();
            var blocked = false;
            sender.Retired += _ => blocked = Assert.Throws<InvalidOperationException>(() => _server.AddConnection(1)) != null;
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            _server.RemoveConnection(1);
            Assert.That(blocked, Is.True);
            Assert.DoesNotThrow(() => _server.AddConnection(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ProofArrivalChecksTheOriginalRecoveryDeadlineBeforeItCanFinishTheEpisode(bool applied)
        {
            Start(); _server.ReceiveReady(1, 7); AckBaseline();
            var sender = Sender();
            Assert.That(_server.RegisterCoherentSampleSender(1, sender), Is.True);
            var first = Frame(1, out var firstInputs);
            Assert.That(_server.SendCoherentSample(sender, first, firstInputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            Assert.That(_server.ReceiveCoherentRecovery(1, new RuntimeCoherentSampleRecoveryRequest(_stream, 1, RuntimeCoherentSampleRecoveryReason.NoProgress), 0), Is.EqualTo(RuntimeCoherentSampleRecoveryResult.Accepted));
            var recovery = Frame(2, out var recoveryInputs);
            Assert.That(_server.SendCoherentSample(sender, recovery, recoveryInputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            var manifest = recovery.Frame.Manifest;
            var result = applied ? _server.ReceiveCoherentApplied(1, new RuntimeCoherentAppliedProof(manifest.Sample, manifest.ManifestHash), 11) : _server.ReceiveCoherentDecoded(1, new RuntimeCoherentDecodedProof(manifest.Sample, manifest.ManifestHash), 11);
            Assert.That(result, Is.EqualTo(RuntimeCoherentSampleProofResult.Retired));
            Assert.That(sender.IsDisposed, Is.True);
            Assert.That(sender.LatestDecoded.IsValid || sender.LatestApplied.IsValid, Is.False);
            Assert.That(_retired, Is.EqualTo(new[] { RuntimeCoherentSampleRetirementReason.RecoveryFailed }));
        }

        private void Start(bool peerSupports = true)
        {
            _server = new RuntimeProtocolServerCoordinator(_context, new RuntimeProtocolServerOutput((_, _) => { }, (_, _, _) => { }, (_, value) => _baselines.Add(value), (_, value) => { if (_failReplication) throw new InvalidOperationException("Injected coherent server delta output failure"); _deltas.Add(value); }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => _failReplication ? 0 : RuntimeProtocol.BASELINE_CHUNK_BYTES, coherentSampleFragment: (_, value) => _fragments.Add(value), coherentSamplePayloadBytes: _ => 256, coherentSampleRetired: (_, _, reason) => _retired.Add(reason), coherentSampleRetirement: (_, _) => { }), firstSessionId: 7);
            _server.AddConnection(1);
            var descriptor = _manifest.Descriptor;
            if (!peerSupports)
                descriptor.SupportedFeatures = RuntimeProtocolFeatures.None;
            Assert.That(_server.ReceiveHello(1, descriptor, 11).Accepted, Is.True);
        }

        private void AckBaseline()
        {
            var last = _baselines[_baselines.Count - 1];
            Assert.That(_server.ReceiveAck(1, new RtStoreAckData(7, Store(), last.BaselineId, last.DeliverySequence)).Accepted, Is.True);
        }

        private RuntimeCoherentSampleSender Sender(bool historical = false) => Own(new RuntimeCoherentSampleSender(_cache, _codec, 1, new RuntimeCoherentSampleSenderLimits(16), new RuntimeCoherentSampleRecoveryLimits(8, 4, 0.25, 10), () => true, historical ? manifest => _scopeAllowed && manifest.Objects.All(value => value.ObjectId == _actor && value.Incarnation == 1) : null));

        private RuntimeCoherentSampleLease Frame(ulong sequence, out RuntimeCoherentSampleInputProofSet inputs, long? objectId = null)
        {
            var slotId = objectId ?? _actor;
            var sample = new RuntimeCoherentSampleIdentity(_stream, sequence);
            var boundary = new RuntimeCoherentSampleBoundary(1, 1, 1, sequence);
            inputs = new RuntimeCoherentSampleInputProofSet(sample, boundary, Array.Empty<RuntimeTickInputConsumptionProof>());
            var objects = new[] { new RuntimeCoherentObjectPresence(Store(), slotId, 1, RuntimeCoherentPresence.Present) };
            var slot = new RuntimeCoherentComponentPresence(Store(), slotId, 1, 1, RuntimeCoherentPresence.Present);
            var values = new[] { new RuntimeCoherentSampleValue(slot, new RuntimeComponentValueSnapshot(_codecs, new RuntimeInputConsumptionAtomTestCommand())) };
            var references = new RuntimeCoherentSampleReferenceMap(new[] { new RuntimeCoherentStoreEpoch(Store(), _store.Epoch) }, objects, Array.Empty<RuntimeCoherentDependency>());
            var hash = RuntimeCoherentSampleStateCanonical.CalculateHash(_codecs, references.Context, objects, values);
            var manifest = new RuntimeCoherentSampleManifest(sample, boundary, new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), _profile, hash, inputs.ProofHash, new[] { new RuntimeCoherentStoreDependency(Store(), _store.StoreRevision + 100) }, objects, new[] { slot }, Array.Empty<RuntimeCoherentDependency>());
            Assert.That(_cache.TryStoreDecoded(manifest, references, values, out var lease), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            return Own(lease);
        }

        private NetStoreRef Store() => new(_store.Id, _store.StoreGeneration);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
    }
}
#endif
