#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Transport;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Tests.Editor.Generated;
using DingoGameObjectsCMS.Tests.Fixtures;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Hash128 = UnityEngine.Hash128;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>A frozen observation of the synthetic two-Store consumer, not a native physics result.</summary>
    public readonly struct RuntimeTemporalK2State : IEquatable<RuntimeTemporalK2State>
    {
        public readonly int Axes, Look, Presses, Releases, Cancels, AimSum, TransitionCount, TraceHash;
        public RuntimeTemporalK2State(RuntimeInputConsumptionAtomTestCommand first, RuntimeInputConsumptionAtomTestCommand second) { Axes = (int)first.Motion.x; Look = (int)first.Motion.y; Presses = first.Grid.x; Releases = first.Grid.y; Cancels = first.Cell.x; AimSum = second.Grid.x; TransitionCount = second.Grid.y; TraceHash = second.Cell.x; }
        public bool Equals(RuntimeTemporalK2State other) => Axes == other.Axes && Look == other.Look && Presses == other.Presses && Releases == other.Releases && Cancels == other.Cancels && AimSum == other.AimSum && TransitionCount == other.TransitionCount && TraceHash == other.TraceHash;
        public override bool Equals(object value) => value is RuntimeTemporalK2State other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Axes, Look, Presses, Releases, Cancels, AimSum, TransitionCount, TraceHash);
        public override string ToString() => $"{Axes},{Look};{Presses},{Releases},{Cancels};{AimSum},{TransitionCount},{TraceHash}";
    }

    public class RuntimeTemporalK2PendingUnit
    {
        public readonly RuntimeInputConsumptionTestCommand Component;
        public readonly RuntimeTickInputExecutionContext Context;
        public readonly RuntimeTickInputCompletion Completion;
        public bool Applied;
        public RuntimeTemporalK2PendingUnit(RuntimeInputConsumptionTestCommand component, RuntimeTickInputExecutionContext context, RuntimeTickInputCompletion completion) { Component = component; Context = context; Completion = completion; }
    }

    public readonly struct RuntimeTemporalK2Transition
    {
        public readonly RuntimeTickInputUnitIdentity Unit;
        public readonly RuntimeInputConsumptionTestTransition Value;
        public readonly ulong AssignedTick;
        public RuntimeTemporalK2Transition(RuntimeTickInputUnitIdentity unit, RuntimeInputConsumptionTestTransition value, ulong assignedTick) { Unit = unit; Value = value; AssignedTick = assignedTick; }
    }

    public class RuntimeTemporalK2Capture
    {
        public readonly RuntimeCoherentSampleManifest Manifest;
        public readonly RuntimeCoherentSampleInputProofSet Proofs;
        public readonly RuntimeTemporalK2State State;
        public RuntimeTemporalK2Capture(RuntimeCoherentSampleManifest manifest, RuntimeCoherentSampleInputProofSet proofs, RuntimeTemporalK2State state) { Manifest = manifest; Proofs = proofs; State = state; }
    }

    /// <summary>Joined K2 technical consumer: real typed execution, journal, K1 capture/replay/publication and woven protocol messages. No native scene, clock driver or gameplay acceptance.</summary>
    public class RuntimeTemporalK2Harness : IDisposable
    {
        public const double STEP_SECONDS = 0.001;
        public const string FIXTURE_VERSION = "k2/joined-synthetic/1";
        private readonly List<IDisposable> _owned = new();
        private readonly RuntimeCommandSchemaRegistry _inputs;
        private readonly RuntimePatchCodecRegistry _codecs;
        private readonly RuntimeCoherentSampleProfile _profile;
        private readonly RuntimeCoherentSampleProfileRegistry _profiles;
        private readonly RuntimeTemporalComponentHandle[] _clientComponents = new RuntimeTemporalComponentHandle[2];
        private readonly RuntimeSessionTestScope _scope;
        private readonly RuntimeSessionContext _replica;
        private readonly GameAsset _asset;
        private readonly GameAssetTemplateCache _templates;
        private readonly IDisposable _registryScope;
        private RuntimeTemporalReadLease _initial;
        private ulong _sampleSequence;
        private bool _disposed;
        private readonly int _packetBudgetBytes;

        public readonly int ConnectionId;
        public readonly RuntimeTemporalFaultTransport Transport;
        public readonly RuntimeTemporalHistoryBudget ServerBudget, ClientBudget;
        public readonly RuntimeStore[] ServerStores = new RuntimeStore[2];
        public readonly RuntimeStore[] ClientStores = new RuntimeStore[2];
        public readonly long[] ActorIds = new long[2];
        public readonly RuntimeCoherentStreamIdentity Stream = new(7, 70, 1, 1);
        public readonly RuntimeProtocolServerCoordinator Server;
        public readonly RuntimeProtocolClientCoordinator Client;
        public readonly RuntimeTickInputServerCoordinator TickServer;
        public readonly RuntimeTickInputServerRegistration Registration;
        public readonly RuntimeTickInputConsumptionJournal Journal;
        public readonly RuntimeTickInputOutbox Outbox;
        public readonly RuntimeTemporalHistory ServerHistory, ClientHistory;
        public readonly RuntimeTemporalState LocalState;
        public readonly RuntimeCoherentSampleCache ServerCache, ClientCache;
        public readonly RuntimeCoherentSampleSender Sender;
        public readonly RuntimeCoherentSampleReceiver Receiver;
        public readonly List<RuntimeTickInputSubmission> Submissions = new();
        public readonly List<RuntimeTemporalK2PendingUnit> Pending = new();
        public readonly List<RuntimeTickInputExecutionContext> Executions = new();
        public readonly List<RuntimeTemporalK2Transition> Transitions = new();
        public readonly List<RuntimeTickInputReceiptEnvelope> Receipts = new();
        public readonly List<RuntimeTickInputReceiptEnvelope> ReceivedReceipts = new();
        public readonly List<RuntimeCoherentDecodedProof> Decoded = new();
        public readonly List<RuntimeCoherentAppliedProof> Applied = new();
        public readonly List<RuntimeCoherentSampleRecoveryRequest> Recoveries = new();
        public readonly List<RuntimeTemporalK2Capture> Captures = new();
        public readonly List<RuntimeCoherentSampleFragment> OfferedFragments = new();
        public readonly List<RuntimeCoherentSampleProofResult> DecodedResults = new();
        public readonly List<RuntimeCoherentSampleProofResult> AppliedResults = new();
        public readonly List<string> Rejections = new();
        public readonly HashSet<ulong> HeldUnits = new();
        public RuntimeTemporalK2PhaseMeasurements Measurements;
        public Func<RuntimeInputConsumptionTestCommand, RuntimeCommandRejectCode> Validator;
        public Func<RuntimeCoherentSampleManifest, RuntimeTemporalHistoryResult> DecodeDependencies;
        public Action<RuntimeTemporalK2PendingUnit> UnitAdmitted;
        public ulong OpenTick = 106;
        public ulong LastCompletedTick { get; private set; }
        public double Now { get; private set; }
        public long Step => Transport.CurrentStep;
        public int CompletedTicks { get; private set; }
        public int Publications { get; private set; }
        public int ReplayCalls { get; private set; }
        public int ReplayedUnits { get; private set; }
        public int CompletionCalls { get; private set; }
        public bool IsDisposed => _disposed;
        public RuntimeTemporalK2Capture LastCapture => Captures.Count == 0 ? null : Captures[Captures.Count - 1];
        public RuntimeCoherentSampleIdentity LastCapturedIdentity => LastCapture?.Manifest.Sample ?? default;
        public RuntimeCoherentSampleInputProofSet LastInputProofs => LastCapture?.Proofs;
        public RuntimeCoherentSampleEncoding LastSampleEncoding => LastCapture?.Manifest.Base.Encoding ?? RuntimeCoherentSampleEncoding.Absolute;
        public string SchemaHash => _codecs.SchemaHash;
        public string InputCatalogHash => _inputs.CatalogHash;
        public string ConsumptionCatalogHash => _inputs.ConsumptionCatalogHash;

        public RuntimeTemporalK2Harness(int connectionId = 1, Func<RuntimeTemporalFaultOfferInfo, RuntimeTemporalFaultDecision> schedule = null, int clientCacheCapacity = 4, int inputUnitsPerPacket = 64, int packetBudgetBytes = 1200)
        {
            ConnectionId = connectionId;
            _packetBudgetBytes = packetBudgetBytes;
            Transport = new RuntimeTemporalFaultTransport(schedule, packetBudgetBytes: packetBudgetBytes);
            ServerBudget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 512);
            ClientBudget = new RuntimeTemporalHistoryBudget(64 * 1024 * 1024, 512);
            try
            {
                _registryScope = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry> { RuntimeComponentTypeRegistry.CreateEntry(1, typeof(RuntimeInputConsumptionAtomTestCommand)) }, ReservedIds = new List<int>() });
                _scope = new RuntimeSessionTestScope(RuntimeExecutionRole.ServerAuthoritative, label: nameof(RuntimeTemporalK2Harness), preserveInstalledRuntimeTypes: true);
                _replica = _scope.AddPeer(RuntimeExecutionRole.ClientReplica, "K2 replica");
                _codecs = new RuntimePatchCodecRegistry(RuntimeInputConsumptionAtomFixtureGenerated.CATALOG_HASH);
                _codecs.Register(new RuntimeInputConsumptionAtomFixtureGenerated_CommandCodec_1());
                _inputs = RuntimeInputConsumptionFixtureGenerated.CreateRegistry();
                TickServer = Own(new RuntimeTickInputServerCoordinator(_inputs, life: _scope.Life));
                _templates = new GameAssetTemplateCache(_codecs, RuntimeTemplatePatchCodecContext.Instance);
                var key = new GameAssetKey("test", "runtime", "k2_synthetic", "1.0.0");
                _asset = ScriptableObject.CreateInstance<GameAsset>();
                _asset.ResetToDefault(key, Hash128.Compute("k2-synthetic-asset"));
                var blueprint = _templates.GetOrCreate(new GameAssetReference(key), _asset);
                var assets = new GameAssetLibraryLock();
                assets.Set(key, new GameAssetLibraryLockEntry(key, _asset.GUID, blueprint.Asset.MaterializedContentHash, _asset));
                assets.Seal();
                var catalog = RuntimeSessionAssetCatalog.FromLock(assets);
                for (var i = 0; i < 2; i++)
                {
                    ServerStores[i] = _scope.Session.Stores.GetOrAddRuntimeStore(new FixedString32Bytes($"k2-synthetic-{i}"));
                    ActorIds[i] = ServerStores[i].Spawn(new GameAssetInstance(Hash128.Compute($"k2-synthetic-{i}"), new GameAssetReference(key), null), assets, _templates).InstanceId;
                    SetInitialValue(ServerStores[i], ActorIds[i]);
                }
                var policies = new RuntimeReplicationPolicyRegistry();
                policies.Register(1, RuntimeReplicationPolicy.Never);
                policies.Seal(new uint[] { 1 });
                var streams = RuntimeStateStreamProfileRegistry.CreateEmptySealed();
                _profile = new RuntimeCoherentSampleProfile("test/k2-synthetic", 1, _codecs.SchemaHash, "canonical", 1, new string('b', 64), 1);
                _profiles = new RuntimeCoherentSampleProfileRegistry();
                _profiles.Register(_profile);
                _profiles.Seal();
                var descriptor = new RuntimeSessionDescriptor { ContentTypeCatalogHash = RuntimeSessionDescriptorTestData.ContentTypeCatalogHash, ProtocolVersion = RuntimeProtocol.VERSION, BuildId = FIXTURE_VERSION, RuntimeSchemaHash = _codecs.SchemaHash, AssetCatalogHash = RuntimeSessionCatalogHasher.CalculateAssets(catalog.ManifestEntries), StateStreamCatalogHash = streams.CatalogHash, InputCatalogHash = _inputs.CatalogHash, InputConsumptionCatalogHash = _inputs.ConsumptionCatalogHash, CoherentSampleCatalogHash = _profiles.CatalogHash, SupportedFeatures = RuntimeProtocolFeatures.TickInput | RuntimeProtocolFeatures.CoherentSamples };
                var manifest = new RuntimeSessionManifestTemplate(descriptor, catalog.ManifestEntries, ServerStores.Select(store => new RuntimeStoreCatalogEntry { StoreId = store.Id, StoreGeneration = store.StoreGeneration }).ToArray());
                var serverContext = new RuntimeProtocolContext(manifest, catalog, assets, _templates, _codecs, policies, _scope.World, streams, inputSchema: _inputs, coherentSampleProfiles: _profiles, tickInputs: TickServer, life: _scope.Life);
                RuntimeSessionManifestSnapshot offeredManifest = null;
                Server = Own(new RuntimeProtocolServerCoordinator(serverContext, new RuntimeProtocolServerOutput((_, value) => offeredManifest = value, (_, code, detail) => Rejections.Add($"server:{code}:{detail}"), (_, value) => Client.ReceiveBaselineChunk(value, Now), (_, value) => Client.ReceiveDelta(value, Now), (_, _) => { }, (in RuntimeReliableDeltaTransportEnvelope _) => true, (in RuntimeBaselineChunk _) => RuntimeProtocol.BASELINE_CHUNK_BYTES, tickInputOwnership: (_, value) => OfferToClient(RuntimeTransportDelivery.Unreliable, new RtTickInputOwnership { Value = value }), tickInputReceipt: (_, value) => { Receipts.Add(value); OfferToClient(RuntimeTransportDelivery.ReliableOrdered, new RtTickInputReceipt { Value = value }); }, tickInputRetired: (_, binding, reason) => OfferToClient(RuntimeTransportDelivery.ReliableOrdered, new RtTickInputRetired { Binding = binding, Reason = reason }), coherentSampleFragment: (_, value) => { OfferedFragments.Add(value); OfferToClient(RuntimeTransportDelivery.Unreliable, new RtCoherentSampleFragment { Value = value }); }, coherentSamplePayloadBytes: _ => RuntimeCoherentSampleTransportBudget.GetPayloadBudget(_packetBudgetBytes), coherentSampleRetired: (_, stream, reason) => OfferToClient(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleRetired { Stream = stream, Reason = reason }), coherentSampleRetirement: (_, value) => OfferToClient(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleRetirement { Value = value })), firstSessionId: Stream.SessionId));
                var clientContext = new RuntimeProtocolContext(new RuntimeSessionClientExpectation(descriptor, manifest.Assets, ServerStores.Select(store => store.Id.ToString()).ToArray()), catalog, assets, _templates, _codecs, policies, _replica.World, streams, inputSchema: _inputs, coherentSampleProfiles: _profiles, life: _replica.CurrentLife);
                Client = Own(new RuntimeProtocolClientCoordinator(clientContext, new RuntimeProtocolClientOutput((_, _) => { }, _ => { }, (code, detail) => Rejections.Add($"client:{code}:{detail}"), ack => Server.ReceiveAck(ConnectionId, ack), _ => { }, _ => { }, tickInput: value => OfferToServer(RuntimeTransportDelivery.Unreliable, new RtTickInputPacket { Value = value }), tickInputFitsTransport: value => RuntimeTickInputTransportBudget.Fits(value, _packetBudgetBytes), coherentSampleDecoded: value => { Decoded.Add(value); OfferToServer(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleDecoded { Value = value }); }, coherentSampleApplied: value => { Applied.Add(value); OfferToServer(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleApplied { Value = value }); }, coherentSampleRecovery: value => { Recoveries.Add(value); OfferToServer(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleRecovery { Value = value }); }, coherentSampleRetired: (stream, reason) => OfferToServer(RuntimeTransportDelivery.ReliableOrdered, new RtCoherentSampleRetired { Stream = stream, Reason = reason }), tickInputRetired: (binding, reason) => OfferToServer(RuntimeTransportDelivery.ReliableOrdered, new RtTickInputRetired { Binding = binding, Reason = reason })), 1));
                RegisterRoutes();
                Server.AddConnection(ConnectionId);
                Client.BeginHandshake();
                Require(Server.ReceiveHello(ConnectionId, descriptor, 11).Accepted, "hello");
                Require(offeredManifest != null, "manifest output");
                Require(Client.ReceiveManifest(offeredManifest.SessionId, offeredManifest.Descriptor, offeredManifest.Assets, offeredManifest.Stores).Accepted, "manifest admission");
                Require(Server.ReceiveReady(ConnectionId, offeredManifest.SessionId).Accepted, "server ready");
                Require(Client.IsReplicaReady, "initial replica baselines");
                for (var i = 0; i < 2; i++)
                {
                    ClientStores[i] = _replica.Stores.GetRuntimeStore(ServerStores[i].Id, StoreRealm.Client);
                    SetInitialValue(ClientStores[i], ActorIds[i]);
                }
                ServerHistory = Own(new RuntimeTemporalHistory(_codecs, ServerBudget, 32, 8, ServerStores.Select(store => new RuntimeTemporalStoreSelection(store, typeof(RuntimeInputConsumptionAtomTestCommand))).ToArray()));
                ClientHistory = Own(new RuntimeTemporalHistory(_codecs, ClientBudget, 32, 8, ClientStores.Select(store => new RuntimeTemporalStoreSelection(store, typeof(RuntimeInputConsumptionAtomTestCommand))).ToArray()));
                for (var i = 0; i < 2; i++)
                {
                    Success(ServerHistory.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(ServerStores[i], ActorIds[i], out _));
                    Success(ServerHistory.TryOwnObject(ServerStores[i], ActorIds[i], new RuntimeTemporalStructureOwnerProbe(), out _));
                    Success(ClientHistory.TryEnrol<RuntimeInputConsumptionAtomTestCommand>(ClientStores[i], ActorIds[i], out _clientComponents[i]));
                    Success(ClientHistory.TryOwnObject(ClientStores[i], ActorIds[i], new RuntimeTemporalStructureOwnerProbe(), out _));
                }
                Success(ClientHistory.CaptureCompleted(0, out var initialCapture));
                Success(ClientHistory.TryRead(initialCapture, out _initial));
                Own(_initial);
                Success(ClientHistory.TryCreateState(initialCapture, out var localState));
                LocalState = Own(localState);
                var binding = Own(new RuntimeCoherentTemporalBinding(LocalState, _profile, Stream, (frame, handle) => _initial.TryFind(handle, out var definition) ? definition.WithPresence(true, frame.Manifest.Objects.Single(value => value.Store.Equals(new NetStoreRef(handle.StoreId, handle.StoreGeneration)) && value.ObjectId == handle.ObjectId).Incarnation) : null));
                ServerCache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, Stream, ServerBudget, 16, 64));
                ClientCache = Own(new RuntimeCoherentSampleCache(_codecs, _profile, Stream, ClientBudget, clientCacheCapacity, 64));
                Receiver = Own(new RuntimeCoherentSampleReceiver(binding, ClientCache, _profiles, new RuntimeCoherentSampleAssemblyLimits(64, 16, 4 * 1024 * 1024, 1024, 10), new RuntimeCoherentSampleRecoveryLimits(8, 8, 0.25, 10), value => DecodeDependencies?.Invoke(value) ?? RuntimeTemporalHistoryResult.Success));
                var inputBinding = new RuntimeTickInputBindingIdentity(Stream.SessionId, 20, 1, 1, new NetObjectRef(StoreRef(0), ActorIds[0]), 1);
                Registration = Own(TickServer.Register<RuntimeInputConsumptionTestCommand>(inputBinding, ConnectionId, (component, context, completion) => component.Executor = () => Admit(component, context, completion), Validate, unit => new RuntimeTickInputServerAssignment(unit.Unit, 1, 1, 1, OpenTick), new RuntimeTickInputServerPolicy(512, 512, 4 * 1024 * 1024, 1024, 10), new RuntimeCommandRatePolicy(100000, 100000), () => !_disposed));
                Journal = Own(new RuntimeTickInputConsumptionJournal(TickServer, Stream, ServerBudget, new RuntimeTickInputConsumptionJournalLimits(4, 512, 32)));
                Success(Journal.Register(Registration));
                Outbox = Client.CreateTickInputOutbox<RuntimeInputConsumptionTestCommand>(inputBinding, new RuntimeTickInputOutboxLimits(512, 512, 4 * 1024 * 1024, inputUnitsPerPacket, packetBudgetBytes, 10));
                Require(Receiver.RegisterInput(Outbox), "coherent input registration");
                Require(Client.RegisterCoherentSampleReceiver(Receiver), "client sample receiver");
                Sender = Own(new RuntimeCoherentSampleSender(ServerCache, new RuntimeCoherentSampleCodec(_codecs, _profiles, ServerCache), ConnectionId, new RuntimeCoherentSampleSenderLimits(64), new RuntimeCoherentSampleRecoveryLimits(8, 8, 0.25, 10), () => !_disposed));
                Require(Server.RegisterCoherentSampleSender(ConnectionId, Sender), "server sample sender");
                ClientStores[0].DirtyPublishCompleted += OnPublication;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public RuntimeTickInputSubmission Submit(int axes, int look, RuntimeInputConsumptionTestTransition[] transitions = null, bool continuous = true, bool ordered = true, ulong clientTick = 100, int actor = 7)
        {
            var value = new RuntimeInputConsumptionTestCommand { Actor = actor, Motion = new RuntimeInputConsumptionTestMotion { Axes = axes, Look = look }, Transitions = transitions?.ToList() ?? new List<RuntimeInputConsumptionTestTransition>() };
            var groups = _inputs.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.Where(unit => unit.Kind == RuntimeInputConsumptionKind.Continuous ? continuous : ordered).ToArray();
            var submitted = Outbox.Submit(value, clientTick, Now, groups);
            Submissions.Add(submitted);
            return submitted;
        }

        public int SendInputs() => Client.SendTickInputs(Now);
        public int Pump(long step) { Now = Math.Max(Now, step * STEP_SECONDS); return Transport.AdvanceTo(step); }
        public int Drain(int pumps = 8)
        {
            var delivered = 0;
            for (var i = 0; i < pumps; i++)
            {
                delivered += Pump(Step + 1);
            }
            return delivered;
        }
        public bool RequestFreshSample() => Client.RequestCoherentRecovery(Stream, Now);

        public void CompleteTick(ulong tick)
        {
            Require(tick > LastCompletedTick, "monotonic synthetic completed tick");
            foreach (var pending in Pending)
            {
                if (pending.Applied || !pending.Completion.IsPending || pending.Context.Assignment.ServerTick > tick || HeldUnits.Contains(pending.Context.Unit.Unit.Sequence))
                    continue;
                ApplyServer(pending);
                pending.Applied = true;
                pending.Completion.Processed(ServerStores);
            }
            TickServer.FlushCompletions();
            foreach (var store in ServerStores)
            {
                store.FlushToQuiescence();
            }
            LastCompletedTick = tick;
            OpenTick = checked(tick + 1);
            CompletedTicks++;
        }

        public bool RejectUnit(ulong sequence, RuntimeCommandRejectCode code = RuntimeCommandRejectCode.ValidationFailed)
        {
            var pending = Pending.SingleOrDefault(value => value.Context.Unit.Unit.Sequence == sequence && value.Completion.IsPending);
            if (pending == null)
                return false;
            pending.Completion.Reject(code);
            return true;
        }

        public RuntimeCoherentSampleSendResult CaptureAndSend(bool forceAbsolute = false)
        {
            RuntimeCoherentSampleLease baseline = null;
            RuntimeCoherentSampleLease sample = null;
            RuntimeTickInputProofCapture inputCapture = null;
            var captureStamp = Measurements?.Begin();
            try
            {
                if (!forceAbsolute)
                    Sender.TryReadAcknowledgedBase(out baseline);
                var identity = new RuntimeCoherentSampleIdentity(Stream, ++_sampleSequence);
                var boundary = new RuntimeCoherentSampleBoundary(1, 1, 1, LastCompletedTick);
                Success(ServerHistory.CaptureCompleted(LastCompletedTick, out var capture));
                Success(Journal.PrepareCapture(identity, boundary, out inputCapture));
                var sampleBase = baseline == null ? new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Absolute) : new RuntimeCoherentSampleBase(RuntimeCoherentSampleEncoding.Delta, baseline.Frame.Manifest.Sample, baseline.Frame.Manifest.ManifestHash);
                Success(ServerCache.TryCaptureCompleted(ServerHistory, capture, identity, boundary, sampleBase, Array.Empty<RuntimeCoherentDependency>(), inputCapture.Proofs.ProofHash, out sample));
                var proofs = inputCapture.Proofs;
                Success(inputCapture.MarkCaptured(sample));
                Captures.Add(new RuntimeTemporalK2Capture(sample.Frame.Manifest, proofs, ReadServerState()));
                if (captureStamp.HasValue)
                    Measurements.Record("capture", captureStamp.Value);
                captureStamp = null;
                var sendStamp = Measurements?.Begin();
                try { return Server.SendCoherentSample(Sender, sample, proofs); }
                finally
                {
                    if (sendStamp.HasValue)
                        Measurements.Record("encode-send", sendStamp.Value);
                }
            }
            finally
            {
                if (captureStamp.HasValue)
                    Measurements.Record("capture", captureStamp.Value);
                inputCapture?.Dispose();
                sample?.Dispose();
                baseline?.Dispose();
            }
        }

        public RuntimeTemporalHistoryResult Apply(ulong targetTick, bool failCompletion = false, bool failReplay = false)
        {
            var stamp = Measurements?.Begin();
            try { return Receiver.TryApplyLatest(targetTick, (workspace, proofs) => failReplay ? RuntimeTemporalHistoryResult.InstallFailed : Replay(workspace, proofs), () => { CompletionCalls++; return failCompletion ? RuntimeTemporalHistoryResult.InstallFailed : RuntimeTemporalHistoryResult.Success; }); }
            finally
            {
                if (stamp.HasValue)
                    Measurements.Record("apply", stamp.Value);
            }
        }

        public void Advance(double now)
        {
            Require(now >= Now, "monotonic protocol time");
            Now = now;
            Server.MaintainTickInputs(now);
            Server.MaintainCoherentSamples(now);
            Client.MaintainCoherentSamples(now);
        }

        public RuntimeTemporalK2State ReadServerState() => new(Value(ServerStores[0], ActorIds[0]), Value(ServerStores[1], ActorIds[1]));
        public RuntimeTemporalK2State ReadClientState() => new(Value(ClientStores[0], ActorIds[0]), Value(ClientStores[1], ActorIds[1]));

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var failures = new List<Exception>();
            RuntimeSessionCleanup.Run(failures, () => Server?.Dispose());
            RuntimeSessionCleanup.Run(failures, () => Client?.Dispose());
            RuntimeSessionCleanup.Run(failures, () => Transport.ClearQueue());
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                RuntimeSessionCleanup.Run(failures, _owned[i].Dispose);
            }
            _owned.Clear();
            if (ClientStores[0] != null)
                ClientStores[0].DirtyPublishCompleted -= OnPublication;
            RuntimeSessionCleanup.Run(failures, () => _scope?.Dispose());
            RuntimeSessionCleanup.Run(failures, () => _templates?.Clear());
            if (_asset != null)
                RuntimeSessionCleanup.Run(failures, () => Object.DestroyImmediate(_asset));
            RuntimeSessionCleanup.Run(failures, () => _registryScope?.Dispose());
            RuntimeSessionCleanup.ThrowIfFailed(failures);
        }

        private void RegisterRoutes()
        {
            Transport.Register<RtTickInputPacket>(RuntimeTemporalFaultDirection.ClientToServer, message => Server.ReceiveTickInput(ConnectionId, message.Value, Now));
            Transport.Register<RtTickInputOwnership>(RuntimeTemporalFaultDirection.ServerToClient, message => Client.ReceiveTickInputOwnership(message.Value));
            Transport.Register<RtTickInputReceipt>(RuntimeTemporalFaultDirection.ServerToClient, message => { ReceivedReceipts.Add(message.Value); Client.ReceiveTickInputReceipt(message.Value); });
            Transport.Register<RtTickInputRetired>(RuntimeTemporalFaultDirection.ClientToServer, message => Server.ReceiveTickInputRetired(ConnectionId, message.Binding, message.Reason));
            Transport.Register<RtTickInputRetired>(RuntimeTemporalFaultDirection.ServerToClient, message => Client.RetireTickInput(message.Binding, message.Reason, false));
            Transport.Register<RtCoherentSampleFragment>(RuntimeTemporalFaultDirection.ServerToClient, message => ReceiveFragment(message.Value));
            Transport.Register<RtCoherentSampleDecoded>(RuntimeTemporalFaultDirection.ClientToServer, message => DecodedResults.Add(Server.ReceiveCoherentDecoded(ConnectionId, message.Value, Now)));
            Transport.Register<RtCoherentSampleApplied>(RuntimeTemporalFaultDirection.ClientToServer, message => AppliedResults.Add(Server.ReceiveCoherentApplied(ConnectionId, message.Value, Now)));
            Transport.Register<RtCoherentSampleRecovery>(RuntimeTemporalFaultDirection.ClientToServer, message => Server.ReceiveCoherentRecovery(ConnectionId, message.Value, Now));
            Transport.Register<RtCoherentSampleRetirement>(RuntimeTemporalFaultDirection.ServerToClient, message => Client.ReceiveCoherentSampleRetirement(message.Value, Now));
            Transport.Register<RtCoherentSampleRetired>(RuntimeTemporalFaultDirection.ServerToClient, message => Client.ReceiveCoherentSampleRetired(message.Stream, message.Reason));
            Transport.Register<RtCoherentSampleRetired>(RuntimeTemporalFaultDirection.ClientToServer, message => Server.ReceiveCoherentSampleRetired(ConnectionId, message.Stream, message.Reason));
        }

        private void ReceiveFragment(RuntimeCoherentSampleFragment fragment)
        {
            var stamp = Measurements?.Begin();
            try { Client.ReceiveCoherentSampleFragment(fragment, Now); }
            finally
            {
                if (stamp.HasValue)
                    Measurements.Record("decode-confirmed", stamp.Value);
            }
        }

        private void OnPublication(RuntimeStoreDirtyPublish publication) => Publications++;

        private RuntimeCommandRejectCode Validate(in RuntimeInputConsumptionTestCommand value, in RuntimeCommandAuthority _) => Validator?.Invoke(value) ?? (value.Actor < 0 ? RuntimeCommandRejectCode.ValidationFailed : RuntimeCommandRejectCode.None);

        private void Admit(RuntimeInputConsumptionTestCommand component, RuntimeTickInputExecutionContext context, RuntimeTickInputCompletion completion)
        {
            Executions.Add(context);
            var pending = new RuntimeTemporalK2PendingUnit(component, context, completion);
            Pending.Add(pending);
            UnitAdmitted?.Invoke(pending);
        }

        private void ApplyServer(RuntimeTemporalK2PendingUnit pending)
        {
            if (pending.Context.Kind == RuntimeInputConsumptionKind.Continuous)
            {
                var current = Value(ServerStores[0], ActorIds[0]);
                if (current.Motion.x == pending.Component.Motion.Axes && current.Motion.y == pending.Component.Motion.Look)
                    return;
                ServerStores[0].TakeRW(ActorIds[0]).TakeRW<RuntimeInputConsumptionAtomTestCommand>().Motion = new float2(pending.Component.Motion.Axes, pending.Component.Motion.Look);
                return;
            }
            if (pending.Component.Transitions.Count == 0)
                return;
            var first = ServerStores[0].TakeRW(ActorIds[0]).TakeRW<RuntimeInputConsumptionAtomTestCommand>();
            var second = ServerStores[1].TakeRW(ActorIds[1]).TakeRW<RuntimeInputConsumptionAtomTestCommand>();
            foreach (var transition in pending.Component.Transitions)
            {
                ApplyTransition(first, second, transition);
                Transitions.Add(new RuntimeTemporalK2Transition(pending.Context.Unit.Unit, transition, pending.Context.Assignment.ServerTick));
            }
        }

        private RuntimeTemporalHistoryResult Replay(RuntimeTemporalWorkspace workspace, RuntimeCoherentSampleInputProofSet proofs)
        {
            var stamp = Measurements?.Begin();
            try
            {
                ReplayCalls++;
                if (!proofs.TryGet(Outbox.Binding, out var anchor))
                    return RuntimeTemporalHistoryResult.BaselineMismatch;
                foreach (var submitted in Submissions.Where(value => value.Accepted))
                {
                    if (!Outbox.TryReadReplay<RuntimeInputConsumptionTestCommand>(submitted.Origin, RuntimeNetworkPatchCodecContext.ForActiveRealm(_replica, StoreRealm.Client), out var replay, anchor))
                        continue;
                    foreach (var unit in replay.Units)
                    {
                        ReplayedUnits++;
                        var schema = _inputs.GetConsumption(typeof(RuntimeInputConsumptionTestCommand)).Units.Single(value => value.UnitId == unit.GroupId);
                        var result = schema.Kind == RuntimeInputConsumptionKind.Continuous ? workspace.Mutate<RuntimeInputConsumptionAtomTestCommand>(_clientComponents[0], value => value.Motion = new float2(replay.Component.Motion.Axes, replay.Component.Motion.Look)) : ReplayTransitions(workspace, replay.Component.Transitions);
                        if (result != RuntimeTemporalHistoryResult.Success)
                            return result;
                    }
                }
                return RuntimeTemporalHistoryResult.Success;
            }
            finally
            {
                if (stamp.HasValue)
                    Measurements.Record("replay", stamp.Value);
            }
        }

        private RuntimeTemporalHistoryResult ReplayTransitions(RuntimeTemporalWorkspace workspace, List<RuntimeInputConsumptionTestTransition> transitions)
        {
            foreach (var transition in transitions)
            {
                var first = workspace.Mutate<RuntimeInputConsumptionAtomTestCommand>(_clientComponents[0], value => ApplyTransitionFirst(value, transition));
                if (first != RuntimeTemporalHistoryResult.Success)
                    return first;
                var second = workspace.Mutate<RuntimeInputConsumptionAtomTestCommand>(_clientComponents[1], value => ApplyTransitionSecond(value, transition));
                if (second != RuntimeTemporalHistoryResult.Success)
                    return second;
            }
            return RuntimeTemporalHistoryResult.Success;
        }

        private static void ApplyTransition(RuntimeInputConsumptionAtomTestCommand first, RuntimeInputConsumptionAtomTestCommand second, RuntimeInputConsumptionTestTransition transition) { ApplyTransitionFirst(first, transition); ApplyTransitionSecond(second, transition); }
        private static void ApplyTransitionFirst(RuntimeInputConsumptionAtomTestCommand value, RuntimeInputConsumptionTestTransition transition)
        {
            if (transition.Kind == RuntimeInputConsumptionTestTransitionKind.Press)
                value.Grid += new int2(1, 0);
            else if (transition.Kind == RuntimeInputConsumptionTestTransitionKind.Release)
                value.Grid += new int2(0, 1);
            else
                value.Cell += new Vector2Int(1, 0);
        }
        private static void ApplyTransitionSecond(RuntimeInputConsumptionAtomTestCommand value, RuntimeInputConsumptionTestTransition transition) { value.Grid += new int2(transition.Aim, 1); value.Cell = new Vector2Int(unchecked(value.Cell.x * 31 + (int)transition.Kind * 7 + transition.Aim * 3 + (int)transition.OriginalTick), 0); }
        private static RuntimeInputConsumptionAtomTestCommand Value(RuntimeStore store, long actor) => store.TakeRO(actor).TakeRO<RuntimeInputConsumptionAtomTestCommand>();
        private static void SetInitialValue(RuntimeStore store, long actor) { store.TakeRW(actor).AddOrReplaceById(1, new RuntimeInputConsumptionAtomTestCommand()); store.SetDirty(actor, 1); store.FlushToQuiescence(); }
        private NetStoreRef StoreRef(int index) => new(ServerStores[index].Id, ServerStores[index].StoreGeneration);
        private void OfferToClient<T>(RuntimeTransportDelivery channel, T message) where T : struct => Transport.Offer(RuntimeTemporalFaultDirection.ServerToClient, channel, message);
        private void OfferToServer<T>(RuntimeTransportDelivery channel, T message) where T : struct => Transport.Offer(RuntimeTemporalFaultDirection.ClientToServer, channel, message);
        private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
        private static void Require(bool accepted, string operation)
        {
            if (!accepted)
                throw new InvalidOperationException($"K2 synthetic harness could not complete {operation}.");
        }
        private static void Success(RuntimeTemporalHistoryResult result) => Require(result == RuntimeTemporalHistoryResult.Success, result.ToString());
    }
}
#endif
