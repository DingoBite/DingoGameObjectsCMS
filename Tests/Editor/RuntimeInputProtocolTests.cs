#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Fixtures;
using DingoUnityExtensions;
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
    public class RuntimeInputProtocolTestCommand : GameRuntimeComponent, ICommandLogic
    {
        public int Value;
        [NonSerialized] public Action Executor;
        public void Execute(GameRuntimeCommand command) => Executor?.Invoke();
    }

    public class RuntimeInputProtocolTestCodec : RuntimeComponentPatchCodec<RuntimeInputProtocolTestCommand>
    {
        public override uint FieldCount => 1;
        public RuntimeInputProtocolTestCodec() : base(1) { }
        public override bool HasField(uint fieldId) => fieldId == 1;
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

    public class RuntimeReentrantCommandProtocolTestCodec : RuntimeInputProtocolTestCodec
    {
        public Action BeforeWrite;
        protected override void WriteCanonicalTyped(CanonicalPatchBinaryWriter writer, RuntimeInputProtocolTestCommand value, RuntimePatchCodecContext context)
        {
            BeforeWrite?.Invoke();
            base.WriteCanonicalTyped(writer, value, context);
        }
    }

    public class RuntimeTickInputProtocolTestCodec : RuntimeInputProtocolTestCodec
    {
        public override bool HasField(uint fieldId) => fieldId == 0;
        public override RuntimeComponentFieldSchema FieldSchema { get; } = new(typeof(RuntimeInputProtocolTestCommand), new uint[] { 0 });
        public override bool TryGetFieldInfo(uint fieldId, out FieldInfo field)
        {
            field = fieldId == 0 ? typeof(RuntimeInputProtocolTestCommand).GetField(nameof(RuntimeInputProtocolTestCommand.Value)) : null;
            return field != null;
        }
    }

    public class RuntimeInputProtocolTests
    {
        private RuntimeSessionTestScope _scope;
        private RuntimeSessionContext _replica;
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
        private RuntimeTickInputServerCoordinator _tickInputs;
        private GameAsset _tickAsset;
        private RuntimeTypedCommandCoordinator _typedCommands;
        private RuntimeTypedCommandCoordinator _clientCommands;
        private RuntimeServerCommandCoordinator _serverCommands;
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
            _typedCommands = null;
            _clientCommands = null;
            _serverCommands = null;
            _tickInputs = null;
            _tickAsset = null;
            _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputProtocolTestCommand)) }, ReservedIds = new List<int>() });
            _scope = new RuntimeSessionTestScope(RuntimeExecutionRole.ServerAuthoritative, preserveInstalledRuntimeTypes: true);
            _replica = _scope.AddPeer(RuntimeExecutionRole.ClientReplica);
            _store = _scope.Session.Stores.GetOrAddRuntimeStore(new FixedString32Bytes("input-protocol"));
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
            _inputs = new RuntimeInputCoordinator(_schema, _scope.Life);
            var descriptor = new RuntimeSessionDescriptor { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = "input-protocol-tests", RuntimeSchemaHash = _patches.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(_catalog.ManifestEntries), StateStreamCatalogHash = _streams.CatalogHash, InputCatalogHash = _schema.CatalogHash };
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
                _tickInputs?.Dispose();
                _typedCommands?.Dispose();
                _clientCommands?.Dispose();
                _serverCommands?.Dispose();
            }
            finally
            {
                try
                {
                    _scope?.Dispose();
                }
                finally
                {
                    _templates?.Clear();
                    if (_tickAsset != null)
                        UnityEngine.Object.DestroyImmediate(_tickAsset);
                    _client = null;
                    _server = null;
                    _registryScope?.Dispose();
                    _registryScope = null;
                }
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
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: empty));
        }

        [Test]
        public void ContextCannotBorrowSemanticOrCoherentHashesFromUnregisteredCatalogs()
        {
            var descriptor = _manifest.Descriptor;
            descriptor.InputConsumptionCatalogHash = new string('b', 64);
            var manifest = new RuntimeSessionManifestTemplate(descriptor, _manifest.Assets, _manifest.Stores);
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema));
            descriptor = _manifest.Descriptor;
            descriptor.CoherentSampleCatalogHash = new string('c', 64);
            manifest = new RuntimeSessionManifestTemplate(descriptor, _manifest.Assets, _manifest.Stores);
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema));
        }

        [Test]
        public void EmptyCoherentCatalogIsMetadataOnlyAndRequiresSealing()
        {
            var profiles = new RuntimeCoherentSampleProfileRegistry();
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema, coherentSampleProfiles: profiles));
            profiles.Seal();
            var context = new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema, coherentSampleProfiles: profiles);
            Assert.That(context.CoherentSampleProfiles, Is.SameAs(profiles));
            Assert.That(context.ManifestTemplate.Descriptor.SupportedFeatures, Is.EqualTo(RuntimeProtocolFeatures.None));
        }

        [Test]
        public void ContextRequiresExactConsumptionSemanticsEvenWhenCanonicalCommandCatalogMatches()
        {
            var schema = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
            var original = schema.GetConsumption(typeof(RuntimeInputConsumptionTestCommand));
            var command = schema.Entries.Single().Descriptor;
            var changed = new RuntimeCommandSchemaRegistry();
            changed.Register(new RuntimeInputConsumptionFixtureGenerated_CommandCodec_1(), command.Version, command.LayoutHash, command.MaximumCanonicalBytes);
            var units = original.Units.Select((unit, index) => new RuntimeInputUnitSchema(unit.UnitId, index == 0 ? RuntimeInputConsumptionKind.OrderedTransition : unit.Kind, unit.Fields.ToArray())).ToArray();
            changed.RegisterConsumption(new RuntimeInputConsumptionSchema(command.TypeId, command.Version, command.LayoutHash, original.SharedFields.ToArray(), units));
            changed.Seal();
            Assert.That(changed.CatalogHash, Is.EqualTo(schema.CatalogHash));
            Assert.That(changed.ConsumptionCatalogHash, Is.Not.EqualTo(schema.ConsumptionCatalogHash));
            var descriptor = _manifest.Descriptor;
            descriptor.InputCatalogHash = schema.CatalogHash;
            descriptor.InputConsumptionCatalogHash = schema.ConsumptionCatalogHash;
            var manifest = new RuntimeSessionManifestTemplate(descriptor, _manifest.Assets, _manifest.Stores);
            var context = new RuntimeProtocolContext(manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: schema);
            Assert.That(context.InputSchema, Is.SameAs(schema));
            Assert.That(context.ManifestTemplate.Descriptor.SupportedFeatures, Is.EqualTo(RuntimeProtocolFeatures.None));
            using var inputs = new RuntimeInputCoordinator(changed, _scope.Life);
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: changed));
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputs: inputs, inputSchema: schema));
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
            var payload = _schema.Encode(Command(1), RuntimeNetworkPatchCodecContext.ForLife(_scope.Life, StoreRealm.Server), out var type);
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
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(envelope, writer);
            var reader = new RuntimeWireReader(writer.ToArraySegment());
            Assert.That(RuntimeWireCodec.UnpackId(reader, out _), Is.True);
            var received = reader.Read<RtInputEnvelope>();
            Assert.That(received.SessionId, Is.EqualTo(71));
            Assert.That(received.Value.ClientSequence, Is.EqualTo(9));
            Assert.That(received.Value.Payload, Is.EqualTo(envelope.Value.Payload));
            var receipt = new RtInputReceipt { SessionId = 71, Value = new RuntimeInputReceipt(9, 10, RuntimeCommandRejectCode.None, new[] { new RuntimeInputStoreRevision(new NetStoreRef(_store.Id, _store.StoreGeneration), 55) }) };
            using var receiptWriter = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(receipt, receiptWriter);
            var receiptReader = new RuntimeWireReader(receiptWriter.ToArraySegment());
            Assert.That(RuntimeWireCodec.UnpackId(receiptReader, out _), Is.True);
            var restored = receiptReader.Read<RtInputReceipt>();
            Assert.That(restored.SessionId, Is.EqualTo(71));
            Assert.That(restored.Value.InputSequence, Is.EqualTo(9));
            Assert.That(restored.Value.CommittedThrough, Is.EqualTo(10));
            Assert.That(restored.Value.Stores[0].Store.StoreId, Is.EqualTo(_store.Id));
            Assert.That(restored.Value.Stores[0].StoreRevision, Is.EqualTo(55));
        }

        [Test]
        public void TypedCommandCatalogsAreIndependentHandshakeRequirements()
        {
            ConfigureTypedCatalogs();
            var descriptor = _manifest.Descriptor;
            var incompatible = descriptor;
            incompatible.CommandCatalogHash = "wrong-ordinary";
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, incompatible), Is.EqualTo(RuntimeProtocolRejectCode.CommandCatalogMismatch));
            incompatible = descriptor;
            incompatible.ServerCommandCatalogHash = "wrong-server";
            Assert.That(RuntimeSessionDescriptorValidator.Validate(descriptor, incompatible), Is.EqualTo(RuntimeProtocolRejectCode.CommandCatalogMismatch));
            var empty = RuntimeCommandSchemaRegistry.CreateEmptySealed();
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, commandSchema: empty, serverCommandSchema: _schema));
        }

        [Test]
        public void TypedOrdinaryResultsFenceSessionExactPendingAndDuplicates()
        {
            ConfigureTypedCatalogs();
            var sent = new List<(ulong Session, RuntimeCommandEnvelope Envelope)>();
            _client = new RuntimeProtocolClientCoordinator(TypedContext(false), new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => Assert.Fail("Wire delivery must include its session."), sessionCommand: (session, envelope) => sent.Add((session, envelope))), 2);
            Assert.That(_client.SendCommand(Command(1), _store.StoreGeneration), Is.Zero);
            MakeTypedClientReady();
            var receipts = new List<RuntimeCommandResult>();
            _client.CommandResultReceived += receipts.Add;
            Assert.That(_client.SendCommand(Command(1), _store.StoreGeneration), Is.EqualTo(1));
            Assert.That(_client.SendCommand(Command(2), _store.StoreGeneration), Is.EqualTo(2));
            Assert.That(sent[0].Session, Is.EqualTo(7));
            var reject = new RuntimeCommandResult(2, RuntimeCommandRejectCode.ValidationFailed);
            Assert.That(_client.ReceiveCommandResult(8, reject), Is.False);
            Assert.That(_client.ReceiveCommandResult(7, reject), Is.True);
            Assert.That(_client.ReceiveCommandResult(7, reject), Is.False);
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(1, RuntimeCommandRejectCode.None)), Is.True);
            Assert.That(receipts.Count, Is.EqualTo(2));
            var forgotten = _client.SendCommand(Command(3), _store.StoreGeneration);
            Assert.That(_client.ForgetCommand(forgotten), Is.True);
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(forgotten, RuntimeCommandRejectCode.None)), Is.False);
        }

        [Test]
        public void ServerCommandsSkipUnreadyRecipientsWithoutReplayOrSequenceGaps()
        {
            ConfigureTypedCatalogs();
            var sent = new List<(int Connection, ulong Session, RuntimeCommandEnvelope Envelope)>();
            var preparingSends = new List<int>();
            _server = new RuntimeProtocolServerCoordinator(TypedContext(true), new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (connection, _) => preparingSends.Add(_server.SendServerCommand(Command(99), _store.StoreGeneration, new[] { connection })), (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, serverCommand: (connection, session, envelope) => sent.Add((connection, session, envelope))));
            _server.AddConnection(1);
            Assert.That(_server.ReceiveHello(1, _manifest.Descriptor, 11).Accepted, Is.True);
            Assert.That(_server.ReceiveReady(1, _session.SessionId).Accepted, Is.True);
            _server.AddConnection(2);
            Assert.That(_server.ReceiveHello(2, _manifest.Descriptor, 12).Accepted, Is.True);
            var secondSession = _session.SessionId;
            Assert.That(_server.SendServerCommand(Command(1), _store.StoreGeneration, new[] { 1, 2, 99, 1 }), Is.EqualTo(1));
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].Connection, Is.EqualTo(1));
            Assert.That(sent[0].Envelope.ClientSequence, Is.EqualTo(1));
            Assert.That(_server.ReceiveReady(2, secondSession).Accepted, Is.True);
            Assert.That(sent.Count, Is.EqualTo(1), "Ready must not replay live results skipped before readiness.");
            Assert.That(_server.SendServerCommand(Command(2), _store.StoreGeneration, new[] { 2 }), Is.EqualTo(1));
            Assert.That(sent[1].Connection, Is.EqualTo(2));
            Assert.That(sent[1].Envelope.ClientSequence, Is.EqualTo(1));
            Assert.That(sent[1].Session, Is.EqualTo(secondSession));
            Assert.That(preparingSends, Is.Not.Empty);
            Assert.That(preparingSends, Is.All.Zero, "Reentrant live sends must wait until initial baseline publication has finished.");
        }

        [Test]
        public void SkippedLiveCommandsBeforeReplicaReadyDoNotBlockTheNextReadyDelivery()
        {
            ConfigureTypedCatalogs();
            _client = new RuntimeProtocolClientCoordinator(TypedContext(false), new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }), 2);
            using var registration = _serverCommands.Register<RuntimeInputProtocolTestCommand>((command, _) => command.Executor = () => _executed += command.Value);
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            var skipped = _typedCommands.Encode(Command(10), _store.StoreGeneration, 1, StoreRealm.Server);
            Assert.That(_client.ReceiveServerCommand(8, skipped), Is.False);
            Assert.That(_client.ReceiveServerCommand(7, skipped), Is.False);
            PublishTypedClientBaseline();
            var next = _typedCommands.Encode(Command(3), _store.StoreGeneration, 2, StoreRealm.Server);
            Assert.That(_client.ReceiveServerCommand(7, next), Is.True);
            Assert.That(_executed, Is.EqualTo(3));
            Assert.That(_client.ReceiveServerCommand(7, skipped), Is.False, "Skipped live commands never replay after readiness.");
        }

        [Test]
        public void ClientServerCommandDeliveryFencesSessionGenerationSequenceAndRetiredRegistration()
        {
            ConfigureTypedCatalogs();
            _client = new RuntimeProtocolClientCoordinator(TypedContext(false), new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }), 2);
            MakeTypedClientReady();
            using var registration = _serverCommands.Register<RuntimeInputProtocolTestCommand>((command, _) => command.Executor = () => _executed += command.Value);
            var envelope = _typedCommands.Encode(Command(3), _store.StoreGeneration, 1, StoreRealm.Server);
            Assert.That(_client.ReceiveServerCommand(8, envelope), Is.False);
            Assert.That(_client.ReceiveServerCommand(7, envelope), Is.True);
            Assert.That(_client.ReceiveServerCommand(7, envelope), Is.False);
            var wrongGeneration = envelope;
            wrongGeneration.ClientSequence = 2;
            wrongGeneration.ExpectedStoreGeneration++;
            Assert.That(_client.ReceiveServerCommand(7, wrongGeneration), Is.False);
            registration.Dispose();
            envelope.ClientSequence = 3;
            Assert.That(_client.ReceiveServerCommand(7, envelope), Is.False);
            using var replacement = _serverCommands.Register<RuntimeInputProtocolTestCommand>((command, _) => command.Executor = () => _executed += command.Value);
            envelope.ClientSequence = 4;
            Assert.That(_client.ReceiveServerCommand(7, envelope), Is.True);
            Assert.That(_executed, Is.EqualTo(6));
        }

        [Test]
        public void OrdinaryServerDispatchRejectsOldSessionWithoutConsumingCurrentSequence()
        {
            ConfigureTypedCatalogs();
            using var registration = _typedCommands.Register<RuntimeInputProtocolTestCommand>((_, _) => RuntimeCommandRejectCode.None, (command, _) => command.Executor = () => _executed += command.Value, 64, new RuntimeCommandRatePolicy(100, 100));
            var receipts = new List<(ulong Session, RuntimeCommandResult Result)>();
            _server = new RuntimeProtocolServerCoordinator(TypedContext(true), new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => Assert.Fail("Wire receipts must carry their session."), (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, sessionCommandResult: (_, session, result) => receipts.Add((session, result))));
            _server.AddConnection(1);
            Assert.That(_server.ReceiveHello(1, _manifest.Descriptor, 11).Accepted, Is.True);
            Assert.That(_server.ReceiveReady(1, _session.SessionId).Accepted, Is.True);
            var envelope = _typedCommands.Encode(Command(3), _store.StoreGeneration, 1, StoreRealm.Server);
            Assert.That(_server.ReceiveCommand(1, _session.SessionId + 1, envelope, 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.SessionNotReady));
            Assert.That(_executed, Is.Zero);
            Assert.That(_server.ReceiveCommand(1, _session.SessionId, envelope, 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(3));
            Assert.That(receipts.Count, Is.EqualTo(2));
            Assert.That(receipts[1].Session, Is.EqualTo(_session.SessionId));

            Assert.That(_server.ReceiveCommand(1, _session.SessionId, envelope, 0).Accepted, Is.True);
            Assert.That(_executed, Is.EqualTo(3), "The matching retransmission returns the confirmed result without calling Model again.");
            Assert.That(receipts[2], Is.EqualTo(receipts[1]));
            var changed = _typedCommands.Encode(Command(4), _store.StoreGeneration, 1, StoreRealm.Server);
            Assert.That(_server.ReceiveCommand(1, _session.SessionId, changed, 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.InvalidSequence));
            Assert.That(_executed, Is.EqualTo(3));

            for (ulong sequence = 2; sequence <= RuntimeCommandReplayWindow.CAPACITY + 1; sequence++)
            {
                var subsequent = _typedCommands.Encode(Command(0), _store.StoreGeneration, sequence, StoreRealm.Server);
                Assert.That(_server.ReceiveCommand(1, _session.SessionId, subsequent, 0).Accepted, Is.True);
            }
            Assert.That(_server.ReceiveCommand(1, _session.SessionId, envelope, 0).RejectCode, Is.EqualTo(RuntimeCommandRejectCode.InvalidSequence));
            Assert.That(_executed, Is.EqualTo(3));
        }

        [Test]
        public void ReliableOrdinaryAndServerCommandWireCarrySessionIdentity()
        {
            var value = new RuntimeCommandEnvelope { ClientSequence = 3, CommandTypeId = 1, ExpectedStoreGeneration = _store.StoreGeneration, Payload = new byte[] { 1, 2 } };
            using var writer = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtCommandEnvelope { SessionId = 31, Value = value }, writer);
            var reader = new RuntimeWireReader(writer.ToArraySegment());
            Assert.That(RuntimeWireCodec.UnpackId(reader, out _), Is.True);
            Assert.That(reader.Read<RtCommandEnvelope>().SessionId, Is.EqualTo(31));
            using var serverWriter = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtServerCommandEnvelope { SessionId = 32, Value = value }, serverWriter);
            var serverReader = new RuntimeWireReader(serverWriter.ToArraySegment());
            Assert.That(RuntimeWireCodec.UnpackId(serverReader, out _), Is.True);
            var restored = serverReader.Read<RtServerCommandEnvelope>();
            Assert.That(restored.SessionId, Is.EqualTo(32));
            Assert.That(restored.Value.Payload, Is.EqualTo(value.Payload));
            using var resultWriter = new RuntimeWireWriter();
            RuntimeWireCodec.Pack(new RtCommandResult { SessionId = 33, ClientSequence = 3, RejectCode = RuntimeCommandRejectCode.ValidationFailed }, resultWriter);
            var resultReader = new RuntimeWireReader(resultWriter.ToArraySegment());
            Assert.That(RuntimeWireCodec.UnpackId(resultReader, out _), Is.True);
            Assert.That(resultReader.Read<RtCommandResult>().SessionId, Is.EqualTo(33));
        }

        [Test]
        public void ServerCommandTransportBudgetRejectsBeforeAnyRecipientSequenceIsConsumed()
        {
            ConfigureTypedCatalogs();
            var sent = new List<RuntimeCommandEnvelope>();
            var maxPackedBytes = 1;
            _server = new RuntimeProtocolServerCoordinator(TypedContext(true), new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, serverCommand: (_, _, envelope) => sent.Add(envelope), serverCommandFitsTransport: (ulong session, in RuntimeCommandEnvelope envelope) => RuntimeServerCommandTransportBudget.Fits(session, envelope, maxPackedBytes)));
            _server.AddConnection(1);
            Assert.That(_server.ReceiveHello(1, _manifest.Descriptor, 11).Accepted, Is.True);
            Assert.That(_server.ReceiveReady(1, _session.SessionId).Accepted, Is.True);
            Assert.That(_server.SendServerCommand(Command(1), _store.StoreGeneration, new[] { 1 }), Is.Zero);
            Assert.That(sent, Is.Empty);
            maxPackedBytes = 4096;
            Assert.That(_server.SendServerCommand(Command(2), _store.StoreGeneration, new[] { 1 }), Is.EqualTo(1));
            Assert.That(sent[0].ClientSequence, Is.EqualTo(1), "A rejected packet must not leave an undeliverable sequence gap.");
            var oversized = sent[0];
            oversized.Payload = new byte[RuntimeProtocol.MAX_SERVER_COMMAND_BYTES];
            Assert.That(RuntimeServerCommandTransportBudget.Fits(_session.SessionId, oversized, RuntimeProtocol.MAX_SERVER_COMMAND_BYTES), Is.False, "The packed message header counts against the reliable transport budget.");
        }

        [Test]
        public void ReentrantServerPublicationIsNotAdmittedAndCannotReorderFanout()
        {
            ConfigureTypedCatalogs();
            var sent = new List<(int Connection, RuntimeCommandEnvelope Envelope)>();
            var nested = -1;
            var attempted = false;
            _server = new RuntimeProtocolServerCoordinator(TypedContext(true), new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, serverCommand: (connection, _, envelope) =>
            {
                sent.Add((connection, envelope));
                if (attempted)
                    return;
                attempted = true;
                nested = _server.SendServerCommand(Command(99), _store.StoreGeneration, new[] { 1, 2 });
            }));
            foreach (var id in new[] { 1, 2 })
            {
                _server.AddConnection(id);
                Assert.That(_server.ReceiveHello(id, _manifest.Descriptor, (ulong)id + 10).Accepted, Is.True);
                Assert.That(_server.ReceiveReady(id, _session.SessionId).Accepted, Is.True);
            }
            Assert.That(_server.SendServerCommand(Command(1), _store.StoreGeneration, new[] { 1, 2 }), Is.EqualTo(2));
            Assert.That(nested, Is.Zero);
            Assert.That(sent.Count, Is.EqualTo(2));
            Assert.That(sent[0].Envelope.ClientSequence, Is.EqualTo(1));
            Assert.That(sent[1].Envelope.ClientSequence, Is.EqualTo(1));
            Assert.That(_server.SendServerCommand(Command(2), _store.StoreGeneration, new[] { 1, 2 }), Is.EqualTo(2));
            Assert.That(sent[2].Envelope.ClientSequence, Is.EqualTo(2));
            Assert.That(sent[3].Envelope.ClientSequence, Is.EqualTo(2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OutboundAdmissionRejectsReentrantEncodingAcrossTypedAndLegacyEntryPoints(bool typedOuter)
        {
            var codec = new RuntimeReentrantCommandProtocolTestCodec();
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(codec, 1, new string('a', 64));
            _schema.Seal();
            ConfigureTypedCatalogs();
            var bus = new RuntimeCommandsBus();
            var sent = new List<RuntimeCommandEnvelope>();
            var authority = new RuntimeExecutionState(RuntimeExecutionPhase.ClientReplicaReady, RuntimeExecutionRole.ClientReplica, StoreRealm.Client, StoreRealm.Client, false, true);
            var attempted = false;
            var nested = ulong.MaxValue;
            var encoderCalls = 0;
            void Reenter()
            {
                if (attempted)
                    return;
                attempted = true;
                nested = _client.SendCommand(Command(99), _store.StoreGeneration);
                Assert.Throws<InvalidOperationException>(() => bus.Dispatch(Command(98), authority));
            }
            RuntimeCommandEnvelopeEncoder encoder = (GameRuntimeCommand command, in RuntimeExecutionState _, ulong sequence, out RuntimeCommandEnvelope envelope) =>
            {
                encoderCalls++;
                if (!typedOuter)
                    Reenter();
                envelope = _clientCommands.Encode(command, _store.StoreGeneration, sequence, StoreRealm.Client);
                return true;
            };
            if (typedOuter)
                codec.BeforeWrite = Reenter;
            var context = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, commandsBus: bus, commandEncoder: encoder, commandSchema: _schema, serverCommands: _serverCommands, serverCommandSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(context, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, sent.Add), 2);
            MakeTypedClientReady();
            if (typedOuter)
                Assert.That(_client.SendCommand(Command(1), _store.StoreGeneration), Is.EqualTo(1));
            else
                bus.Dispatch(Command(1), authority);
            Assert.That(nested, Is.Zero);
            Assert.That(sent.Count, Is.EqualTo(1));
            Assert.That(sent[0].ClientSequence, Is.EqualTo(1));
            Assert.That(encoderCalls, Is.EqualTo(typedOuter ? 0 : 1), "Nested admission must fail before invoking the feature encoder.");
            codec.BeforeWrite = null;
            Assert.That(_client.SendCommand(Command(2), _store.StoreGeneration), Is.EqualTo(2));
            Assert.That(sent[1].ClientSequence, Is.EqualTo(2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OrdinaryTransportBudgetRejectionDoesNotConsumeSequenceOrCreatePending(bool typedOuter)
        {
            ConfigureTypedCatalogs();
            var bus = new RuntimeCommandsBus();
            var maxPackedBytes = 1;
            var sent = new List<RuntimeCommandEnvelope>();
            RuntimeCommandEnvelopeEncoder encoder = (GameRuntimeCommand command, in RuntimeExecutionState _, ulong sequence, out RuntimeCommandEnvelope envelope) =>
            {
                envelope = _clientCommands.Encode(command, _store.StoreGeneration, sequence, StoreRealm.Client);
                return true;
            };
            var context = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, commandsBus: bus, commandEncoder: encoder, commandSchema: _schema, serverCommands: _serverCommands, serverCommandSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(context, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, sent.Add, commandFitsTransport: (ulong session, in RuntimeCommandEnvelope envelope) => RuntimeCommandTransportBudget.Fits(session, envelope, maxPackedBytes)), 2);
            MakeTypedClientReady();
            var authority = new RuntimeExecutionState(RuntimeExecutionPhase.ClientReplicaReady, RuntimeExecutionRole.ClientReplica, StoreRealm.Client, StoreRealm.Client, false, true);
            if (typedOuter)
                Assert.That(_client.SendCommand(Command(1), _store.StoreGeneration), Is.Zero);
            else
                Assert.Throws<InvalidOperationException>(() => bus.Dispatch(Command(1), authority));
            Assert.That(sent, Is.Empty);
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(1, RuntimeCommandRejectCode.None)), Is.False);
            maxPackedBytes = 4096;
            Assert.That(_client.SendCommand(Command(2), _store.StoreGeneration), Is.EqualTo(1));
            Assert.That(sent[0].ClientSequence, Is.EqualTo(1));
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(1, RuntimeCommandRejectCode.None)), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SynchronousResultSubscriberMaySendTheNextCommandAfterAdmissionCommits(bool typedOuter)
        {
            ConfigureTypedCatalogs();
            var bus = new RuntimeCommandsBus();
            var sent = new List<RuntimeCommandEnvelope>();
            var chained = 0UL;
            RuntimeCommandEnvelopeEncoder encoder = (GameRuntimeCommand command, in RuntimeExecutionState _, ulong sequence, out RuntimeCommandEnvelope envelope) =>
            {
                envelope = _clientCommands.Encode(command, _store.StoreGeneration, sequence, StoreRealm.Client);
                return true;
            };
            var context = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, commandsBus: bus, commandEncoder: encoder, commandSchema: _schema, serverCommands: _serverCommands, serverCommandSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(context, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, envelope =>
            {
                sent.Add(envelope);
                if (envelope.ClientSequence == 1)
                    Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(1, RuntimeCommandRejectCode.None)), Is.True);
            }), 2);
            _client.CommandResultReceived += result =>
            {
                if (result.ClientSequence == 1)
                    chained = _client.SendCommand(Command(2), _store.StoreGeneration);
            };
            MakeTypedClientReady();
            if (typedOuter)
                Assert.That(_client.SendCommand(Command(1), _store.StoreGeneration), Is.EqualTo(1));
            else
            {
                var authority = new RuntimeExecutionState(RuntimeExecutionPhase.ClientReplicaReady, RuntimeExecutionRole.ClientReplica, StoreRealm.Client, StoreRealm.Client, false, true);
                bus.Dispatch(Command(1), authority);
            }
            Assert.That(chained, Is.EqualTo(2));
            Assert.That(sent.Count, Is.EqualTo(2));
            Assert.That(sent[0].ClientSequence, Is.EqualTo(1));
            Assert.That(sent[1].ClientSequence, Is.EqualTo(2));
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(2, RuntimeCommandRejectCode.None)), Is.True);
            Assert.That(_client.ReceiveCommandResult(7, new RuntimeCommandResult(1, RuntimeCommandRejectCode.None)), Is.False);
        }

        [Test]
        public void TickSessionRequiresInstalledCapabilitiesAndAuthoritativeCoordinator()
        {
            ConfigureTickCatalog(out _);
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema));
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolServerCoordinator(TickContext(true), new RuntimeProtocolServerOutput((_, _) => { }, (_, _, _) => { }, (_, _) => { }, (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => 1024)));
            Assert.Throws<InvalidOperationException>(() => new RuntimeProtocolClientCoordinator(TickContext(false), new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }), 2));
        }

        [Test]
        public void TickSessionRoutesAuthenticatedActorInputAndSeparatesCustodyFromFinalReceipt()
        {
            ConfigureTickCatalog(out var actor);
            var packets = new List<RuntimeTickInputPacket>();
            CreateTickSession(packets, true);
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, actor, 1);
            var receipts = new List<RuntimeTickInputReceiptEnvelope>();
            RuntimeTickInputCompletion pending = null;
            using var registration = _tickInputs.Register<RuntimeInputProtocolTestCommand>(binding, 1, (command, context, completion) =>
            {
                Assert.That(context.SenderConnectionId, Is.EqualTo(1));
                Assert.That(context.Assignment.ServerTick, Is.EqualTo(106));
                command.Executor = () => _executed++;
                pending = completion;
            }, (in RuntimeInputProtocolTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None, unit => new RuntimeTickInputServerAssignment(unit.Unit, 4, 1, 1, 106), TickServerPolicy(), new RuntimeCommandRatePolicy(100, 100), () => true);
            _client.TickInputReceiptReceived += receipts.Add;
            using var box = _client.CreateTickInputOutbox<RuntimeInputProtocolTestCommand>(binding, TickOutboxLimits());
            Assert.That(box, Is.Not.Null);
            Assert.That(box.Submit(Command(17), 100, 0, new uint[] { 1 }).Accepted, Is.True);
            Assert.That(_client.SendTickInputs(0), Is.EqualTo(1));
            Assert.That(_server.ReceiveTickInput(99, packets[0], 0), Is.False);
            Assert.That(_executed, Is.Zero);
            Assert.That(_server.ReceiveTickInput(1, packets[0], 0), Is.True);
            Assert.That(_executed, Is.EqualTo(1));
            Assert.That(_client.SendTickInputs(0.1), Is.Zero, "Custody stops retransmission without completing the unit.");
            Assert.That(receipts, Is.Empty);
            pending.Processed(_store);
            _tickInputs.FlushCompletions();
            Assert.That(receipts.Count, Is.EqualTo(1));
            Assert.That(receipts[0].Receipt.Accepted, Is.True);
            Assert.That(box.RetainedUnitCount, Is.EqualTo(1), "A receipt cannot release physical prediction history.");
            _server.ReceiveTickInput(1, packets[0], 0.2);
            Assert.That(_executed, Is.EqualTo(1));
            Assert.That(receipts.Count, Is.EqualTo(1));
        }

        [Test]
        public void TickBindingAndDelayedCompletionCannotCrossConnectionReplacement()
        {
            ConfigureTickCatalog(out var actor);
            var packets = new List<RuntimeTickInputPacket>();
            CreateTickSession(packets, true);
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, actor, 1);
            RuntimeTickInputCompletion pending = null;
            using var registration = _tickInputs.Register<RuntimeInputProtocolTestCommand>(binding, 1, (_, _, completion) => pending = completion, (in RuntimeInputProtocolTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None, unit => new RuntimeTickInputServerAssignment(unit.Unit, 4, 1, 1, 106), TickServerPolicy(), new RuntimeCommandRatePolicy(100, 100), () => true);
            using var box = _client.CreateTickInputOutbox<RuntimeInputProtocolTestCommand>(binding, TickOutboxLimits());
            Assert.That(box.Submit(Command(1), 100, 0, new uint[] { 1 }).Accepted, Is.True);
            _client.SendTickInputs(0);
            _server.ReceiveTickInput(1, packets.Single(), 0);
            Assert.That(pending, Is.Not.Null);
            _server.RemoveConnection(1);
            _server.AddConnection(1);
            pending.Processed(_store);
            _tickInputs.FlushCompletions();
            Assert.That(pending.IsCurrent, Is.False);
            Assert.That(_server.ReceiveTickInput(1, packets.Single(), 1), Is.False);
            Assert.That(_client.ReceiveReject(RuntimeProtocolRejectCode.SessionNotReady, "Connection replaced").Accepted, Is.False);
            Assert.That(box.IsRetired, Is.True);
            Assert.That(box.RetainedBytes, Is.Zero);
        }

        [Test]
        public void OptionalTickCapabilityCannotBeUsedWhenPeerDidNotNegotiateIt()
        {
            ConfigureTickCatalog(out var actor);
            CreateTickSession(new List<RuntimeTickInputPacket>(), false);
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, actor, 1);
            Assert.That(_client.CreateTickInputOutbox<RuntimeInputProtocolTestCommand>(binding, TickOutboxLimits()), Is.Null);
            var unit = new RuntimeTickInputUnitDescriptor(new RuntimeTickInputUnitIdentity(binding, 1), new RuntimeTickInputOriginIdentity(binding, 1), 1, 100);
            var bytes = _schema.Encode(Command(1), new RuntimeCommandSchemaTestContext(), out var type);
            var packet = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(binding, 1), type, 1, 0, new[] { new RuntimeTickInputOriginBundle(unit.Origin, 100, bytes, new[] { new RuntimeTickInputWireUnit(unit, 0) }) });
            Assert.That(_server.ReceiveTickInput(1, packet, 0), Is.False);
        }

        [Test]
        public void LocalTickProducerCloseRetiresServerCompletionWithoutWaitingForAnInactivityTimeout()
        {
            ConfigureTickCatalog(out var actor);
            var packets = new List<RuntimeTickInputPacket>();
            CreateTickSession(packets, true);
            var binding = new RuntimeTickInputBindingIdentity(7, 1, 1, 1, actor, 1);
            RuntimeTickInputCompletion pending = null;
            using var registration = _tickInputs.Register<RuntimeInputProtocolTestCommand>(binding, 1, (_, _, completion) => { _executed++; pending = completion; }, (in RuntimeInputProtocolTestCommand command, in RuntimeCommandAuthority authority) => RuntimeCommandRejectCode.None, unit => new RuntimeTickInputServerAssignment(unit.Unit, 4, 1, 1, 106), TickServerPolicy(), new RuntimeCommandRatePolicy(100, 100), () => true);
            using var box = _client.CreateTickInputOutbox<RuntimeInputProtocolTestCommand>(binding, TickOutboxLimits());
            Assert.That(box.Submit(Command(1), 100, 0, new uint[] { 1 }).Accepted, Is.True);
            _client.SendTickInputs(0);
            _server.ReceiveTickInput(1, packets.Single(), 0);
            Assert.That(pending.IsCurrent, Is.True);
            Assert.That(_server.ReceiveTickInputRetired(99, binding, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.False);
            Assert.That(registration.IsActive, Is.True);
            box.Dispose();
            Assert.That(registration.IsActive, Is.False);
            Assert.That(pending.IsCurrent, Is.False);
            pending.Processed(_store);
            _tickInputs.FlushCompletions();
            _server.ReceiveTickInput(1, packets.Single(), 1);
            Assert.That(_executed, Is.EqualTo(1));
            Assert.That(_server.ReceiveTickInputRetired(1, binding, RuntimeTickInputBindingRetirementReason.OwnerRetired), Is.False);
        }

        private static RuntimeTickInputOutboxLimits TickOutboxLimits() => new(64, 32, 128 * 1024, 8, 1200, 5);
        private static RuntimeTickInputServerPolicy TickServerPolicy() => new(64, 32, 128 * 1024, 128, 5);

        private void ConfigureTickCatalog(out NetObjectRef actor)
        {
            _schema = new RuntimeCommandSchemaRegistry();
            _schema.Register(new RuntimeTickInputProtocolTestCodec(), 1, new string('a', 64), 4);
            _schema.RegisterConsumption(new RuntimeInputConsumptionSchema(1, 1, new string('a', 64), Array.Empty<RuntimeInputFieldPath>(), new RuntimeInputUnitSchema(1, RuntimeInputConsumptionKind.Continuous, new RuntimeInputFieldPath(0))));
            _schema.Seal();
            _tickInputs = new RuntimeTickInputServerCoordinator(_schema, life: _scope.Life);
            var key = new GameAssetKey("test", "runtime", "tick_actor", "1.0.0");
            _tickAsset = ScriptableObject.CreateInstance<GameAsset>();
            _tickAsset.ResetToDefault(key, Hash128.Compute("tick-actor-asset"));
            var blueprint = _templates.GetOrCreate(new GameAssetReference(key), _tickAsset);
            _assets = new GameAssetLibraryLock();
            _assets.Set(key, new GameAssetLibraryLockEntry(key, _tickAsset.GUID, blueprint.Asset.MaterializedContentHash, _tickAsset));
            _assets.Seal();
            _catalog = RuntimeSessionAssetCatalog.FromLock(_assets);
            var value = _store.Spawn(new GameAssetInstance(Hash128.Compute("tick-actor-instance"), new GameAssetReference(key), null), _assets, _templates);
            _store.FlushToQuiescence();
            actor = new NetObjectRef(new NetStoreRef(_store.Id, _store.StoreGeneration), value.InstanceId);
            var descriptor = _manifest.Descriptor;
            descriptor.AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(_catalog.ManifestEntries);
            descriptor.InputCatalogHash = _schema.CatalogHash;
            descriptor.InputConsumptionCatalogHash = _schema.ConsumptionCatalogHash;
            descriptor.SupportedFeatures = RuntimeProtocolFeatures.TickInput;
            _manifest = new RuntimeSessionManifestTemplate(descriptor, _catalog.ManifestEntries, _manifest.Stores);
        }

        private RuntimeProtocolContext TickContext(bool authoritative) => authoritative ? new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputSchema: _schema, tickInputs: _tickInputs) : new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, inputSchema: _schema);

        private void CreateTickSession(List<RuntimeTickInputPacket> packets, bool peerSupportsTick)
        {
            _server = new RuntimeProtocolServerCoordinator(TickContext(true), new RuntimeProtocolServerOutput((_, manifest) => _session = manifest, (_, _, _) => { }, (_, chunk) => _client.ReceiveBaselineChunk(chunk, 0), (_, _) => { }, (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, tickInputOwnership: (_, ack) => _client.ReceiveTickInputOwnership(ack), tickInputReceipt: (_, receipt) => _client.ReceiveTickInputReceipt(receipt), tickInputRetired: (_, binding, reason) => _client.RetireTickInput(binding, reason, false)), firstSessionId: 7);
            var expectation = _manifest.Descriptor;
            if (!peerSupportsTick)
                expectation.SupportedFeatures = RuntimeProtocolFeatures.None;
            var clientContext = new RuntimeProtocolContext(new RuntimeSessionClientExpectation(expectation, _manifest.Assets, new[] { _store.Id.ToString() }), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, inputSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(clientContext, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, ack => _server.ReceiveAck(1, ack), _ => { }, _ => { }, tickInput: packets.Add, tickInputFitsTransport: _ => true, tickInputRetired: (binding, reason) => _server.ReceiveTickInputRetired(1, binding, reason)), 2);
            _server.AddConnection(1);
            Assert.That(_server.ReceiveHello(1, expectation, 11).Accepted, Is.True);
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            Assert.That(_server.ReceiveReady(1, 7).Accepted, Is.True);
            Assert.That(_client.IsReplicaReady, Is.True);
        }

        private void ConfigureTypedCatalogs()
        {
            _typedCommands = new RuntimeTypedCommandCoordinator(_schema, life: _scope.Life);
            _clientCommands = new RuntimeTypedCommandCoordinator(_schema, life: _replica.CurrentLife);
            _serverCommands = new RuntimeServerCommandCoordinator(_schema, life: _replica.CurrentLife);
            var descriptor = _manifest.Descriptor;
            descriptor.InputCatalogHash = null;
            descriptor.CommandCatalogHash = _schema.CatalogHash;
            descriptor.ServerCommandCatalogHash = _schema.CatalogHash;
            _manifest = new RuntimeSessionManifestTemplate(descriptor, _catalog.ManifestEntries, new[] { new RuntimeStoreCatalogEntry { StoreId = _store.Id, StoreGeneration = _store.StoreGeneration } });
        }

        private RuntimeProtocolContext TypedContext(bool server)
        {
            return server ? new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, typedCommands: _typedCommands, commandSchema: _schema, serverCommandSchema: _schema) : new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, commandSchema: _schema, serverCommands: _serverCommands, serverCommandSchema: _schema);
        }

        private void MakeTypedClientReady()
        {
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            PublishTypedClientBaseline();
        }

        private void PublishTypedClientBaseline()
        {
            var projection = new RuntimeServerStoreProjection(TypedContext(true));
            var baseline = projection.BuildBaseline(_store, 1, 1, new RuntimeConnectionStoreShadow(), out _);
            var payload = new RuntimeStoreBaselineCodec(_patches).Encode(baseline);
            foreach (var chunk in RuntimeBaselineChunker.Split(7, baseline.Store, 1, 1, baseline.StoreRevision, payload))
            {
                _client.ReceiveBaselineChunk(chunk, 0);
            }
            Assert.That(_client.IsReplicaReady, Is.True);
        }

        private void CreateClient()
        {
            var context = new RuntimeProtocolContext(RuntimeSessionClientExpectation.FromServerTemplate(_manifest), _catalog, _assets, _templates, _patches, _policies, _replica.World, _streams, life: _replica.CurrentLife, inputSchema: _schema);
            _client = new RuntimeProtocolClientCoordinator(context, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }, input: (session, envelope) => _sentInputs.Add((session, envelope))), 2);
        }

        private void MakeClientReady()
        {
            _client.BeginHandshake();
            Assert.That(_client.ReceiveManifest(7, _manifest.Descriptor, _manifest.Assets, _manifest.Stores).Accepted, Is.True);
            var projection = new RuntimeServerStoreProjection(new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputs: _inputs, inputSchema: _schema));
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
            var context = new RuntimeProtocolContext(_manifest, _catalog, _assets, _templates, _patches, _policies, _scope.World, _streams, life: _scope.Life, inputs: _inputs, inputSchema: _schema);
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
