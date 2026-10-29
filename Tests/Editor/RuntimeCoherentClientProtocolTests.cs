using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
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
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Hash128 = UnityEngine.Hash128;
#if MIRROR
using Mirror;
#endif

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class RuntimeCoherentClientProtocolTests
    {
        private readonly List<IDisposable> _owned = new();
        private RuntimePatchCodecRegistry _codecs;
        private RuntimeCoherentSampleProfile _profile;
        private RuntimeCoherentSampleProfileRegistry _profiles;
        private RuntimeCommandSchemaRegistry _inputs;
        private RuntimeTickInputServerCoordinator _tickServer;
        private RuntimeReplicationPolicyRegistry _policies;
        private RuntimeStateStreamProfileRegistry _streams;
        private RuntimeSessionAssetCatalog _catalog;
        private GameAssetLibraryLock _assets;
        private GameAssetTemplateCache _templates;
        private RuntimeSessionManifestTemplate _manifest;
        private RuntimeProtocolClientCoordinator _client;
        private RuntimeStore _first, _second;
        private long _actor;
        private GameAsset _asset;
        private World _world;
        private GameObject _coroutineParent;
        private IDisposable _registryScope;
        private ulong _nextStream;

        [SetUp]
        public void SetUp()
        {
            RuntimeStores.ResetState();
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputConsumptionAtomTestCommand)) }, ReservedIds = new List<int>() });
            if (CoroutineParent.GetNoCheck() == null)
            {
                _coroutineParent = new GameObject(nameof(RuntimeCoherentClientProtocolTests));
                _coroutineParent.AddComponent<CoroutineParent>();
            }
            _world = new World(nameof(RuntimeCoherentClientProtocolTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _codecs = new RuntimePatchCodecRegistry(Hash());
            _codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
            _inputs = RuntimeInputConsumptionAtomFixtureGenerated.CreateRegistry();
            _tickServer = Own(new RuntimeTickInputServerCoordinator(_inputs));
            _templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
            var key = new GameAssetKey("test", "runtime", "coherent_actor", "1.0.0");
            _asset = ScriptableObject.CreateInstance<GameAsset>();
            _asset.ResetToDefault(key, Hash128.Compute("coherent-client-actor"));
            var blueprint = _templates.GetOrCreate(new GameAssetReference(key), _asset);
            _assets = new GameAssetLibraryLock();
            _assets.Set(key, new GameAssetLibraryLockEntry(key, _asset.GUID, blueprint.Asset.MaterializedContentHash, _asset));
            _assets.Seal();
            _catalog = RuntimeSessionAssetCatalog.FromLock(_assets);
            _first = RuntimeStores.GetOrAddRuntimeStore(new FixedString32Bytes("coherent-client-a"));
            _second = RuntimeStores.GetOrAddRuntimeStore(new FixedString32Bytes("coherent-client-b"));
            var firstActor = _first.Spawn(new GameAssetInstance(Hash128.Compute("coherent-first"), new GameAssetReference(key), null), _assets, _templates);
            _second.Spawn(new GameAssetInstance(Hash128.Compute("coherent-second"), new GameAssetReference(key), null), _assets, _templates);
            _actor = firstActor.InstanceId;
            _first.FlushToQuiescence();
            _second.FlushToQuiescence();
            _policies = new RuntimeReplicationPolicyRegistry();
            _policies.Register(1, RuntimeReplicationPolicy.Never);
            _policies.Seal(new uint[] { 1 });
            _streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            _profile = new RuntimeCoherentSampleProfile("test/client-protocol", 1, _codecs.SchemaHash, "canonical", 1, Hash(), 1);
            _profiles = new RuntimeCoherentSampleProfileRegistry();
            _profiles.Register(_profile);
            _profiles.Seal();
            var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "coherent-client-tests", RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(_catalog.ManifestEntries), StateStreamCatalogHash = _streams.CatalogHash, InputCatalogHash = _inputs.CatalogHash, InputConsumptionCatalogHash = _inputs.ConsumptionCatalogHash, CoherentSampleCatalogHash = _profiles.CatalogHash, SupportedFeatures = RuntimeProtocolFeatures.CoherentSamples | RuntimeProtocolFeatures.TickInput };
            _manifest = new RuntimeSessionManifestTemplate(descriptor, _catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _first.Id, StoreGeneration = _first.StoreGeneration }, new RuntimeStoreCatalogEntry { StoreId = _second.Id, StoreGeneration = _second.StoreGeneration } });
        }

        [TearDown]
        public void TearDown()
        {
            _client?.Dispose();
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }
            _owned.Clear();
            RuntimeStores.ResetState();
            _templates.Clear();
            if (_asset != null)
                Object.DestroyImmediate(_asset);
            if (_world != null && _world.IsCreated)
                _world.Dispose();
            if (_coroutineParent != null)
                Object.DestroyImmediate(_coroutineParent);
            _client = null;
            _nextStream = 0;
            _registryScope?.Dispose();
            _registryScope = null;
        }

        [Test]
        public void AdvertisedCoherentCapabilityRequiresAnInstalledCatalogAndBothProofOutputs()
        {
            var descriptor = _manifest.Descriptor;
            descriptor.CoherentSampleCatalogHash = string.Empty;
            var empty = RuntimeCoherentSampleProfileRegistry.CreateEmptySealed();
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(new RuntimeSessionClientExpectation(descriptor, _manifest.Assets, new[] { _first.Id.ToString(), _second.Id.ToString() }), _catalog, _assets, _templates, _codecs, _policies, _world, _streams, inputSchema: _inputs, coherentSampleProfiles: empty));
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolClientCoordinator(Context(), Output(false, false), 1));
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolClientCoordinator(Context(), Output(true, false), 1));
            using var valid = new RuntimeProtocolClientCoordinator(Context(), Output(true, true), 1);
            Assert.That(valid.IsReplicaReady, Is.False);
        }

        [Test]
        public void ReceiverAndDataAreRejectedBeforeReplicaReadyAndWhenPeerDoesNotNegotiateTheCapability()
        {
            _client = new RuntimeProtocolClientCoordinator(Context(), Output(), 1);
            Assert.That(_client.RegisterCoherentSampleReceiver(null), Is.False);
            Assert.That(_client.ReceiveCoherentSampleFragment(Fragment(Stream()), 0).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.StaleOwner));
            _client.Dispose();
            _client = null;
            MakeReady(RuntimeProtocolFeatures.TickInput);
            var receiver = Receiver(ClientStore(_first));
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.False);
            Assert.That(_client.ReceiveCoherentSampleFragment(Fragment(receiver.Stream), 0).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.StaleOwner));
        }

        [Test]
        public void ActiveRegisteredReplicaReceiverUsesExactSessionAndCannotReuseRetiredStreamIdentity()
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            var foreign = new RuntimeCoherentStreamIdentity(8, receiver.Stream.CohortId, 1, 1);
            Assert.That(_client.ReceiveCoherentSampleFragment(Fragment(foreign), 0).Code, Is.EqualTo(RuntimeCoherentSampleReceiveCode.StaleStream));
            Assert.That(_client.ReceiveCoherentSampleRetired(foreign, RuntimeCoherentSampleRetirementReason.OwnerRetired), Is.False);
            Assert.That(receiver.IsDisposed, Is.False);
            Assert.That(_client.RetireCoherentSampleStream(receiver.Stream), Is.True);
            Assert.That(receiver.IsDisposed, Is.True);
            var replacement = Receiver(ClientStore(_first), receiver.Binding.State, receiver.Stream);
            Assert.That(_client.RegisterCoherentSampleReceiver(replacement), Is.False);
        }

        [Test]
        public void InputMembershipRequiresTheExactRegisteredOutboxAndIsExclusiveAcrossReceivers()
        {
            MakeReady();
            var first = Receiver(ClientStore(_first));
            var second = Receiver(ClientStore(_second));
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
            var box = Own(new RuntimeTickInputOutbox(_inputs, typeof(RuntimeInputConsumptionAtomTestCommand), RuntimeNetworkPatchCodecContext.ForActiveRealm(StoreRealm.Client), binding, new RuntimeTickInputOutboxLimits(64, 32, 128 * 1024, 8, 1200, 5), _ => true));
            Assert.That(first.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(first), Is.False);
            Assert.That(_client.RegisterTickInputOutbox(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(first), Is.True);
            Assert.That(second.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(second), Is.False);
            Assert.That(first.RegisterInput(box), Is.False, "Protocol binding freezes the admitted input membership.");
            Assert.That(_client.RetireTickInput(binding, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.True);
            Assert.That(first.IsDisposed, Is.True);
            Assert.That(box.IsRetired, Is.True);
        }

        [Test]
        public void OneTemporalStateCannotBeRegisteredUnderTwoConcurrentStreams()
        {
            MakeReady();
            var first = Receiver(ClientStore(_first));
            var second = Receiver(ClientStore(_first), first.Binding.State);
            Assert.That(_client.RegisterCoherentSampleReceiver(first), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(second), Is.False);
            Assert.That(second.IsDisposed, Is.False);
        }

        [Test]
        public void ReadinessLossRetiresSceneReceiverBeforeDisposingItsInputOutbox()
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
            var box = _client.CreateTickInputOutbox<RuntimeInputConsumptionAtomTestCommand>(binding, new RuntimeTickInputOutboxLimits(64, 32, 128 * 1024, 8, 1200, 5));
            Assert.That(box, Is.Not.Null);
            Own(box);
            Assert.That(receiver.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            var order = new List<string>();
            receiver.Retired += () => { Assert.That(box.IsRetired, Is.True); order.Add("scene"); };
            box.Retired += () => order.Add("input");
            _client.ReceiveReject(RuntimeProtocolRejectCode.InvalidEnvelope, "Intentional client retirement.");
            Assert.That(order, Is.EqualTo(new[] { "scene", "input" }));
            Assert.That(_client.IsReplicaReady, Is.False);
            Assert.That(receiver.IsDisposed, Is.True);
            Assert.That(box.IsRetired, Is.True);
        }

        [Test]
        public void IndependentOutboxRetirementImmediatelyRetiresItsOwningReceiver()
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
            var box = _client.CreateTickInputOutbox<RuntimeInputConsumptionAtomTestCommand>(binding, new RuntimeTickInputOutboxLimits(64, 32, 128 * 1024, 8, 1200, 5));
            Own(box);
            Assert.That(receiver.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            box.Dispose();
            Assert.That(receiver.IsDisposed, Is.True);
            Assert.That(_client.RetireCoherentSampleStream(receiver.Stream), Is.False);
        }

        [Test]
        public void ResyncOutboxRetirementCannotRegisterAReceiverAfterTheSceneCleanupPass()
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            var replacement = Receiver(ClientStore(_second));
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
            var box = Own(_client.CreateTickInputOutbox<RuntimeInputConsumptionAtomTestCommand>(binding, new RuntimeTickInputOutboxLimits(64, 32, 128 * 1024, 8, 1200, 5)));
            Assert.That(receiver.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            var attempted = false;
            var registered = true;
            box.Retired += () => { attempted = true; registered = _client.RegisterCoherentSampleReceiver(replacement); };
            _client.ReceiveJournalBatch(null);
            Assert.That(attempted, Is.True);
            Assert.That(registered, Is.False);
            Assert.That(_client.IsReplicaReady, Is.False);
            Assert.That(receiver.IsDisposed, Is.True);
            Assert.That(replacement.IsDisposed, Is.False);
            Assert.That(_client.RetireCoherentSampleStream(replacement.Stream), Is.False);
        }

#if MIRROR
        [TestCase(0, false, false)]
        [TestCase(1, false, false)]
        [TestCase(0, true, false)]
        [TestCase(1, true, false)]
        [TestCase(1, false, true)]
        public void HostLocalAndRemoteProtocolRoutesCommitTheSameCapturedSampleAndSeparateProofs(int connectionId, bool recoverLostWindow, bool retireInputDuringBudget)
        {
            const int PACKET_BYTES = 400;
            RuntimeSessionManifestSnapshot manifest = null;
            var decoded = new List<RuntimeCoherentSampleProofResult>();
            var applied = new List<RuntimeCoherentSampleProofResult>();
            var rejected = new List<string>();
            var fragments = 0;
            var deliver = !recoverLostWindow;
            var now = 0d;
            RuntimeTickInputServerRegistration inputRegistration = null;
            RuntimeTickInputBindingIdentity? inputBinding = null;
            int PayloadBudget(int _)
            {
                if (retireInputDuringBudget)
                    inputRegistration.Dispose();
                return RuntimeCoherentSampleTransportBudget.GetPayloadBudget(PACKET_BYTES);
            }
            RuntimeProtocolServerCoordinator server = null;
            var context = new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _codecs, _policies, _world, _streams, inputSchema: _inputs, tickInputs: _tickServer, coherentSampleProfiles: _profiles);
            server = Own(new RuntimeProtocolServerCoordinator(context, new RuntimeProtocolServerOutput((_, value) => manifest = value, (_, code, detail) => rejected.Add($"{code}: {detail}"), (_, value) => _client.ReceiveBaselineChunk(value, 0), (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, tickInputOwnership: (_, _) => { }, tickInputReceipt: (_, _) => { }, tickInputRetired: (_, _, _) => { }, coherentSampleFragment: (_, value) =>
            {
                Assert.That(RuntimeCoherentSampleTransportBudget.Fits(value, PACKET_BYTES), Is.True);
                fragments++;
                if (deliver)
                    _client.ReceiveCoherentSampleFragment(Woven(new RtCoherentSampleFragment { Value = value }).Value, now);
            }, coherentSamplePayloadBytes: PayloadBudget, coherentSampleRetired: (_, stream, reason) =>
            {
                var message = Woven(new RtCoherentSampleRetired { Stream = stream, Reason = reason });
                _client.ReceiveCoherentSampleRetired(message.Stream, message.Reason);
            }, coherentSampleRetirement: (_, value) => _client.ReceiveCoherentSampleRetirement(Woven(new RtCoherentSampleRetirement { Value = value }).Value, now)), firstSessionId: 7));
            _client = new RuntimeProtocolClientCoordinator(Context(), new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, ack => server.ReceiveAck(connectionId, ack), _ => { }, _ => { }, tickInput: _ => { }, tickInputFitsTransport: _ => true, coherentSampleDecoded: proof => decoded.Add(server.ReceiveCoherentDecoded(connectionId, Woven(new RtCoherentSampleDecoded { Value = proof }).Value, now)), coherentSampleApplied: proof => applied.Add(server.ReceiveCoherentApplied(connectionId, Woven(new RtCoherentSampleApplied { Value = proof }).Value, now)), coherentSampleRecovery: request => server.ReceiveCoherentRecovery(connectionId, Woven(new RtCoherentSampleRecovery { Value = request }).Value, now), coherentSampleRetired: (stream, reason) => server.ReceiveCoherentSampleRetired(connectionId, stream, reason), tickInputRetired: (binding, reason) => server.ReceiveTickInputRetired(connectionId, binding, reason)), 1);
            server.AddConnection(connectionId);
            _client.BeginHandshake();
            Assert.That(server.ReceiveHello(connectionId, _manifest.Descriptor, 11).Accepted, Is.True);
            Assert.That(manifest, Is.Not.Null);
            Assert.That(_client.ReceiveManifest(manifest.SessionId, manifest.Descriptor, manifest.Assets, manifest.Stores).Accepted, Is.True);
            Assert.That(server.ReceiveReady(connectionId, manifest.SessionId).Accepted, Is.True);
            Assert.That(_client.IsReplicaReady, Is.True);
            var receiver = Receiver(ClientStore(_first));
            if (retireInputDuringBudget)
            {
                var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
                inputBinding = binding;
                inputRegistration = Own(_tickServer.Register<RuntimeInputConsumptionAtomTestCommand>(binding, connectionId, (_, _, _) => { }, (in RuntimeInputConsumptionAtomTestCommand _, in RuntimeCommandAuthority _) => RuntimeCommandRejectCode.None, unit => new RuntimeTickInputServerAssignment(unit.Unit, 1, 1, 1, 11), new RuntimeTickInputServerPolicy(16, 16, 64 * 1024, 32, 5), new RuntimeCommandRatePolicy(100, 100), () => true));
                var box = _client.CreateTickInputOutbox<RuntimeInputConsumptionAtomTestCommand>(binding, new RuntimeTickInputOutboxLimits(16, 16, 64 * 1024, 4, 1200, 5));
                Assert.That(receiver.RegisterInput(box), Is.True);
            }
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            var initialHead = receiver.Binding.State.Head;
            var sourceBudget = new RuntimeTemporalHistoryBudget(16_000_000, 128);
            var source = _first.TakeRO(_actor);
            source.AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand { Grid = new int2(123, 0) });
            _first.SetDirty(_actor, 1);
            _first.FlushToQuiescence();
            Assert.That(rejected, Is.Empty);
            var history = Own(new RuntimeTemporalHistory(_codecs, sourceBudget, 4, 4, new RuntimeTemporalStoreSelection(_first, typeof(RuntimeInputConsumptionAtomTestCommand))));
            Assert.That(history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(_first, _actor, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(history.TryOwnObject(_first, _actor, new RuntimeTemporalStructureOwnerProbe(), out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(history.CaptureCompleted(10, out var capture), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            var cache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, receiver.Stream, sourceBudget, 4, 8));
            var codec = new RuntimeCoherentSampleCodec(_codecs, _profiles, cache);
            var sender = Own(new RuntimeCoherentSampleSender(cache, codec, connectionId, new RuntimeCoherentSampleSenderLimits(8), new RuntimeCoherentSampleRecoveryLimits(8, 4, 0.25, 10), () => true));
            Assert.That(server.RegisterCoherentSampleSender(connectionId, sender), Is.True);
            var identity = new RuntimeCoherentSampleIdentity(receiver.Stream, 1);
            var boundary = new RuntimeCoherentSampleBoundary(1, 1, 1, 10);
            var proofRows = inputBinding.HasValue ? new[] { new RuntimeTickInputConsumptionProof(inputBinding.Value, identity, boundary, 0, Array.Empty<RuntimeTickInputUnitConsumption>()) } : Array.Empty<RuntimeTickInputConsumptionProof>();
            var inputs = new RuntimeCoherentSampleInputProofSet(identity, boundary, proofRows);
            Assert.That(cache.TryCaptureCompleted(history, capture, identity, boundary, new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), inputs.ProofHash, out var sample), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Own(sample);
            var sent = server.SendCoherentSample(sender, sample, inputs);
            if (retireInputDuringBudget)
            {
                Assert.That(sent, Is.EqualTo(RuntimeCoherentSampleSendResult.Retired));
                Assert.That(fragments, Is.Zero);
                Assert.That(decoded, Is.Empty);
                Assert.That(receiver.IsDisposed, Is.True);
                Assert.That(inputRegistration.IsActive, Is.False);
                Assert.That(receiver.Binding.State.Head, Is.EqualTo(initialHead));
                return;
            }
            Assert.That(sent, Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
            if (recoverLostWindow)
            {
                Assert.That(decoded, Is.Empty, "Every first-sample datagram was lost.");
                sender.AbsoluteSampleRequested += _ =>
                {
                    identity = new RuntimeCoherentSampleIdentity(receiver.Stream, 2);
                    inputs = new RuntimeCoherentSampleInputProofSet(identity, boundary, Array.Empty<RuntimeTickInputConsumptionProof>());
                    Assert.That(cache.TryCaptureCompleted(history, capture, identity, boundary, new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute), Array.Empty<RuntimeCoherentDependency>(), inputs.ProofHash, out var recovery), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                    Own(recovery);
                    Assert.That(server.SendCoherentSample(sender, recovery, inputs), Is.EqualTo(RuntimeCoherentSampleSendResult.Sent));
                };
                now = 0.1;
                Assert.That(_client.RequestCoherentRecovery(receiver.Stream, now), Is.True);
                Assert.That(decoded, Is.Empty, "The initial recovery batch was also lost.");
                Assert.That(sender.NeedsAbsolute, Is.True);
                Assert.That(receiver.Binding.State.Head, Is.EqualTo(initialHead));
                deliver = true;
                now = 0.4;
                server.MaintainCoherentSamples(now);
                Assert.That(sender.NeedsAbsolute, Is.False);
                Assert.That(receiver.IsRecovering, Is.False);
                Assert.That(sender.RetiredThrough, Is.EqualTo(1));
                Assert.That(receiver.RetiredThrough, Is.EqualTo(1));
            }
            Assert.That(fragments, Is.GreaterThan(1));
            Assert.That(decoded, Is.EqualTo(new[] { RuntimeCoherentSampleProofResult.Accepted }));
            Assert.That(applied, Is.Empty);
            Assert.That(sender.LatestDecoded.Sample, Is.EqualTo(identity));
            Assert.That(sender.LatestApplied.IsValid, Is.False);
            Assert.That(receiver.Binding.State.Confirmed.IsValid, Is.True);
            Assert.That(receiver.Binding.State.Head, Is.EqualTo(initialHead));
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)ClientStore(_first).TakeRO(_actor).GetById(1)).Grid.x, Is.Zero);
            var replayed = 0;
            var completed = 0;
            Assert.That(receiver.TryApplyLatest(11, (_, _) => { replayed++; return RuntimeTemporalHistoryResult.Success; }, () => { completed++; return RuntimeTemporalHistoryResult.Success; }), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
            Assert.That(replayed, Is.EqualTo(1));
            Assert.That(completed, Is.EqualTo(1));
            Assert.That(applied, Is.EqualTo(new[] { RuntimeCoherentSampleProofResult.Accepted }));
            Assert.That(sender.LatestApplied.Sample, Is.EqualTo(identity));
            Assert.That(receiver.AppliedHead, Is.EqualTo(receiver.Binding.State.Head));
            Assert.That(receiver.AppliedHead.Anchor, Is.EqualTo(receiver.Binding.State.Confirmed));
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)ClientStore(_first).TakeRO(_actor).GetById(1)).Grid.x, Is.EqualTo(123));
            Assert.That(((RuntimeInputConsumptionAtomTestCommand)source.GetById(1)).Grid.x, Is.EqualTo(123));
        }

        private static T Woven<T>(T message) where T : struct, NetworkMessage
        {
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(message, writer);
            using var reader = NetworkReaderPool.Get(writer.ToArray());
            Assert.That(NetworkMessages.UnpackId(reader, out var id), Is.True);
            Assert.That(id, Is.EqualTo(NetworkMessageId<T>.Id));
            var result = reader.Read<T>();
            Assert.That(reader.Remaining, Is.Zero);
            return result;
        }
#endif

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void EveryHardCloseEntryPointRetiresTheWholeInputCohortBeforeEarlyUserObservers(int entryPoint)
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            var actor = new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor);
            var firstBinding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, actor, 1);
            var secondBinding = new RuntimeTickInputBindingIdentity(7, 2, 1, 1, actor, 1);
            var first = Own(new RuntimeTickInputOutbox(_inputs, typeof(RuntimeInputConsumptionAtomTestCommand), RuntimeNetworkPatchCodecContext.ForActiveRealm(StoreRealm.Client), firstBinding, new RuntimeTickInputOutboxLimits(16, 16, 64 * 1024, 4, 1200, 5)));
            var second = Own(new RuntimeTickInputOutbox(_inputs, typeof(RuntimeInputConsumptionAtomTestCommand), RuntimeNetworkPatchCodecContext.ForActiveRealm(StoreRealm.Client), secondBinding, new RuntimeTickInputOutboxLimits(16, 16, 64 * 1024, 4, 1200, 5)));
            var notifications = new List<RuntimeTickInputBindingIdentity>();
            first.Retired += () => Assert.That(second.IsRetired, Is.True);
            receiver.Retired += () => { Assert.That(first.IsRetired, Is.True); Assert.That(second.IsRetired, Is.True); };
            _client.TickInputRetired += (binding, _) => notifications.Add(binding);
            Assert.That(_client.RegisterTickInputOutbox(first), Is.True);
            Assert.That(_client.RegisterTickInputOutbox(second), Is.True);
            Assert.That(receiver.RegisterInput(first), Is.True);
            Assert.That(receiver.RegisterInput(second), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            if (entryPoint == 0)
                _client.RetireCoherentSampleStream(receiver.Stream, RuntimeCoherentSampleRetirementReason.AuthorizationChanged);
            else if (entryPoint == 1)
                receiver.Retire(RuntimeCoherentSampleRetirementReason.WindowExceeded);
            else
                first.Dispose();
            Assert.That(receiver.IsDisposed, Is.True);
            Assert.That(first.IsRetired && second.IsRetired, Is.True);
            Assert.That(notifications, Is.EquivalentTo(new[] { firstBinding, secondBinding }));
            Assert.That(_client.RequestCoherentRecovery(receiver.Stream, 1), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisposedTemporalOwnersCloseTheirRegisteredCohortOnMaintenance(bool disposeState)
        {
            MakeReady();
            var receiver = Receiver(ClientStore(_first));
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, new NetObjectRef(new NetStoreRef(_first.Id, _first.StoreGeneration), _actor), 1);
            var box = _client.CreateTickInputOutbox<RuntimeInputConsumptionAtomTestCommand>(binding, new RuntimeTickInputOutboxLimits(16, 16, 64 * 1024, 4, 1200, 5));
            Assert.That(receiver.RegisterInput(box), Is.True);
            Assert.That(_client.RegisterCoherentSampleReceiver(receiver), Is.True);
            if (disposeState)
                receiver.Binding.State.Dispose();
            else
                receiver.Binding.Dispose();
            _client.MaintainCoherentSamples(1);
            Assert.That(receiver.IsDisposed, Is.True);
            Assert.That(box.IsRetired, Is.True);
            Assert.That(_client.RetireCoherentSampleStream(receiver.Stream), Is.False);
        }

        private void MakeReady(RuntimeProtocolFeatures? expectedFeatures = null)
        {
            _client = new RuntimeProtocolClientCoordinator(Context(expectedFeatures), Output(), 1);
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            var serverContext = new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _codecs, _policies, _world, _streams, inputSchema: _inputs, tickInputs: _tickServer, coherentSampleProfiles: _profiles);
            var projection = new RuntimeServerStoreProjection(serverContext);
            foreach (var store in new[] { _first, _second })
            {
                var baseline = projection.BuildBaseline(store, 1, 1, new RuntimeConnectionStoreShadow(), out _);
                var payload = new RuntimeStoreBaselineCodec(_codecs).Encode(baseline);
                foreach (var chunk in RuntimeBaselineChunker.Split(7, baseline.Store, 1, 1, baseline.StoreRevision, payload))
                {
                    _client.ReceiveBaselineChunk(chunk, 0);
                }
            }
            Assert.That(_client.IsReplicaReady, Is.True);
        }

        private RuntimeCoherentSampleReceiver Receiver(RuntimeStore store, RuntimeTemporalState existingState = null, RuntimeCoherentStreamIdentity? identity = null)
        {
            var budget = existingState?.Budget ?? new RuntimeTemporalHistoryBudget(16_000_000, 128);
            RuntimeTemporalReadLease initial = null;
            var state = existingState;
            if (state == null)
            {
                var value = store.TakeRO(_actor);
                value.AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand());
                store.SetDirty(_actor, 1);
                store.FlushToQuiescence();
                var history = Own(new RuntimeTemporalHistory(_codecs, budget, 4, 4, new RuntimeTemporalStoreSelection(store, typeof(RuntimeInputConsumptionAtomTestCommand))));
                Assert.That(history.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(store, _actor, out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Assert.That(history.TryOwnObject(store, _actor, new RuntimeTemporalStructureOwnerProbe(), out _), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Assert.That(history.CaptureCompleted(0, out var capture), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Assert.That(history.TryRead(capture, out initial), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Own(initial);
                Assert.That(history.TryCreateState(capture, out state), Is.EqualTo(RuntimeTemporalHistoryResult.Success));
                Own(state);
            }
            var stream = identity ?? Stream();
            var binding = Own(new RuntimeCoherentTemporalBinding(state, _profile, stream, (_, handle) => initial != null && initial.TryFind(handle, out var definition) ? definition : null));
            var cache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, stream, budget, 4, 8));
            return Own(new RuntimeCoherentSampleReceiver(binding, cache, _profiles, new RuntimeCoherentSampleAssemblyLimits(4, 4, 1_000_000, 256, 5), new RuntimeCoherentSampleRecoveryLimits(4, 2, 0.25, 20), _ => RuntimeTemporalHistoryResult.Success));
        }

        private RuntimeProtocolContext Context(RuntimeProtocolFeatures? expectedFeatures = null)
        {
            var descriptor = _manifest.Descriptor;
            if (expectedFeatures.HasValue)
                descriptor.SupportedFeatures = expectedFeatures.Value;
            return new RuntimeProtocolContext(new RuntimeSessionClientExpectation(descriptor, _manifest.Assets, new[] { _first.Id.ToString(), _second.Id.ToString() }), _catalog, _assets, _templates, _codecs, _policies, _world, _streams, inputSchema: _inputs, coherentSampleProfiles: _profiles);
        }

        private static RuntimeProtocolClientOutput Output(bool decoded = true, bool applied = true) => new((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }, tickInput: _ => { }, tickInputFitsTransport: _ => true, coherentSampleDecoded: decoded ? _ => { } : null, coherentSampleApplied: applied ? _ => { } : null, coherentSampleRecovery: _ => { }, coherentSampleRetired: (_, _) => { }, tickInputRetired: (_, _) => { });
        private RuntimeCoherentStreamIdentity Stream() => new(7, ++_nextStream, 1, 1);
        private static RuntimeCoherentSampleFragment Fragment(RuntimeCoherentStreamIdentity stream) => new(new RuntimeCoherentSampleIdentity(stream, 1), Hash(), Hash(), 1, 1, 0, new byte[] { 0 });
        private static RuntimeStore ClientStore(RuntimeStore server) => RuntimeStores.GetRuntimeStore(server.Id, StoreRealm.Client);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
        private static string Hash() => new('a', 64);
    }
}
