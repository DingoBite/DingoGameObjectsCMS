#if UNITY_EDITOR && MIRROR
using System;
using System.Collections.Generic;
using System.Reflection;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.Mirror.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using Mirror;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    public class RuntimeInputProtocolTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Value;
        public void Execute(GameRuntimeCommand command) { }
    }

    public class RuntimeInputProtocolTestCodec : RuntimeComponentPatchCodec<RuntimeInputProtocolTestCommand>
    {
        public override uint FieldCount => 1;
        public RuntimeInputProtocolTestCodec() : base(1) { }
        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field)
        {
            field = fieldId == 1 ? typeof(RuntimeInputProtocolTestCommand).GetField(nameof(RuntimeInputProtocolTestCommand.Value)) : null;
            return field != null;
        }
        protected override RuntimeInputProtocolTestCommand CloneTyped(RuntimeInputProtocolTestCommand value) => new() { Value = value.Value };
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputProtocolTestCommand value, RuntimePatchCodecContext context) => writer.WriteInt32(value.Value);
        protected override RuntimeInputProtocolTestCommand ReadCanonicalTyped(CanonicalPatchBinaryReader reader, RuntimePatchCodecContext context) => new() { Value = reader.ReadInt32() };
        protected override void CollectFieldPatchesTyped(RuntimeInputProtocolTestCommand baseline, RuntimeInputProtocolTestCommand current, List<FieldPatch> fields, RuntimePatchCodecContext context)
        {
            if (baseline.Value == current.Value)
                return;
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteInt32(current.Value);
            fields.Add(new FieldPatch(1, FieldPatchKind.Set, writer.ToArray()));
        }
        protected override void ApplyFieldPatchTyped(RuntimeInputProtocolTestCommand target, FieldPatch patch, RuntimePatchCodecContext context)
        {
            var reader = new CanonicalPatchBinaryReader(patch.Payload);
            target.Value = reader.ReadInt32();
            reader.RequireEnd();
        }
    }

    public class RuntimeInputProtocolTests
    {
        private World _world;
        private GameObject _ownedCoroutineParent;
        private IDisposable _registryScope;
        private RuntimeStore _store;
        private GameAssetTemplateCache _templates;
        private GameAssetLibraryLock _assets;
        private RuntimeSessionAssetCatalog _catalog;
        private RuntimePatchCodecRegistry _patches;
        private RuntimeReplicationPolicyRegistry _policies;
        private RuntimeStateStreamProfileRegistry _streams;
        private RuntimeCommandSchemaRegistry _schema;
        private RuntimeInputCoordinator _inputs;
        private RuntimeProtocolServerCoordinator _server;
        private RuntimeProtocolClientCoordinator _client;
        private RuntimeSessionManifestTemplate _manifest;
        private readonly List<(ulong Session, RuntimeCommandEnvelope Envelope)> _sentInputs = new();
        private readonly List<(ulong Session, RuntimeInputReceipt Receipt)> _receipts = new();
        private RuntimeSessionManifestSnapshot _session;
        private int _executed;

        [SetUp]
        public void SetUp()
        {
            _sentInputs.Clear();
            _receipts.Clear();
            _executed = 0;
            RuntimeStores.ResetState();
            if (CoroutineParent.GetNoCheck() == null)
            {
                _ownedCoroutineParent = new GameObject(nameof(RuntimeInputProtocolTests));
                _ownedCoroutineParent.AddComponent<CoroutineParent>();
            }
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputProtocolTestCommand)) }, ReservedIds = new List<int>() });
            _world = new World(nameof(RuntimeInputProtocolTests));
            RuntimeStores.SetupWorld(_world);
            _world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            _store = RuntimeStores.GetOrAddRuntimeStore(new FixedString32Bytes("input-protocol"));
            _assets = new GameAssetLibraryLock().Seal();
            _catalog = RuntimeSessionAssetCatalog.FromLock(_assets);
            _patches = new RuntimePatchCodecRegistry("input-protocol-tests");
            _templates = new GameAssetTemplateCache(_patches, RuntimeTemplatePatchCodecContext.Instance);
            _policies = new RuntimeReplicationPolicyRegistry();
            _policies.Seal(Array.Empty<uint>());
            _streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(new RuntimeInputProtocolTestCodec(), 1, new string('a', 64));
            _schema.Seal();
            _inputs = new RuntimeInputCoordinator(_schema);
            var descriptor = new RuntimeSessionDescriptor { ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "input-protocol-tests", RuntimeSchemaHash = _patches.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(_catalog.ManifestEntries), StateStreamCatalogHash = _streams.CatalogHash, InputCatalogHash = _schema.CatalogHash };
            _manifest = new RuntimeSessionManifestTemplate(descriptor, _catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _store.Id, StoreGeneration = _store.StoreGeneration } });
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                _client?.Dispose();
                _server?.Dispose();
                _inputs?.Dispose();
                RuntimeStores.ResetState();
                _templates?.Clear();
                if (_world != null && _world.IsCreated)
                    _world.Dispose();
                if (_ownedCoroutineParent != null)
                    UnityEngine.Object.DestroyImmediate(_ownedCoroutineParent);
            }
            finally
            {
                _client = null;
                _server = null;
                _registryScope?.Dispose();
                _registryScope = null;
            }
        }

        [Test]
        public void HandshakeRejectsDifferentInputSchemaAndAcceptsLegacyEmptySchema()
        {
            var descriptor = _manifest.Descriptor;
            var other = descriptor;
            other.InputCatalogHash = "different-input-layout";
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, other), Is.EqualTo(RuntimeProtocolRejectCode.InputCatalogMismatch));
            var handshake = new RuntimeSessionServerHandshake(1, _manifest);
            Assert.That(handshake.ReceiveHello(other, 2).RejectCode, Is.EqualTo(RuntimeProtocolRejectCode.InputCatalogMismatch));
            descriptor.InputCatalogHash = null;
            other.InputCatalogHash = string.Empty;
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, other), Is.EqualTo(RuntimeProtocolRejectCode.None));
        }

        [Test]
        public void ContextRejectsMismatchedInputSchema()
        {
            var empty = RuntimeCommandSchemaRegistry.CreateEmptySealed();
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _world, _streams, inputSchema: empty));
        }

        [Test]
        public void ClientTracksExactInputReceiptsAcrossLaterRejectionAndEarlierSuccess()
        {
            CreateClient();
            Assert.That(_client.SendInput(Command(1), _store.StoreGeneration), Is.Zero);
            MakeClientReady();
            var events = new List<RuntimeInputReceipt>();
            _client.InputReceiptReceived += events.Add;
            Assert.That(_client.SendInput(Command(1), _store.StoreGeneration), Is.EqualTo(1));
            Assert.That(_client.SendInput(Command(2), _store.StoreGeneration), Is.EqualTo(2));
            Assert.That(_sentInputs[0].Session, Is.EqualTo(7));
            Assert.That(_sentInputs[0].Envelope.ClientSequence, Is.EqualTo(1));
            var rejected = new RuntimeInputReceipt(2, 0, RuntimeCommandRejectCode.ValidationFailed, Array.Empty<RuntimeInputStoreRevision>());
            Assert.That(_client.ReceiveInputReceipt(8, rejected), Is.False, "A retired session cannot complete replacement inputs.");
            Assert.That(_client.ReceiveInputReceipt(7, rejected), Is.True);
            Assert.That(_client.ReceiveInputReceipt(7, new RuntimeInputReceipt(1, 0, RuntimeCommandRejectCode.None, Array.Empty<RuntimeInputStoreRevision>())), Is.False, "An out-of-order success must wait for its committed prefix before final publication.");
            var reference = new NetStoreRef(_store.Id, _store.StoreGeneration);
            var success = new RuntimeInputReceipt(1, 2, RuntimeCommandRejectCode.None, new[] { new RuntimeInputStoreRevision(reference, 100) });
            Assert.That(_client.ReceiveInputReceipt(7, success), Is.True, "A later rejected input cannot suppress an earlier processed receipt.");
            Assert.That(_client.InputCommittedThrough, Is.EqualTo(2));
            Assert.That(events.Count, Is.EqualTo(2));
            Assert.That(events[1].Stores[0].StoreRevision, Is.EqualTo(100), "Receipts can precede their reliable state publication.");
            Assert.That(_client.ReceiveInputReceipt(7, success), Is.False);
        }

        [Test]
        public void ClientRejectsForgedReceiptStoresAndForgetsRetiredRequests()
        {
            CreateClient();
            MakeClientReady();
            var sequence = _client.SendInput(Command(1), _store.StoreGeneration);
            var forged = new RuntimeInputReceipt(sequence, sequence, RuntimeCommandRejectCode.None, new[] { new RuntimeInputStoreRevision(new NetStoreRef(_store.Id, _store.StoreGeneration + 1), 1) });
            Assert.That(_client.ReceiveInputReceipt(7, forged), Is.False);
            Assert.That(_client.ForgetInput(sequence), Is.True);
            Assert.That(_client.ReceiveInputReceipt(7, new RuntimeInputReceipt(sequence, sequence, RuntimeCommandRejectCode.None, Array.Empty<RuntimeInputStoreRevision>())), Is.False);
        }

        [Test]
        public void ServerRejectsWrongSessionAndRetiresDelayedCompletionOnConnectionReplacement()
        {
            RuntimeInputCompletion completion = null;
            using var registration = _inputs.Register<RuntimeInputProtocolTestCommand>((command, authority, pending) => { _executed++; completion = pending; }, (in RuntimeInputProtocolTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None, 64, new RuntimeCommandRatePolicy(10, 10));
            CreateServer();
            _server.AddConnection(1);
            Assert.That(_server.ReceiveHello(1, _manifest.Descriptor, 11).Accepted, Is.True);
            Assert.That(_server.ReceiveReady(1, _session.SessionId).Accepted, Is.True);
            var payload = _schema.Encode(Command(1), RuntimeNetworkPatchCodecContext.ForActiveRealm(StoreRealm.Server), out var type);
            var envelope = new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = 1, ExpectedStoreGeneration = _store.StoreGeneration, Payload = payload };
            _server.ReceiveInput(1, _session.SessionId + 1, envelope, 0);
            Assert.That(_executed, Is.Zero);
            Assert.That(_receipts.Count, Is.EqualTo(1));
            Assert.That(_receipts[0].Receipt.RejectCode, Is.EqualTo(RuntimeCommandRejectCode.SessionNotReady));
            _receipts.Clear();
            _server.ReceiveInput(1, _session.SessionId, envelope, 0);
            Assert.That(_executed, Is.EqualTo(1));
            Assert.That(completion, Is.Not.Null);
            _server.RemoveConnection(1);
            _server.AddConnection(1);
            completion.Processed(_store);
            _store.FlushToQuiescence();
            Assert.That(_receipts, Is.Empty, "Completion from a retired connection cannot publish into its replacement.");
        }

        [Test]
        public void ReliableWireRoundTripsInputAndImmutableReceipt()
        {
            var envelope = new RtInputEnvelope { SessionId = 71, Value = new RuntimeCommandEnvelope { ClientSequence = 9, CommandTypeId = 1, ExpectedStoreGeneration = _store.StoreGeneration, Payload = new byte[] { 1, 2, 3 } } };
            using var writer = NetworkWriterPool.Get();
            NetworkMessages.Pack(envelope, writer);
            using var reader = NetworkReaderPool.Get(writer.ToArraySegment());
            Assert.That(NetworkMessages.UnpackId(reader, out _), Is.True);
            var received = reader.Read<RtInputEnvelope>();
            Assert.That(received.SessionId, Is.EqualTo(71));
            Assert.That(received.Value.ClientSequence, Is.EqualTo(9));
            Assert.That(received.Value.Payload, Is.EqualTo(envelope.Value.Payload));
            var receipt = new RtInputReceipt { SessionId = 71, Value = new RuntimeInputReceipt(9, 10, RuntimeCommandRejectCode.None, new[] { new RuntimeInputStoreRevision(new NetStoreRef(_store.Id, _store.StoreGeneration), 55) }) };
            using var receiptWriter = NetworkWriterPool.Get();
            NetworkMessages.Pack(receipt, receiptWriter);
            using var receiptReader = NetworkReaderPool.Get(receiptWriter.ToArraySegment());
            Assert.That(NetworkMessages.UnpackId(receiptReader, out _), Is.True);
            var restored = receiptReader.Read<RtInputReceipt>();
            Assert.That(restored.SessionId, Is.EqualTo(71));
            Assert.That(restored.Value.InputSequence, Is.EqualTo(9));
            Assert.That(restored.Value.CommittedThrough, Is.EqualTo(10));
            Assert.That(restored.Value.Stores[0].Store.StoreId, Is.EqualTo(_store.Id));
            Assert.That(restored.Value.Stores[0].StoreRevision, Is.EqualTo(55));
        }

        private void CreateClient()
        {
            var context = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _world, _streams, inputSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(context, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }, input: (session, envelope) => _sentInputs.Add((session, envelope))), 2);
        }

        private void MakeClientReady()
        {
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            var projection = new RuntimeServerStoreProjection(new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _world, _streams, inputs: _inputs, inputSchema: _schema));
            var baseline = projection.BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _);
            var payload = new RuntimeStoreBaselineCodec(_patches).Encode(baseline);
            foreach (var chunk in RuntimeBaselineChunker.Split(7, baseline.Store, 1, 1, baseline.StoreRevision, payload))
            {
                _client.ReceiveBaselineChunk(chunk, 0);
            }
            Assert.That(_client.IsReplicaReady, Is.True);
        }

        private void CreateServer()
        {
            var context = new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _world, _streams, inputs: _inputs, inputSchema: _schema);
            _server = new RuntimeProtocolServerCoordinator(context, new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, inputReceipt: (_, session, receipt) => _receipts.Add((session, receipt))));
        }

        private GameRuntimeCommand Command(int value)
        {
            var command = new GameRuntimeCommand();
            command.AddOrReplace(new RuntimeInputProtocolTestCommand { Value = value });
            return command;
        }
    }
}
#endif
