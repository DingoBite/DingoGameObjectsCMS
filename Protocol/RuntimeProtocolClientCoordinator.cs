using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using Unity.Collections;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public class RuntimeProtocolClientOutput
    {
        public readonly Action<RuntimeSessionDescriptor, ulong> Hello;
        public readonly Action<ulong> Ready;
        public readonly Action<RuntimeProtocolRejectCode, string> Reject;
        public readonly Action<RtStoreAckData> Ack;
        public readonly Action<RtStoreResyncData> Resync;
        public readonly Action<RuntimeCommandEnvelope> Command;
        public readonly Action<RtCommandJournalResyncData> JournalResync;
        public readonly Action<ulong, RuntimeCommandEnvelope> Input;
        public readonly Action<ulong, RuntimeCommandEnvelope> SessionCommand;
        public readonly RuntimeCommandTransportBudgetCheck CommandFitsTransport;
        public readonly Action<RuntimeTickInputPacket> TickInput;
        public readonly Func<RuntimeTickInputPacket, bool> TickInputFitsTransport;
        public readonly Action<RuntimeCoherentDecodedProof> CoherentSampleDecoded;
        public readonly Action<RuntimeCoherentAppliedProof> CoherentSampleApplied;
        public readonly Action<RuntimeCoherentSampleRecoveryRequest> CoherentSampleRecovery;
        public readonly Action<RuntimeCoherentStreamIdentity, RuntimeCoherentSampleRetirementReason> CoherentSampleRetired;
        public readonly Action<RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> TickInputRetired;

        public RuntimeProtocolClientOutput(
            Action<RuntimeSessionDescriptor, ulong> hello,
            Action<ulong> ready,
            Action<RuntimeProtocolRejectCode, string> reject,
            Action<RtStoreAckData> ack,
            Action<RtStoreResyncData> resync,
            Action<RuntimeCommandEnvelope> command,
            Action<RtCommandJournalResyncData> journalResync = null,
            Action<ulong, RuntimeCommandEnvelope> input = null,
            Action<ulong, RuntimeCommandEnvelope> sessionCommand = null,
            RuntimeCommandTransportBudgetCheck commandFitsTransport = null,
            Action<RuntimeTickInputPacket> tickInput = null,
            Func<RuntimeTickInputPacket, bool> tickInputFitsTransport = null,
            Action<RuntimeCoherentDecodedProof> coherentSampleDecoded = null,
            Action<RuntimeCoherentAppliedProof> coherentSampleApplied = null,
            Action<RuntimeCoherentSampleRecoveryRequest> coherentSampleRecovery = null,
            Action<RuntimeCoherentStreamIdentity, RuntimeCoherentSampleRetirementReason> coherentSampleRetired = null,
            Action<RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> tickInputRetired = null)
        {
            Hello = hello ?? throw new ArgumentNullException(nameof(hello));
            Ready = ready ?? throw new ArgumentNullException(nameof(ready));
            Reject = reject ?? throw new ArgumentNullException(nameof(reject));
            Ack = ack ?? throw new ArgumentNullException(nameof(ack));
            Resync = resync ?? throw new ArgumentNullException(nameof(resync));
            Command = command ?? throw new ArgumentNullException(nameof(command));
            JournalResync = journalResync;
            Input = input;
            SessionCommand = sessionCommand;
            CommandFitsTransport = commandFitsTransport;
            TickInput = tickInput;
            TickInputFitsTransport = tickInputFitsTransport;
            CoherentSampleDecoded = coherentSampleDecoded;
            CoherentSampleApplied = coherentSampleApplied;
            CoherentSampleRecovery = coherentSampleRecovery;
            CoherentSampleRetired = coherentSampleRetired;
            TickInputRetired = tickInputRetired;
        }
    }

    public class RuntimeProtocolClientCoordinator : IDisposable
    {
        private const int MAX_INITIAL_PUBLICATION_FAILURES = 3;
        public const int MAX_COHERENT_RECEIVERS_PER_SESSION = 256;

        private readonly RuntimeProtocolContext _context;
        private readonly RuntimeCommandOutboundDispatcher _outboundDispatcher;
        private readonly RuntimeProtocolClientOutput _output;
        private readonly RuntimeSessionClientHandshake _handshake;
        private readonly RuntimeReplicaStagingRealms _stagingRealms;
        private readonly RuntimeReplicaBaselineSpawnFactory _spawnFactory;
        private readonly RuntimeReplicaBaselineStager _stager;
        private readonly RuntimeReplicaBaselineApplier _baselineApplier = new();
        private readonly RuntimeReplicaDeltaTransaction _deltaTransaction;
        private readonly RuntimeStateStreamFrameCodec _stateStreamCodec = new();
        private readonly RuntimeNetworkTelemetry _telemetry;
        private readonly Dictionary<NetStoreRef, InitialStoreState> _initialStores = new();
        private readonly Dictionary<NetStoreRef, RuntimeClientLogicalEnvelopeReceiver> _receivers = new();
        private readonly List<RuntimeCommandJournalBatch> _pendingJournalBatches = new();
        private readonly RuntimeCheckpointChunkAssembler _checkpointAssembler = new();
        private ulong _nextCommandSequence;
        private ulong _lastServerCommandSequence;
        private readonly HashSet<ulong> _pendingCommands = new();
        private ulong _nextInputSequence;
        private ulong _inputCommittedThrough;
        private readonly HashSet<ulong> _pendingInputs = new();
        private readonly Dictionary<RuntimeTickInputBindingIdentity, RuntimeTickInputOutbox> _tickInputOutboxes = new();
        private readonly HashSet<RuntimeTickInputBindingIdentity> _usedTickInputBindings = new();
        private bool _retiringTickInputs;
        private readonly Dictionary<RuntimeCoherentStreamIdentity, RuntimeCoherentClientReceiverRegistration> _coherentReceivers = new();
        private readonly Dictionary<RuntimeTickInputBindingIdentity, RuntimeCoherentSampleReceiver> _coherentInputOwners = new();
        private readonly HashSet<RuntimeCoherentStreamIdentity> _usedCoherentStreams = new();
        private bool _retiringCoherentSamples;
        private RuntimeCheckpointBoundary? _initialCheckpointBoundary;
        private RuntimeRecoveryCheckpoint _initialRecoveryCheckpoint;
        private RuntimeCommandJournalCatchupReceiver _journalReceiver;
        private int _pendingJournalEntryCount;
        private int _pendingJournalPayloadBytes;
        private bool _initialCheckpointBoundaryObserved;
        private double _checkpointWaitStartedAt;
        private bool _baselineGroupPublished;
        private bool _journalCatchupObserved;
        private bool _journalFullBaselineRequested;
        private bool _helloSent;
        private bool _initialPublicationComplete;
        private int _initialPublicationFailureCount;
        private bool _disposed;
        private bool _commandAdmissionInProgress;

        public event Action<RuntimeCommandResult> CommandResultReceived;
        public event Action<RuntimeInputReceipt> InputReceiptReceived;
        public event Action<RuntimeTickInputReceiptEnvelope> TickInputReceiptReceived;
        public event Action<RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> TickInputRetired;
        public event Action<RuntimeStateStreamFrame> StateStreamFrameReceived;
        public event Action<bool> ReplicaReadyChanged;

        private bool IsCurrent => !_disposed && _context.IsCurrent;
        public bool IsReplicaReady => IsCurrent && _initialPublicationComplete;
        public ulong SessionId => _handshake.Manifest?.SessionId ?? 0;
        public RuntimeNetworkTelemetry Telemetry => _telemetry;
        public ulong InputCommittedThrough => _inputCommittedThrough;

        public RuntimeProtocolClientCoordinator(
            RuntimeProtocolContext context,
            RuntimeProtocolClientOutput output,
            ulong clientNonce,
            RuntimeNetworkTelemetry telemetry = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            if (!context.IsCurrent)
                throw new InvalidOperationException("Cannot attach a protocol client to an inactive runtime life.");
            if ((context.ClientExpectation.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.TickInput) != 0 && (output.TickInput == null || output.TickInputFitsTransport == null || output.TickInputRetired == null))
                throw new InvalidOperationException("Tick Input capability requires packet, transport budget and reliable retirement outputs.");
            if ((context.ClientExpectation.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.CoherentSamples) != 0 && (output.CoherentSampleDecoded == null || output.CoherentSampleApplied == null || output.CoherentSampleRecovery == null || output.CoherentSampleRetired == null))
                throw new InvalidOperationException("Coherent Samples capability requires decoded, applied, recovery and retirement outputs.");
            _telemetry = telemetry ?? new RuntimeNetworkTelemetry();
            _handshake = new RuntimeSessionClientHandshake(clientNonce, context.ClientExpectation);
            _stagingRealms = new RuntimeReplicaStagingRealms(context.Session);
            _spawnFactory = new RuntimeReplicaBaselineSpawnFactory(
                context.AssetCatalog,
                context.AssetLock,
                context.TemplateCache,
                context.ReplicationPolicies);
            var baselineCodec = new RuntimeStoreBaselineCodec(context.PatchCodecs);
            _stager = RuntimeReplicaBaselineStager.ForSession(context.Session, baselineCodec, _spawnFactory, _stagingRealms);
            _deltaTransaction = new RuntimeReplicaDeltaTransaction(
                context,
                _stager,
                _spawnFactory,
                _stagingRealms);
            if (context.JournalSubscriptionScope != null)
            {
                if (output.JournalResync == null)
                {
                    throw new InvalidOperationException(
                        "Checkpoint journal transport requires a client journal resync output.");
                }
                if (context.CompleteJournalCatchup == null)
                {
                    throw new InvalidOperationException(
                        "Checkpoint journal transport requires an explicit ECS playback/completion hook.");
                }
            }
            if (context.CommandsBus != null)
            {
                _outboundDispatcher = DispatchOutboundCommand;
                context.CommandsBus.SetOutboundDispatcher(_outboundDispatcher);
            }
            if (!context.Life.TryAddResource(this))
            {
                Dispose();
                throw new InvalidOperationException("Cannot attach a protocol client to an inactive runtime life.");
            }
        }

        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(bool resetWindow = false)
        {
            return _telemetry.Capture(resetWindow);
        }

        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(
            double windowSeconds,
            bool resetWindow = false)
        {
            return _telemetry.Capture(windowSeconds, resetWindow);
        }

        public void BeginHandshake()
        {
            ThrowIfDisposed();
            if (_helloSent)
                throw new InvalidOperationException("Protocol client hello has already been sent.");
            var descriptor = _handshake.BeginHello();
            _helloSent = true;
            Trace(
                $"Handshake begun. nonce={_handshake.ClientNonce}, protocol={descriptor.ProtocolVersion}, "
                + $"build='{descriptor.BuildId}'.");
            _output.Hello(descriptor, _handshake.ClientNonce);
        }

        public RuntimeSessionHandshakeResult ReceiveManifest(
            ulong sessionId,
            in RuntimeSessionDescriptor descriptor,
            IReadOnlyList<RuntimeAssetCatalogEntry> assets,
            IReadOnlyList<RuntimeStoreCatalogEntry> stores)
        {
            ThrowIfDisposed();
            var result = _handshake.ReceiveManifest(sessionId, descriptor, assets, stores);
            if (!result.Accepted)
            {
                Trace(
                    $"Manifest rejected. session={sessionId}, code={result.RejectCode}, "
                    + $"detail='{result.Detail}'.");
                _output.Reject(result.RejectCode, result.Detail);
                return result;
            }

            ClearCoherentSamples(true);
            ClearTickInputs(true);
            var replicaStoreIds = new FixedString32Bytes[_handshake.Manifest.Stores.Count];
            for (var i = 0; i < replicaStoreIds.Length; i++)
            {
                replicaStoreIds[i] = _handshake.Manifest.Stores[i].StoreId;
            }
            try
            {
                _context.Stores.BeginReplicaSession(replicaStoreIds);
            }
            catch (InvalidOperationException exception)
            {
                var failure = _handshake.ReceiveReject(RuntimeProtocolRejectCode.InvalidEnvelope, exception.Message);
                _output.Reject(failure.RejectCode, failure.Detail);
                return failure;
            }

            if (!IsCurrent)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "The runtime life ended while accepting the manifest.");

            Trace(
                $"Manifest accepted. session={sessionId}, assets={assets?.Count ?? 0}, "
                + $"stores={stores?.Count ?? 0}; resetting initial publication state.");

            _initialStores.Clear();
            _pendingInputs.Clear();
            _pendingCommands.Clear();
            _nextCommandSequence = 0;
            _lastServerCommandSequence = 0;
            _nextInputSequence = 0;
            _inputCommittedThrough = 0;
            _pendingJournalBatches.Clear();
            _pendingJournalEntryCount = 0;
            _pendingJournalPayloadBytes = 0;
            _journalReceiver = null;
            _baselineGroupPublished = false;
            _journalCatchupObserved = false;
            _journalFullBaselineRequested = false;
            _initialCheckpointBoundary = null;
            _initialRecoveryCheckpoint = null;
            _initialCheckpointBoundaryObserved = false;
            _checkpointWaitStartedAt = 0;
            _checkpointAssembler.Reset();
            _initialPublicationFailureCount = 0;
            for (var i = 0; i < _handshake.Manifest.Stores.Count; i++)
            {
                var entry = _handshake.Manifest.Stores[i];
                var store = new NetStoreRef(entry.StoreId, entry.StoreGeneration);
                _initialStores.Add(store, new InitialStoreState(store));
            }

            _output.Ready(sessionId);
            Trace($"Initial store catalog prepared. session={sessionId}, stores={_initialStores.Count}; Ready emitted.");
            return result;
        }

        public RuntimeClientReceiveResult ReceiveBaselineChunk(
            in RuntimeBaselineChunk chunk,
            double nowSeconds)
        {
            ThrowIfDisposed();
            if (_baselineGroupPublished
                && _journalFullBaselineRequested)
            {
                RestartInitialCheckpointGroup();
            }
            var authorization = _handshake.AuthorizeStoreAccess(chunk.SessionId, chunk.Store);
            if (!authorization.Accepted)
                return Rejected(authorization.RejectCode);
            _telemetry.RecordReceived(
                RuntimeNetworkStreamKey.Baseline,
                chunk.Payload?.Length ?? 0);

            if (_baselineGroupPublished)
            {
                if (!_receivers.TryGetValue(chunk.Store, out var receiver))
                    return Rejected(RuntimeProtocolRejectCode.InvalidStore);
                var result = receiver.ReceiveBaselineChunk(chunk, nowSeconds);
                ProcessReceiveResult(receiver, result);
                return result;
            }

            if (!_initialStores.TryGetValue(chunk.Store, out var initial))
                return Rejected(RuntimeProtocolRejectCode.InvalidStore);
            if (!AcceptInitialCheckpointBoundary(chunk))
                return RequestInitialCheckpointGroupResync();
            if (initial.ResyncRequested)
            {
                if (chunk.BaselineId < initial.LastBaselineId)
                    return Accepted(RuntimeClientReceiveResultKind.WaitingForBaseline);
                initial.ResetForReplacement();
            }
            initial.LastBaselineId = chunk.BaselineId;
            if (!initial.HasStarted)
            {
                initial.HasStarted = true;
                initial.StartedAt = nowSeconds;
            }

            var chunkResult = initial.Assembler.Accept(chunk, nowSeconds, out var payload);
            switch (chunkResult)
            {
                case RuntimeBaselineChunkResult.Accepted:
                case RuntimeBaselineChunkResult.Duplicate:
                    return Accepted(RuntimeClientReceiveResultKind.Accepted);
                case RuntimeBaselineChunkResult.DuplicateCompleted:
                    return Accepted(RuntimeClientReceiveResultKind.Duplicate);
                case RuntimeBaselineChunkResult.Completed:
                    _telemetry.RecordBaselineSize(payload.Length);
                    initial.Envelope = new RuntimeClientBaselineEnvelope(
                        chunk.SessionId,
                        chunk.Store,
                        chunk.BaselineId,
                        chunk.DeliverySequence,
                        chunk.StoreRevision,
                        payload,
                        TakeCheckpointBoundary(chunk));
                    initial.IsComplete = true;
                    return TryPublishInitialGroup(nowSeconds);
                case RuntimeBaselineChunkResult.TimedOut:
                    RequestInitialResync(initial);
                    return Accepted(RuntimeClientReceiveResultKind.ResyncRequested);
                case RuntimeBaselineChunkResult.Invalid:
                case RuntimeBaselineChunkResult.ConflictingTransfer:
                case RuntimeBaselineChunkResult.Corrupt:
                    RequestInitialResync(initial);
                    return Accepted(RuntimeClientReceiveResultKind.ResyncRequested);
                default:
                    throw new ArgumentOutOfRangeException(nameof(chunkResult), chunkResult, null);
            }
        }

        public RuntimeClientReceiveResult ReceiveDelta(
            RuntimeClientDeltaEnvelope delta,
            double nowSeconds)
        {
            ThrowIfDisposed();
            if (delta == null)
                throw new ArgumentNullException(nameof(delta));
            var authorization = _handshake.AuthorizeStoreAccess(delta.SessionId, delta.Store);
            if (!authorization.Accepted)
                return Rejected(authorization.RejectCode);
            _telemetry.RecordReceived(
                RuntimeNetworkStreamKey.ReliableStore,
                delta.PayloadBytes);

            if (!_baselineGroupPublished)
            {
                if (!_initialStores.TryGetValue(delta.Store, out var initial))
                    return Rejected(RuntimeProtocolRejectCode.InvalidStore);
                if (initial.PendingDeltas.Count + 1 > RuntimeProtocol.MAX_PENDING_ENVELOPES
                    || initial.PendingDeltaBytes + delta.PayloadBytes > RuntimeProtocol.MAX_PENDING_ENVELOPE_BYTES)
                {
                    RequestInitialResync(initial);
                    return Accepted(RuntimeClientReceiveResultKind.ResyncRequested);
                }

                initial.PendingDeltas.Add(delta);
                initial.PendingDeltaBytes += delta.PayloadBytes;
                return Accepted(RuntimeClientReceiveResultKind.Buffered);
            }

            if (!_receivers.TryGetValue(delta.Store, out var receiver))
                return Rejected(RuntimeProtocolRejectCode.InvalidStore);
            var result = receiver.ReceiveDelta(delta, nowSeconds);
            ProcessReceiveResult(receiver, result);
            return result;
        }

        public RuntimeClientReceiveResult ReceiveCheckpointChunk(
            in RuntimeCheckpointChunk chunk,
            double nowSeconds)
        {
            ThrowIfDisposed();
            if (_handshake.Manifest == null
                || chunk.SessionId != _handshake.Manifest.SessionId)
            {
                return Rejected(
                    RuntimeProtocolRejectCode.SessionNotReady);
            }
            if (_context.RestoreCheckpointStage == null)
            {
                return Rejected(
                    RuntimeProtocolRejectCode.InvalidManifest);
            }

            RuntimeCheckpointBoundary chunkBoundary;
            try
            {
                chunkBoundary = TakeCheckpointBoundary(chunk);
            }
            catch (Exception exception) when (
                exception is ArgumentException
                || exception is InvalidOperationException)
            {
                return RequestInitialCheckpointGroupResync();
            }
            if (_initialCheckpointBoundaryObserved
                && !CheckpointBoundariesEqual(
                    _initialCheckpointBoundary,
                    chunkBoundary))
            {
                return RequestInitialCheckpointGroupResync();
            }

            var result = _checkpointAssembler.Accept(
                chunk,
                nowSeconds,
                out var checkpoint);
            switch (result)
            {
                case RuntimeCheckpointChunkResult.Accepted:
                case RuntimeCheckpointChunkResult.Duplicate:
                    return Accepted(
                        RuntimeClientReceiveResultKind.Accepted);
                case RuntimeCheckpointChunkResult.DuplicateCompleted:
                    return Accepted(
                        RuntimeClientReceiveResultKind.Duplicate);
                case RuntimeCheckpointChunkResult.Completed:
                    if (!_initialCheckpointBoundaryObserved)
                    {
                        _initialCheckpointBoundary =
                            checkpoint.Boundary;
                        _initialCheckpointBoundaryObserved = true;
                    }
                    else if (!CheckpointBoundariesEqual(
                                 _initialCheckpointBoundary,
                                 checkpoint.Boundary))
                    {
                        return RequestInitialCheckpointGroupResync();
                    }

                    _initialRecoveryCheckpoint = checkpoint;
                    _checkpointWaitStartedAt = 0;
                    return TryPublishInitialGroup(nowSeconds);
                case RuntimeCheckpointChunkResult.TimedOut:
                case RuntimeCheckpointChunkResult.Invalid:
                case RuntimeCheckpointChunkResult.ConflictingTransfer:
                case RuntimeCheckpointChunkResult.Corrupt:
                    return RequestInitialCheckpointGroupResync();
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(result),
                        result,
                        null);
            }
        }

        public void ReceiveCommandResult(in RuntimeCommandResult result)
        {
            ThrowIfDisposed();
            CommandResultReceived?.Invoke(result);
        }

        public bool ReceiveCommandResult(ulong sessionId, in RuntimeCommandResult result)
        {
            if (!IsCurrent || sessionId == 0 || sessionId != SessionId || !_initialPublicationComplete || !_pendingCommands.Contains(result.ClientSequence) || !RuntimeProtocolEnumValidation.IsDefined(result.RejectCode))
                return false;
            _pendingCommands.Remove(result.ClientSequence);
            CommandResultReceived?.Invoke(result);
            return true;
        }

        public ulong SendCommand(GameRuntimeCommand command, uint expectedGeneration)
        {
            if (_commandAdmissionInProgress)
                return 0;
            _commandAdmissionInProgress = true;
            try
            {
                return SendCommandCore(command, expectedGeneration);
            }
            finally
            {
                _commandAdmissionInProgress = false;
            }
        }

        private ulong SendCommandCore(GameRuntimeCommand command, uint expectedGeneration)
        {
            if (!IsCurrent || !_initialPublicationComplete || _handshake.State != RuntimeSessionHandshakeState.Ready || _context.CommandSchema == null)
                return 0;
            var allowed = false;
            foreach (var store in _handshake.Manifest.Stores)
            {
                if (store.StoreGeneration == expectedGeneration)
                    allowed = true;
            }
            if (!allowed || expectedGeneration == 0)
                return 0;
            if (_nextCommandSequence == ulong.MaxValue)
                throw new InvalidOperationException("Protocol client command sequence is exhausted.");
            var sessionId = SessionId;
            var payload = _context.CommandSchema.Encode(command, _context.NetworkCodec(StoreRealm.Client), out var type);
            if (!IsCurrent || !_initialPublicationComplete || SessionId != sessionId || _handshake.State != RuntimeSessionHandshakeState.Ready)
                return 0;
            var sequence = _nextCommandSequence + 1;
            var envelope = new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = sequence, ExpectedStoreGeneration = expectedGeneration, Payload = payload };
            if (_output.CommandFitsTransport?.Invoke(sessionId, envelope) == false || !IsCurrent || !_initialPublicationComplete || SessionId != sessionId || _handshake.State != RuntimeSessionHandshakeState.Ready)
                return 0;
            _nextCommandSequence = sequence;
            _pendingCommands.Add(sequence);
            _commandAdmissionInProgress = false;
            if (_output.SessionCommand != null)
                _output.SessionCommand(sessionId, envelope);
            else
                _output.Command(envelope);
            return sequence;
        }

        public bool ForgetCommand(ulong sequence) => _pendingCommands.Remove(sequence);

        public bool ReceiveServerCommand(ulong sessionId, in RuntimeCommandEnvelope envelope)
        {
            if (!IsCurrent || sessionId == 0 || sessionId != SessionId || _handshake.State != RuntimeSessionHandshakeState.Ready || _context.ServerCommands == null || envelope.ClientSequence == 0 || envelope.ClientSequence != _lastServerCommandSequence + 1)
                return false;
            _lastServerCommandSequence = envelope.ClientSequence;
            var allowed = false;
            foreach (var store in _handshake.Manifest.Stores)
            {
                if (store.StoreGeneration == envelope.ExpectedStoreGeneration)
                    allowed = true;
            }
            if (!allowed)
                return false;
            if (!IsReplicaReady)
                return false;
            bool Current() => IsCurrent && _initialPublicationComplete && SessionId == sessionId && _handshake.State == RuntimeSessionHandshakeState.Ready;
            return _context.ServerCommands.Receive(envelope, Current);
        }

        /// <summary>Transfers lifecycle ownership to the session. The authoritative binding is supplied by the owning domain's CMS state.</summary>
        public RuntimeTickInputOutbox CreateTickInputOutbox<T>(RuntimeTickInputBindingIdentity binding, RuntimeTickInputOutboxLimits limits) where T : GameRuntimeComponent, ICommandLogic
        {
            if (!CanUseTickInputs())
                return null;
            var outbox = new RuntimeTickInputOutbox(_context.InputSchema, typeof(T), _context.NetworkCodec(StoreRealm.Client), binding, limits);
            if (RegisterTickInputOutbox(outbox))
                return outbox;
            outbox.Dispose();
            return null;
        }

        public bool RegisterTickInputOutbox(RuntimeTickInputOutbox outbox)
        {
            if (!CanUseTickInputs() || outbox == null || !outbox.IsActive || outbox.Binding.SessionId != SessionId || _usedTickInputBindings.Count >= RuntimeTickInputPacketCodec.MAX_ORIGINS || _usedTickInputBindings.Contains(outbox.Binding))
                return false;
            if (!string.Equals(outbox.Schema.CatalogHash, _context.InputSchema.CatalogHash, StringComparison.Ordinal) || !string.Equals(outbox.Schema.ConsumptionCatalogHash, _context.InputSchema.ConsumptionCatalogHash, StringComparison.Ordinal))
                return false;
            var actor = outbox.Binding.Actor;
            if (!_handshake.Manifest.ContainsStore(actor.Store) || !_context.Stores.TryGetRuntimeStore(actor.Store.StoreId, actor.Store.StoreGeneration, StoreRealm.Client, out var store) || !store.TryTakeRO(actor.ObjectId, out _))
                return false;
            if (!outbox.BindTransportBudget(_output.TickInputFitsTransport))
                return false;
            _tickInputOutboxes.Add(outbox.Binding, outbox);
            _usedTickInputBindings.Add(outbox.Binding);
            if (!outbox.BindRetirementOwner(() => OnTickInputOutboxRetired(outbox)))
            {
                _tickInputOutboxes.Remove(outbox.Binding);
                _usedTickInputBindings.Remove(outbox.Binding);
                return false;
            }
            return true;
        }

        private void OnTickInputOutboxRetired(RuntimeTickInputOutbox outbox)
        {
            if (!_tickInputOutboxes.TryGetValue(outbox.Binding, out var current) || !ReferenceEquals(current, outbox))
                return;
            _tickInputOutboxes.Remove(outbox.Binding);
            if (_coherentInputOwners.TryGetValue(outbox.Binding, out var receiver))
                RetireCoherentSampleStream(receiver.Stream);
            if (IsCurrent && !_retiringTickInputs)
            {
                SendTickInputRetirement(outbox.Binding, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                NotifyTickInputRetired(outbox.Binding, RuntimeTickInputBindingRetirementReason.OwnerRetired);
            }
        }

        /// <summary>Called by the domain's live input cadence, including idle input steps needed for repair. Does not advance a simulation clock.</summary>
        public int SendTickInputs(double nowSeconds)
        {
            if (!CanUseTickInputs())
                return 0;
            var sent = 0;
            foreach (var outbox in new List<RuntimeTickInputOutbox>(_tickInputOutboxes.Values))
            {
                if (!CanUseTickInputs())
                    break;
                if (outbox.State == RuntimeTickInputOutboxState.RepairUnavailable)
                {
                    RetireTickInput(outbox.Binding, RuntimeTickInputBindingRetirementReason.RepairExpired);
                    continue;
                }
                if (!outbox.IsActive)
                    continue;
                var result = outbox.BuildPacket(nowSeconds);
                if (result.Code == RuntimeTickInputOutboxCode.RepairExpired)
                {
                    RetireTickInput(outbox.Binding, RuntimeTickInputBindingRetirementReason.RepairExpired);
                    continue;
                }
                if (result.Code is RuntimeTickInputOutboxCode.PayloadTooLarge or RuntimeTickInputOutboxCode.SequenceExhausted or RuntimeTickInputOutboxCode.TransportUnavailable)
                {
                    RetireTickInput(outbox.Binding, RuntimeTickInputBindingRetirementReason.WindowExceeded);
                    continue;
                }
                if (result.Packet == null)
                    continue;
                if (!_output.TickInputFitsTransport(result.Packet))
                {
                    RetireTickInput(outbox.Binding, RuntimeTickInputBindingRetirementReason.WindowExceeded);
                    continue;
                }
                if (!CanUseTickInputs() || !outbox.IsActive)
                    continue;
                _output.TickInput(result.Packet);
                sent++;
            }
            return sent;
        }

        public bool ReceiveTickInputOwnership(RuntimeTickInputOwnershipAck ack) => CanUseTickInputs() && ack != null && ack.Binding.SessionId == SessionId && _tickInputOutboxes.TryGetValue(ack.Binding, out var outbox) && outbox.ReceiveOwnershipAck(ack);

        public bool ReceiveTickInputReceipt(RuntimeTickInputReceiptEnvelope envelope)
        {
            if (!CanUseTickInputs() || envelope == null || envelope.Unit.Binding.SessionId != SessionId || !_tickInputOutboxes.TryGetValue(envelope.Unit.Binding, out var outbox))
                return false;
            foreach (var dependency in envelope.Receipt.Stores)
            {
                if (!_handshake.Manifest.ContainsStore(dependency.Store))
                    return false;
            }
            if (!outbox.ReceiveReceipt(envelope))
                return false;
            TickInputReceiptReceived?.Invoke(envelope);
            return true;
        }

        public bool RetireTickInput(RuntimeTickInputBindingIdentity binding, RuntimeTickInputBindingRetirementReason reason, bool notifyPeer = true)
        {
            if (!IsCurrent || !RuntimeProtocolEnumValidation.IsDefined(reason) || !_tickInputOutboxes.TryGetValue(binding, out var outbox) || outbox.IsRetired)
                return false;
            _tickInputOutboxes.Remove(binding);
            outbox.PrepareRetirement();
            if (_coherentInputOwners.TryGetValue(binding, out var receiver))
                RetireCoherentSampleStream(receiver.Stream, RuntimeCoherentSampleRetirementReason.OwnerRetired, notifyPeer);
            outbox.PublishRetirement();
            if (notifyPeer)
                SendTickInputRetirement(binding, reason);
            NotifyTickInputRetired(binding, reason);
            return true;
        }

        private void SendTickInputRetirement(RuntimeTickInputBindingIdentity binding, RuntimeTickInputBindingRetirementReason reason)
        {
            if (!CanUseTickInputs() || binding.SessionId != SessionId)
                return;
            try { _output.TickInputRetired(binding, reason); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void NotifyTickInputRetired(RuntimeTickInputBindingIdentity binding, RuntimeTickInputBindingRetirementReason reason)
        {
            var notification = TickInputRetired;
            if (notification == null)
                return;
            foreach (Action<RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> callback in notification.GetInvocationList())
            {
                try { callback(binding, reason); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }

        private bool CanUseTickInputs() => IsCurrent && !_retiringTickInputs && !_retiringCoherentSamples && _initialPublicationComplete && _handshake.State == RuntimeSessionHandshakeState.Ready && _context.InputSchema != null && _output.TickInput != null && (_context.ClientExpectation.Descriptor.SupportedFeatures & _handshake.Manifest.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.TickInput) != 0;

        private void ClearTickInputs(bool resetBindings = false)
        {
            ClearCoherentSamples(resetBindings);
            if (_retiringTickInputs)
                return;
            _retiringTickInputs = true;
            try
            {
                foreach (var outbox in new List<RuntimeTickInputOutbox>(_tickInputOutboxes.Values))
                {
                    outbox.Dispose();
                }
                _tickInputOutboxes.Clear();
                if (resetBindings)
                    _usedTickInputBindings.Clear();
            }
            finally { _retiringTickInputs = false; }
        }

        public bool RegisterCoherentSampleReceiver(RuntimeCoherentSampleReceiver receiver)
        {
            if (!CanUseCoherentSamples() || receiver == null || receiver.IsDisposed || receiver.HasAdmittedSamples || receiver.Stream.SessionId != SessionId || _usedCoherentStreams.Count >= MAX_COHERENT_RECEIVERS_PER_SESSION || _usedCoherentStreams.Contains(receiver.Stream))
                return false;
            if (!_context.CoherentSampleProfiles.TryGet(receiver.Profile.StableKey, out var profile) || profile.ProfileHash != receiver.Profile.ProfileHash || !ReferenceEquals(receiver.Binding.State.Codecs, _context.PatchCodecs))
                return false;
            var state = receiver.Binding.State;
            if (state.HasOpenOperation)
                return false;
            foreach (var existing in _coherentReceivers.Values)
            {
                if (ReferenceEquals(existing.Receiver.Binding.State, state))
                    return false;
            }
            for (var i = 0; i < state.StoreCount; i++)
            {
                var selection = state.StoreAt(i);
                var store = new NetStoreRef(selection.Store.Id, selection.StoreGeneration);
                if (!selection.IsCurrent || selection.Store.Realm != StoreRealm.Client || !_handshake.Manifest.ContainsStore(store) || !_context.Stores.TryGetRuntimeStore(store.StoreId, store.StoreGeneration, StoreRealm.Client, out var active) || !ReferenceEquals(active, selection.Store))
                    return false;
            }
            foreach (var outbox in receiver.Inputs)
            {
                if (outbox == null || !outbox.IsActive || outbox.Binding.SessionId != SessionId || !_tickInputOutboxes.TryGetValue(outbox.Binding, out var registered) || !ReferenceEquals(registered, outbox) || _coherentInputOwners.ContainsKey(outbox.Binding))
                    return false;
            }
            var registration = new RuntimeCoherentClientReceiverRegistration(receiver, proof => OnCoherentDecoded(receiver, proof), proof => OnCoherentApplied(receiver, proof), () => RetireCoherentSampleStream(receiver.Stream, receiver.RetirementReason), request => OnCoherentRecovery(receiver, request));
            _coherentReceivers.Add(receiver.Stream, registration);
            if (!receiver.BindProtocolOwner(() => IsCurrentCoherentReceiver(receiver), () => RetireCoherentSampleStream(receiver.Stream, receiver.RetirementReason)))
            {
                _coherentReceivers.Remove(receiver.Stream);
                return false;
            }
            _usedCoherentStreams.Add(receiver.Stream);
            foreach (var outbox in registration.Inputs)
            {
                _coherentInputOwners.Add(outbox.Binding, receiver);
            }
            receiver.DecodedProof += registration.Decoded;
            receiver.AppliedProof += registration.Applied;
            receiver.Retired += registration.Retired;
            receiver.RecoveryRequested += registration.Recovery;
            return true;
        }

        public bool RetireCoherentSampleStream(RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason = RuntimeCoherentSampleRetirementReason.OwnerRetired, bool notifyPeer = true)
        {
            if (!RuntimeProtocolEnumValidation.IsDefined(reason) || !_coherentReceivers.TryGetValue(stream, out var registration))
                return false;
            var receiver = registration.Receiver;
            var sendNotice = notifyPeer && CanUseCoherentSamples() && stream.SessionId == SessionId;
            var wasRetiring = _retiringCoherentSamples;
            _retiringCoherentSamples = true;
            _coherentReceivers.Remove(stream);
            receiver.DecodedProof -= registration.Decoded;
            receiver.AppliedProof -= registration.Applied;
            receiver.Retired -= registration.Retired;
            receiver.RecoveryRequested -= registration.Recovery;
            var retiredInputs = new List<RuntimeTickInputOutbox>(registration.Inputs.Count);
            foreach (var outbox in registration.Inputs)
            {
                if (_coherentInputOwners.TryGetValue(outbox.Binding, out var owner) && ReferenceEquals(owner, receiver))
                    _coherentInputOwners.Remove(outbox.Binding);
                if (_tickInputOutboxes.TryGetValue(outbox.Binding, out var registered) && ReferenceEquals(registered, outbox))
                {
                    _tickInputOutboxes.Remove(outbox.Binding);
                    retiredInputs.Add(outbox);
                }
                outbox.PrepareRetirement();
            }
            try
            {
                receiver.Retire(reason);
                foreach (var outbox in registration.Inputs)
                {
                    outbox.PublishRetirement();
                }
                foreach (var outbox in retiredInputs)
                {
                    NotifyTickInputRetired(outbox.Binding, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                }
            }
            finally { _retiringCoherentSamples = wasRetiring; }
            if (sendNotice && CanUseCoherentSamples() && stream.SessionId == SessionId)
            {
                try { _output.CoherentSampleRetired(stream, reason); }
                catch (Exception exception) { Debug.LogException(exception); }
                foreach (var outbox in retiredInputs)
                {
                    SendTickInputRetirement(outbox.Binding, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                }
            }
            return true;
        }

        public bool ReceiveCoherentSampleRetirement(RuntimeCoherentSampleRetirement retirement, double nowSeconds)
        {
            return CanUseCoherentSamples() && retirement.IsValid && retirement.Stream.SessionId == SessionId && _coherentReceivers.TryGetValue(retirement.Stream, out var registration) && IsCurrentCoherentReceiver(registration.Receiver) && registration.Receiver.ReceiveRetirement(retirement, nowSeconds);
        }

        public bool RequestCoherentRecovery(RuntimeCoherentStreamIdentity stream, double nowSeconds)
        {
            return CanUseCoherentSamples() && stream.SessionId == SessionId && _coherentReceivers.TryGetValue(stream, out var registration) && IsCurrentCoherentReceiver(registration.Receiver) && registration.Receiver.RequestFreshSample(nowSeconds);
        }

        private void OnCoherentRecovery(RuntimeCoherentSampleReceiver receiver, RuntimeCoherentSampleRecoveryRequest request)
        {
            if (!IsCurrentCoherentReceiver(receiver) || !request.IsValid || !request.Stream.Equals(receiver.Stream))
                return;
            try { _output.CoherentSampleRecovery(request); }
            catch (Exception exception) { Debug.LogException(exception); RetireCoherentSampleStream(receiver.Stream, RuntimeCoherentSampleRetirementReason.TransportUnavailable); }
        }

        public RuntimeCoherentSampleReceiveResult ReceiveCoherentSampleFragment(RuntimeCoherentSampleFragment fragment, double nowSeconds)
        {
            if (!CanUseCoherentSamples())
                return new RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode.StaleOwner, fragment?.Sample ?? default, "The coherent replica capability is not ready.");
            if (fragment == null)
                return new RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode.InvalidSample, default, "A coherent fragment is required.");
            if (fragment.Sample.Stream.SessionId != SessionId || !_coherentReceivers.TryGetValue(fragment.Sample.Stream, out var registration))
                return new RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode.StaleStream, fragment.Sample, "The coherent stream is not registered in the active session.");
            var receiver = registration.Receiver;
            if (!IsCurrentCoherentReceiver(receiver))
            {
                RetireCoherentSampleStream(receiver.Stream, RuntimeCoherentSampleRetirementReason.AuthorizationChanged);
                return new RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode.StaleOwner, fragment.Sample, "The coherent receiver owner has retired.");
            }
            try { return receiver.Receive(fragment, nowSeconds); }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                RetireCoherentSampleStream(receiver.Stream);
                return new RuntimeCoherentSampleReceiveResult(RuntimeCoherentSampleReceiveCode.InvalidSample, fragment.Sample, exception.Message);
            }
        }

        public int MaintainCoherentSamples(double nowSeconds)
        {
            if (!CanUseCoherentSamples())
                return 0;
            var completed = 0;
            foreach (var registration in new List<RuntimeCoherentClientReceiverRegistration>(_coherentReceivers.Values))
            {
                var receiver = registration.Receiver;
                if (!IsCurrentCoherentReceiver(receiver))
                {
                    RetireCoherentSampleStream(receiver.Stream, RuntimeCoherentSampleRetirementReason.AuthorizationChanged);
                    continue;
                }
                try { completed += receiver.RetryPending(nowSeconds); }
                catch (Exception exception) { Debug.LogException(exception); RetireCoherentSampleStream(receiver.Stream); }
            }
            return completed;
        }

        public bool ReceiveCoherentSampleRetired(RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason)
        {
            return IsCurrent && stream.SessionId == SessionId && RuntimeProtocolEnumValidation.IsDefined(reason) && RetireCoherentSampleStream(stream, reason, false);
        }

        private void OnCoherentDecoded(RuntimeCoherentSampleReceiver receiver, RuntimeCoherentDecodedProof proof)
        {
            if (!IsCurrentCoherentReceiver(receiver) || !proof.Sample.Stream.Equals(receiver.Stream))
                return;
            try { _output.CoherentSampleDecoded(proof); }
            catch (Exception exception) { Debug.LogException(exception); RetireCoherentSampleStream(receiver.Stream); }
        }

        private void OnCoherentApplied(RuntimeCoherentSampleReceiver receiver, RuntimeCoherentAppliedProof proof)
        {
            if (!IsCurrentCoherentReceiver(receiver) || !proof.Sample.Stream.Equals(receiver.Stream))
                return;
            try { _output.CoherentSampleApplied(proof); }
            catch (Exception exception) { Debug.LogException(exception); RetireCoherentSampleStream(receiver.Stream); }
        }

        private bool CanUseCoherentSamples() => IsCurrent && !_retiringCoherentSamples && !_retiringTickInputs && _initialPublicationComplete && _handshake.State == RuntimeSessionHandshakeState.Ready && _output.CoherentSampleDecoded != null && _output.CoherentSampleApplied != null && (_context.ClientExpectation.Descriptor.SupportedFeatures & _handshake.Manifest.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.CoherentSamples) != 0;

        private bool IsCurrentCoherentReceiver(RuntimeCoherentSampleReceiver receiver)
        {
            if (!CanUseCoherentSamples() || receiver.IsDisposed || receiver.Binding.IsDisposed || receiver.Binding.State.IsDisposed || receiver.Stream.SessionId != SessionId || !_coherentReceivers.TryGetValue(receiver.Stream, out var registration) || !ReferenceEquals(registration.Receiver, receiver))
                return false;
            foreach (var outbox in receiver.Inputs)
            {
                if (!outbox.IsActive)
                    return false;
            }
            for (var i = 0; i < receiver.Binding.State.StoreCount; i++)
            {
                var selection = receiver.Binding.State.StoreAt(i);
                if (!selection.IsCurrent || !_context.Stores.TryGetRuntimeStore(selection.Store.Id, selection.StoreGeneration, StoreRealm.Client, out var active) || !ReferenceEquals(active, selection.Store))
                    return false;
            }
            return true;
        }

        private void ClearCoherentSamples(bool resetStreams = false)
        {
            if (_retiringCoherentSamples)
                return;
            _retiringCoherentSamples = true;
            try
            {
                foreach (var stream in new List<RuntimeCoherentStreamIdentity>(_coherentReceivers.Keys))
                {
                    RetireCoherentSampleStream(stream);
                }
                _coherentInputOwners.Clear();
                if (resetStreams)
                    _usedCoherentStreams.Clear();
            }
            finally { _retiringCoherentSamples = false; }
        }

        public ulong SendInput(GameRuntimeCommand command, uint expectedGeneration)
        {
            if (!IsCurrent || !_initialPublicationComplete || _handshake.State != RuntimeSessionHandshakeState.Ready || _context.InputSchema == null || _output.Input == null)
                return 0;
            var allowsGeneration = false;
            foreach (var store in _handshake.Manifest.Stores)
            {
                if (store.StoreGeneration == expectedGeneration)
                    allowsGeneration = true;
            }
            if (!allowsGeneration || expectedGeneration == 0)
                return 0;
            if (_nextInputSequence == ulong.MaxValue)
                throw new InvalidOperationException("Protocol client input sequence is exhausted.");
            var payload = _context.InputSchema.Encode(command, _context.NetworkCodec(StoreRealm.Client), out var commandTypeId);
            var sequence = ++_nextInputSequence;
            _pendingInputs.Add(sequence);
            _output.Input(_handshake.Manifest.SessionId, new RuntimeCommandEnvelope { CommandTypeId = commandTypeId, ClientSequence = sequence, ExpectedStoreGeneration = expectedGeneration, Payload = payload });
            return sequence;
        }

        public bool ReceiveInputReceipt(ulong sessionId, in RuntimeInputReceipt receipt)
        {
            if (!IsCurrent || _handshake.Manifest == null || sessionId != _handshake.Manifest.SessionId || _handshake.State != RuntimeSessionHandshakeState.Ready || !_pendingInputs.Contains(receipt.InputSequence))
                return false;
            if (receipt.InputSequence == 0 || receipt.CommittedThrough > _nextInputSequence || !RuntimeProtocolEnumValidation.IsDefined(receipt.RejectCode) || receipt.Stores == null || receipt.Stores.Length > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES)
                return false;
            if (!receipt.Accepted && (receipt.CommittedThrough != 0 || receipt.Stores.Length != 0))
                return false;
            if (receipt.Accepted && receipt.CommittedThrough < receipt.InputSequence)
                return false;
            var stores = new HashSet<NetStoreRef>();
            foreach (var store in receipt.Stores)
            {
                if (!_handshake.Manifest.ContainsStore(store.Store) || !stores.Add(store.Store))
                    return false;
            }
            _pendingInputs.Remove(receipt.InputSequence);
            _inputCommittedThrough = Math.Max(_inputCommittedThrough, receipt.CommittedThrough);
            InputReceiptReceived?.Invoke(receipt);
            return true;
        }

        public bool ForgetInput(ulong sequence)
        {
            return _pendingInputs.Remove(sequence);
        }

        public RuntimeCommandJournalReceiveResult ReceiveJournalBatch(
            RuntimeCommandJournalBatch batch)
        {
            ThrowIfDisposed();
            if (batch == null)
            {
                return RequestJournalResync(
                    new RuntimeCommandJournalReceiveResult(
                        RuntimeCommandJournalReceiveStatus.InvalidBatch,
                        _journalReceiver?.Cursor ?? 0,
                        0));
            }
            if (_handshake.Manifest == null
                || batch.SessionId != _handshake.Manifest.SessionId)
            {
                return RequestJournalResync(
                    new RuntimeCommandJournalReceiveResult(
                        RuntimeCommandJournalReceiveStatus.CheckpointMismatch,
                        _journalReceiver?.Cursor ?? 0,
                        0));
            }

            if (!_baselineGroupPublished)
            {
                var batchBytes = TakeJournalPayloadBytes(batch);
                if (_pendingJournalBatches.Count + 1
                        > RuntimeProtocol.MAX_PENDING_ENVELOPES
                    || _pendingJournalEntryCount + batch.Entries.Count
                        > RuntimeProtocol.MAX_PENDING_JOURNAL_ENTRIES
                    || _pendingJournalPayloadBytes + batchBytes
                        > RuntimeProtocol.MAX_PENDING_JOURNAL_BYTES)
                {
                    return RequestJournalResync(
                        new RuntimeCommandJournalReceiveResult(
                            RuntimeCommandJournalReceiveStatus.InvalidBatch,
                            _initialCheckpointBoundary?.JournalCursor ?? 0,
                            0));
                }

                _pendingJournalBatches.Add(batch);
                _pendingJournalEntryCount += batch.Entries.Count;
                _pendingJournalPayloadBytes += batchBytes;
                return new RuntimeCommandJournalReceiveResult(
                    RuntimeCommandJournalReceiveStatus.Buffered,
                    _initialCheckpointBoundary?.JournalCursor ?? 0,
                    0);
            }

            return ApplyJournalBatch(batch);
        }

        public RuntimeSessionHandshakeResult ReceiveReject(RuntimeProtocolRejectCode code, string detail)
        {
            ThrowIfDisposed();
            var result = _handshake.ReceiveReject(code, detail);
            SetReplicaReady(false);
            return result;
        }

        public RuntimeSessionHandshakeResult ReceiveStateStream(in RtStateStreamFrameData value)
        {
            ThrowIfDisposed();
            var authorization = _handshake.AuthorizeStoreAccess(value.SessionId, value.Store);
            if (!authorization.Accepted)
                return authorization;
            if (!IsReplicaReady)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Replica journal catch-up is not complete.");
            if (value.Payload == null || value.Payload.Length == 0 || value.Payload.Length > RuntimeStateStreamProtocol.MAX_PAYLOAD_BYTES)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidEnvelope, "State stream payload size is invalid.");
            if (!_context.StateStreamProfiles.TryGet(value.StreamTypeId, out var profile))
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidEnvelope, $"State stream type id {value.StreamTypeId} is not registered.");

            RuntimeStateStreamFrame frame;
            try
            {
                frame = _stateStreamCodec.Decode(value.Payload);
                if (frame.Store != value.Store
                    || frame.StreamTypeId != value.StreamTypeId
                    || frame.Sequence != value.Sequence
                    || frame.SimulationTick != value.SimulationTick)
                {
                    throw new FormatException("State stream envelope header does not match its packed payload.");
                }
                for (var i = 0; i < frame.Samples.Count; i++)
                    profile.ValidatePackedSample(frame.Samples[i]);
            }
            catch (Exception exception) when (exception is FormatException
                                              || exception is ArgumentException
                                              || exception is InvalidOperationException
                                              || exception is OverflowException)
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    exception.Message);
            }
            _telemetry.RecordReceived(
                RuntimeNetworkStreamKey.HotState(value.StreamTypeId),
                value.Payload.Length);
            StateStreamFrameReceived?.Invoke(frame);
            return RuntimeSessionHandshakeResult.Success();
        }

        public void Tick(double nowSeconds)
        {
            ThrowIfDisposed();
            MaintainCoherentSamples(nowSeconds);
            if (!_baselineGroupPublished)
            {
                foreach (var pair in _initialStores)
                {
                    var initial = pair.Value;
                    if (initial.HasStarted
                        && !initial.IsComplete
                        && !initial.ResyncRequested
                        && nowSeconds - initial.StartedAt > RuntimeProtocol.BASELINE_TIMEOUT_SECONDS)
                    {
                        RequestInitialResync(initial);
                    }
                }
                if (_checkpointAssembler.Tick(nowSeconds)
                    == RuntimeCheckpointChunkResult.TimedOut)
                {
                    RequestInitialCheckpointGroupResync();
                    return;
                }
                if (_checkpointWaitStartedAt > 0
                    && nowSeconds - _checkpointWaitStartedAt
                    > RuntimeProtocol.BASELINE_TIMEOUT_SECONDS)
                {
                    RequestInitialCheckpointGroupResync();
                }
                return;
            }

            foreach (var pair in _receivers)
            {
                var result = pair.Value.Tick(nowSeconds);
                ProcessReceiveResult(pair.Value, result);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ClearCoherentSamples(true);
            ClearTickInputs(true);
            if (_context.CommandsBus != null)
                _context.CommandsBus.ClearOutboundDispatcher(_outboundDispatcher);
            foreach (var pair in _initialStores)
            {
                var stage = pair.Value.Stage;
                if (stage != null
                    && stage.State != RuntimeReplicaBaselineStageState.Published
                    && stage.State != RuntimeReplicaBaselineStageState.Aborted
                    && stage.State != RuntimeReplicaBaselineStageState.Failed)
                {
                    stage.Abort();
                }
            }
            _initialStores.Clear();
            _receivers.Clear();
            _pendingInputs.Clear();
            _pendingCommands.Clear();
            _pendingJournalBatches.Clear();
            _journalReceiver = null;
            _initialRecoveryCheckpoint = null;
            _checkpointAssembler.Reset();
            _pendingJournalEntryCount = 0;
            _pendingJournalPayloadBytes = 0;
            _baselineGroupPublished = false;
            SetReplicaReady(false);
        }

        private RuntimeClientReceiveResult TryPublishInitialGroup(double nowSeconds)
        {
            foreach (var pair in _initialStores)
            {
                if (!pair.Value.IsComplete)
                    return Accepted(RuntimeClientReceiveResultKind.Buffered);
            }
            Trace(
                $"Every initial baseline is complete. session={_handshake.Manifest.SessionId}, "
                + $"stores={_initialStores.Count}, checkpointRequired={_context.RestoreCheckpointStage != null}, "
                + $"checkpointReceived={_initialRecoveryCheckpoint != null}.");
            if (_context.RestoreCheckpointStage != null
                && _initialRecoveryCheckpoint == null)
            {
                if (_checkpointWaitStartedAt <= 0)
                {
                    _checkpointWaitStartedAt = nowSeconds;
                    Trace("Waiting for initial recovery checkpoint after grouped baselines completed.");
                }
                return Accepted(RuntimeClientReceiveResultKind.Buffered);
            }

            using var publication = _context.Stores.TrackStoreOperation();
            var stages = new List<RuntimeReplicaBaselineStage>(_initialStores.Count);
            IRuntimeCheckpointStageRestoreTransaction restoreTransaction = null;
            try
            {
                foreach (var pair in _initialStores)
                {
                    pair.Value.Stage = _stager.Prepare(pair.Value.Envelope.Payload);
                    ValidatePreparedStage(pair.Value.Stage, pair.Value.Envelope);
                    stages.Add(pair.Value.Stage);
                }
                for (var i = 0; i < stages.Count; i++)
                {
                    stages[i].Build();
                }

                foreach (var pair in _initialStores)
                {
                    var initial = pair.Value;
                    initial.ApplyToStaging = true;
                    initial.Receiver = CreateInitialReceiver(initial);
                    var envelope = initial.Envelope;
                    var chunks = RuntimeBaselineChunker.Split(
                        envelope.SessionId,
                        envelope.Store,
                        envelope.BaselineId,
                        envelope.DeliverySequence,
                        envelope.StoreRevision,
                        envelope.Payload,
                        envelope.CheckpointBoundary);
                    RuntimeClientReceiveResult result = default;
                    for (var i = 0; i < chunks.Count; i++)
                    {
                        result = initial.Receiver.ReceiveBaselineChunk(chunks[i], nowSeconds);
                        if (IsInitialCatchupFailure(result))
                            throw new InvalidOperationException($"Prepared initial baseline '{initial.Store}' was rejected: {result.Kind}.");
                    }

                    initial.PendingDeltas.Sort((left, right) => left.DeliverySequence.CompareTo(right.DeliverySequence));
                    for (var i = 0; i < initial.PendingDeltas.Count; i++)
                    {
                        result = initial.Receiver.ReceiveDelta(initial.PendingDeltas[i], nowSeconds);
                        if (IsInitialCatchupFailure(result))
                        {
                            throw new InvalidOperationException(
                                $"Prepared initial catch-up for '{initial.Store}' failed at delivery " +
                                $"{initial.PendingDeltas[i].DeliverySequence}: {result.Kind}. " +
                                _deltaTransaction.LastFailure?.Message);
                        }
                    }

                    if (initial.Receiver.AppliedBaselineId == 0)
                        throw new InvalidOperationException($"Prepared initial receiver for '{initial.Store}' did not apply its baseline.");
                }

                RuntimeCheckpointProjectionBarrier.Playback(_context.World);

                if (_initialRecoveryCheckpoint != null)
                {
                    if (!_initialCheckpointBoundary.HasValue
                        || !CheckpointBoundariesEqual(
                            _initialCheckpointBoundary,
                            _initialRecoveryCheckpoint.Boundary))
                    {
                        throw new InvalidOperationException(
                            "Prepared checkpoint does not match the grouped baseline boundary.");
                    }

                    var stagedStores = new RuntimeStore[stages.Count];
                    for (var i = 0; i < stages.Count; i++)
                    {
                        stagedStores[i] = stages[i].Store;
                    }
                    restoreTransaction = _context.RestoreCheckpointStage(
                        _context.World,
                        _initialRecoveryCheckpoint.Envelope,
                        Array.AsReadOnly(stagedStores));
                    if (restoreTransaction == null)
                    {
                        throw new InvalidOperationException(
                            "Checkpoint staging restore returned no transaction.");
                    }
                    restoreTransaction.PrepareCommit();
                }

                if (!IsCurrent)
                    throw new OperationCanceledException("The replica life ended before initial publication.");

                try
                {
                    _baselineApplier.PublishGroup(stages, StoreNetDir.S2C);
                }
                catch (Exception exception)
                {
                    for (var i = 0; i < stages.Count; i++)
                    {
                        if (stages[i].State != RuntimeReplicaBaselineStageState.Published)
                            throw;
                    }
                    // Observer failure follows the registry commit. Complete the
                    // checkpoint transaction and receiver boundary for this cohort.
                    Debug.LogException(exception);
                }
                if (!_context.World.IsCreated)
                    return Rejected(RuntimeProtocolRejectCode.InvalidEnvelope);
                RuntimeCheckpointProjectionBarrier.Playback(_context.World);
                restoreTransaction?.Commit();
                Trace(
                    $"Initial baseline group published. session={_handshake.Manifest.SessionId}, "
                    + $"stages={stages.Count}, checkpointRestored={_initialRecoveryCheckpoint != null}.");
                _initialPublicationFailureCount = 0;
            }
            catch (Exception exception)
            {
                _initialPublicationFailureCount++;
                Trace(
                    $"Initial baseline publication failed attempt={_initialPublicationFailureCount}/"
                    + $"{MAX_INITIAL_PUBLICATION_FAILURES}. "
                    + $"{exception.GetType().Name}: {exception.Message}");
                if (IsCurrent || exception is not OperationCanceledException)
                    Debug.LogException(exception);
                restoreTransaction?.Dispose();
                restoreTransaction = null;
                for (var i = 0; i < stages.Count; i++)
                {
                    if (stages[i].State != RuntimeReplicaBaselineStageState.Published
                        && stages[i].State != RuntimeReplicaBaselineStageState.Aborted
                        && stages[i].State != RuntimeReplicaBaselineStageState.Failed)
                    {
                        stages[i].Abort();
                    }
                }
                if (!IsCurrent)
                    return Rejected(RuntimeProtocolRejectCode.InvalidEnvelope);
                RuntimeCheckpointProjectionBarrier.Playback(_context.World);
                if (_initialPublicationFailureCount
                    >= MAX_INITIAL_PUBLICATION_FAILURES)
                {
                    var detail =
                        "Initial replica baseline publication failed "
                        + $"{_initialPublicationFailureCount} times: "
                        + exception.Message;
                    Trace($"Replica startup aborted: {detail}");
                    _output.Reject(
                        RuntimeProtocolRejectCode.InvalidEnvelope,
                        detail);
                    SetReplicaReady(false);
                    return Rejected(
                        RuntimeProtocolRejectCode.InvalidEnvelope);
                }
                foreach (var pair in _initialStores)
                {
                    pair.Value.Receiver = null;
                    pair.Value.ApplyToStaging = false;
                    RequestInitialResync(pair.Value, forceNewBaseline: true);
                }
                return Accepted(RuntimeClientReceiveResultKind.ResyncRequested);
            }
            finally
            {
                restoreTransaction?.Dispose();
            }

            if (!IsCurrent)
                return Rejected(RuntimeProtocolRejectCode.InvalidEnvelope);

            foreach (var pair in _initialStores)
            {
                var initial = pair.Value;
                initial.ApplyToStaging = false;
                _receivers.Add(pair.Key, initial.Receiver);
                initial.PendingDeltas.Clear();
                initial.PendingDeltaBytes = 0;
            }

            _baselineGroupPublished = true;
            Trace(
                $"Initial publication committed. session={_handshake.Manifest.SessionId}, "
                + $"receivers={_receivers.Count}, journalBoundary={_initialCheckpointBoundary.HasValue}.");
            foreach (var receiver in _receivers.Values.ToArray())
            {
                if (!IsCurrent)
                    return Rejected(RuntimeProtocolRejectCode.InvalidEnvelope);
                SendAppliedAck(receiver);
            }
            if (!IsCurrent)
                return Rejected(RuntimeProtocolRejectCode.InvalidEnvelope);
            if (_initialCheckpointBoundary.HasValue)
            {
                _journalReceiver = new RuntimeCommandJournalCatchupReceiver(
                    _handshake.Manifest.SessionId,
                    _initialCheckpointBoundary.Value,
                    _context.JournalSubscriptionScope,
                    _context.CommandsBus,
                    () => _context.CompleteJournalCatchup(
                        _context.World));
                _pendingJournalBatches.Sort(
                    (left, right) =>
                        left.FromCursor.CompareTo(right.FromCursor));
                for (var i = 0; i < _pendingJournalBatches.Count; i++)
                {
                    var journalResult =
                        ApplyJournalBatch(_pendingJournalBatches[i]);
                    if (!journalResult.Succeeded)
                    {
                        _pendingJournalBatches.Clear();
                        _pendingJournalEntryCount = 0;
                        _pendingJournalPayloadBytes = 0;
                        return Accepted(
                            RuntimeClientReceiveResultKind.ResyncRequested);
                    }
                }
                _pendingJournalBatches.Clear();
                _pendingJournalEntryCount = 0;
                _pendingJournalPayloadBytes = 0;
                if (!_journalCatchupObserved)
                {
                    return Accepted(
                        RuntimeClientReceiveResultKind.Buffered);
                }
            }
            else
            {
                SetReplicaReady(true);
            }
            return Accepted(RuntimeClientReceiveResultKind.BaselineApplied);
        }

        private RuntimeClientLogicalEnvelopeReceiver CreateInitialReceiver(InitialStoreState initial)
        {
            return new RuntimeClientLogicalEnvelopeReceiver(
                _handshake.Manifest.SessionId,
                initial.Store,
                _handshake.AuthorizeStoreAccess,
                (in RuntimeClientBaselineEnvelope baseline) => initial.ApplyToStaging
                    ? IsPreparedInitialBaseline(initial, baseline)
                    : ApplyBaseline(baseline),
                (in RuntimeClientDeltaEnvelope delta) => initial.ApplyToStaging
                    ? _deltaTransaction.TryApplyPrepared(initial.Stage.Store, delta)
                    : _deltaTransaction.TryApply(delta),
                request =>
                {
                    if (initial.ApplyToStaging || !_baselineGroupPublished)
                        return;

                    UnityEngine.Debug.LogWarning($"Runtime replica resync: store={request.Store}, "
                        + $"reason={request.Reason}, expectedDelivery={request.ExpectedDeliverySequence}. "
                        + (request.Reason == RuntimeClientResyncReason.DeltaApplyFailed
                            ? _deltaTransaction.LastFailure?.Message : string.Empty));
                    SendResync(new RtStoreResyncData(
                        request.SessionId,
                        request.Store,
                        request.BaselineId,
                        request.ExpectedDeliverySequence));
                });
        }

        private bool ApplyBaseline(in RuntimeClientBaselineEnvelope baseline)
        {
            RuntimeReplicaBaselineStage stage = null;
            try
            {
                stage = _stager.Prepare(baseline.Payload);
                ValidatePreparedStage(stage, baseline);
                _baselineApplier.Apply(stage, StoreNetDir.S2C);
                return true;
            }
            catch (Exception exception)
            {
                if (stage?.State == RuntimeReplicaBaselineStageState.Published)
                {
                    Debug.LogException(exception);
                    return true;
                }
                if (stage != null
                    && stage.State != RuntimeReplicaBaselineStageState.Published
                    && stage.State != RuntimeReplicaBaselineStageState.Aborted
                    && stage.State != RuntimeReplicaBaselineStageState.Failed)
                {
                    stage.Abort();
                }
                return false;
            }
        }

        private void DispatchOutboundCommand(
            GameRuntimeCommand command,
            in RuntimeExecutionState authority)
        {
            if (_commandAdmissionInProgress)
                throw new InvalidOperationException("Remote command admission cannot be re-entered.");
            _commandAdmissionInProgress = true;
            try
            {
                DispatchOutboundCommandCore(command, authority);
            }
            finally
            {
                _commandAdmissionInProgress = false;
            }
        }

        private void DispatchOutboundCommandCore(GameRuntimeCommand command, in RuntimeExecutionState authority)
        {
            if (!IsReplicaReady || _handshake.State != RuntimeSessionHandshakeState.Ready)
                throw new InvalidOperationException("Remote command cannot be sent before protocol replica readiness.");
            if (_context.CommandEncoder == null)
                throw new InvalidOperationException("Protocol client has no typed command encoder.");
            if (_nextCommandSequence == ulong.MaxValue)
                throw new InvalidOperationException("Protocol client command sequence is exhausted.");

            var sequence = _nextCommandSequence + 1;
            var sessionId = SessionId;
            if (!_context.CommandEncoder(command, in authority, sequence, out var envelope))
                throw new InvalidOperationException($"No protocol typed command mapping exists for '{command.GetType().FullName}'.");
            if (!IsCurrent || !_initialPublicationComplete || SessionId != sessionId || _handshake.State != RuntimeSessionHandshakeState.Ready)
                return;
            if (envelope.ClientSequence != sequence
                || envelope.CommandTypeId == 0
                || envelope.ExpectedStoreGeneration == 0)
            {
                throw new InvalidOperationException("Typed command encoder returned an invalid protocol envelope.");
            }

            var generationAllowed = false;
            for (var i = 0; i < _handshake.Manifest.Stores.Count; i++)
            {
                if (_handshake.Manifest.Stores[i].StoreGeneration == envelope.ExpectedStoreGeneration)
                {
                    generationAllowed = true;
                    break;
                }
            }
            if (!generationAllowed)
                throw new InvalidOperationException($"Typed command references generation {envelope.ExpectedStoreGeneration} outside the session manifest.");
            if (_output.CommandFitsTransport?.Invoke(sessionId, envelope) == false)
                throw new InvalidOperationException("Remote command does not fit the reliable transport budget.");
            if (!IsCurrent || !_initialPublicationComplete || SessionId != sessionId || _handshake.State != RuntimeSessionHandshakeState.Ready)
                return;

            _nextCommandSequence = sequence;
            _pendingCommands.Add(sequence);
            _commandAdmissionInProgress = false;
            if (_output.SessionCommand != null)
                _output.SessionCommand(sessionId, envelope);
            else
                _output.Command(envelope);
        }

        private void ProcessReceiveResult(
            RuntimeClientLogicalEnvelopeReceiver receiver,
            in RuntimeClientReceiveResult result)
        {
            if (result.Kind != RuntimeClientReceiveResultKind.BaselineApplied
                && result.Kind != RuntimeClientReceiveResultKind.DeltaApplied)
            {
                return;
            }

            SendAppliedAck(receiver);
        }

        private void SendAppliedAck(RuntimeClientLogicalEnvelopeReceiver receiver)
        {
            if (!IsCurrent)
                return;
            if (receiver == null || receiver.AppliedBaselineId == 0 || receiver.LastAppliedSequence == 0)
                throw new InvalidOperationException("Cannot ACK a receiver without an applied logical envelope.");
            _output.Ack(new RtStoreAckData(
                receiver.SessionId,
                receiver.Store,
                receiver.AppliedBaselineId,
                receiver.LastAppliedSequence));
        }

        private static bool IsPreparedInitialBaseline(
            InitialStoreState initial,
            in RuntimeClientBaselineEnvelope baseline)
        {
            if (initial?.Stage == null
                || initial.Stage.State != RuntimeReplicaBaselineStageState.Built)
            {
                return false;
            }

            var expected = initial.Envelope;
            return baseline.SessionId == expected.SessionId
                   && baseline.Store == expected.Store
                   && baseline.BaselineId == expected.BaselineId
                   && baseline.DeliverySequence == expected.DeliverySequence
                   && baseline.StoreRevision == expected.StoreRevision
                   && CheckpointBoundariesEqual(
                       baseline.CheckpointBoundary,
                       expected.CheckpointBoundary);
        }

        private static bool IsInitialCatchupFailure(in RuntimeClientReceiveResult result)
        {
            return result.Kind == RuntimeClientReceiveResultKind.ResyncRequested
                   || result.Kind == RuntimeClientReceiveResultKind.Rejected
                   || result.Kind == RuntimeClientReceiveResultKind.WaitingForBaseline;
        }

        private void RequestInitialResync(InitialStoreState initial, bool forceNewBaseline = false)
        {
            if (initial.ResyncRequested)
                return;
            initial.ResyncRequested = true;
            var envelope = initial.Envelope;
            SendResync(new RtStoreResyncData(
                _handshake.Manifest.SessionId,
                initial.Store,
                forceNewBaseline ? 0 : envelope.BaselineId,
                envelope.DeliverySequence == 0 ? 1 : envelope.DeliverySequence));
            initial.Assembler.Reset();
            initial.IsComplete = false;
            initial.HasStarted = false;
            initial.Stage = null;
            initial.Receiver = null;
            initial.ApplyToStaging = false;
            initial.PendingDeltas.Clear();
            initial.PendingDeltaBytes = 0;
        }

        private RuntimeClientReceiveResult
            RequestInitialCheckpointGroupResync()
        {
            _initialCheckpointBoundary = null;
            _initialRecoveryCheckpoint = null;
            _initialCheckpointBoundaryObserved = false;
            _checkpointWaitStartedAt = 0;
            _checkpointAssembler.Reset();
            _pendingJournalBatches.Clear();
            _pendingJournalEntryCount = 0;
            _pendingJournalPayloadBytes = 0;
            _journalReceiver = null;
            _journalCatchupObserved = false;
            foreach (var initial in _initialStores.Values)
            {
                initial.ResetForReplacement();
                RequestInitialResync(
                    initial,
                    forceNewBaseline: true);
            }

            SetReplicaReady(false);
            return Accepted(
                RuntimeClientReceiveResultKind.ResyncRequested);
        }

        private void SendResync(in RtStoreResyncData value)
        {
            if (!IsCurrent)
                return;
            _telemetry.RecordResync();
            _output.Resync(value);
        }

        private RuntimeCommandJournalReceiveResult ApplyJournalBatch(
            RuntimeCommandJournalBatch batch)
        {
            if (_journalReceiver == null)
            {
                return RequestJournalResync(
                    new RuntimeCommandJournalReceiveResult(
                        RuntimeCommandJournalReceiveStatus.CheckpointMismatch,
                        0,
                        0));
            }

            var result = _journalReceiver.Receive(batch);
            if (!result.Succeeded)
            {
                return RequestJournalResync(result);
            }

            _journalCatchupObserved =
                _journalReceiver.CatchupComplete;
            if (_baselineGroupPublished
                && _journalCatchupObserved)
            {
                SetReplicaReady(true);
            }

            return result;
        }

        private RuntimeCommandJournalReceiveResult RequestJournalResync(
            in RuntimeCommandJournalReceiveResult result)
        {
            _journalFullBaselineRequested =
                RequiresFullCheckpointBaseline(result.Status);
            var boundary = _initialCheckpointBoundary;
            if (boundary.HasValue
                && _handshake.Manifest != null
                && _output.JournalResync != null)
            {
                _telemetry.RecordResync();
                _output.JournalResync(
                    new RtCommandJournalResyncData(
                        _handshake.Manifest.SessionId,
                        boundary.Value.GroupId,
                        boundary.Value.CheckpointHash,
                        result.Cursor,
                        _journalFullBaselineRequested));
            }

            SetReplicaReady(false);
            return result;
        }

        private void RestartInitialCheckpointGroup()
        {
            foreach (var initial in _initialStores.Values)
            {
                var stage = initial.Stage;
                if (stage != null
                    && stage.State != RuntimeReplicaBaselineStageState.Published
                    && stage.State != RuntimeReplicaBaselineStageState.Aborted
                    && stage.State != RuntimeReplicaBaselineStageState.Failed)
                {
                    stage.Abort();
                }

                initial.ResetForReplacement();
            }

            _receivers.Clear();
            _pendingJournalBatches.Clear();
            _pendingJournalEntryCount = 0;
            _pendingJournalPayloadBytes = 0;
            _journalReceiver = null;
            _initialCheckpointBoundary = null;
            _initialRecoveryCheckpoint = null;
            _initialCheckpointBoundaryObserved = false;
            _checkpointWaitStartedAt = 0;
            _checkpointAssembler.Reset();
            _baselineGroupPublished = false;
            _journalCatchupObserved = false;
            _journalFullBaselineRequested = false;
        }

        private static bool RequiresFullCheckpointBaseline(
            RuntimeCommandJournalReceiveStatus status)
        {
            return status == RuntimeCommandJournalReceiveStatus.ApplyFailed
                   || status == RuntimeCommandJournalReceiveStatus.CheckpointMismatch
                   || status == RuntimeCommandJournalReceiveStatus.ScopeMismatch
                   || status == RuntimeCommandJournalReceiveStatus.UnknownCodec
                   || status == RuntimeCommandJournalReceiveStatus.InvalidBatch;
        }

        private static int TakeJournalPayloadBytes(
            RuntimeCommandJournalBatch batch)
        {
            var result = 0;
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                result = checked(
                    result
                    + batch.Entries[i].EncodedCommand.PayloadBytes);
            }

            return result;
        }

        private static void ValidatePreparedStage(
            RuntimeReplicaBaselineStage stage,
            in RuntimeClientBaselineEnvelope envelope)
        {
            if (stage.StoreReference != envelope.Store
                || stage.BaselineId != envelope.BaselineId
                || stage.StoreRevision != envelope.StoreRevision)
            {
                throw new InvalidOperationException("Prepared baseline stage does not match its logical envelope.");
            }
        }

        private void SetReplicaReady(bool ready)
        {
            if (ready && !IsCurrent)
                return;
            if (!ready)
                ClearTickInputs();
            if (_initialPublicationComplete == ready && _context.Execution.IsReplicaReady == ready)
                return;
            Trace(
                $"Replica readiness {_initialPublicationComplete}->{ready}; "
                + $"executionContextReady={_context.Execution.IsReplicaReady}, "
                + $"baselinePublished={_baselineGroupPublished}, journalObserved={_journalCatchupObserved}.");
            _initialPublicationComplete = ready;
            if (!_context.Session.IsDisposed && (IsCurrent || !ready && (_context.Session.CurrentLife == null || ReferenceEquals(_context.Session.CurrentLife, _context.Life))))
                _context.Execution.SetReplicaReady(ready);
            if (!ready || IsCurrent)
                ReplicaReadyChanged?.Invoke(ready);
        }

        private static void Trace(string message)
        {
            Debug.Log(
                $"[NETTRACE][RuntimeClientCore][t={Time.realtimeSinceStartupAsDouble:F3}] {message}");
        }

        private bool AcceptInitialCheckpointBoundary(in RuntimeBaselineChunk chunk)
        {
            var boundary = TakeCheckpointBoundary(chunk);
            var requiresCheckpointBoundary =
                _context.JournalSubscriptionScope != null
                && _context.JournalSubscriptionScope.Contains(
                    chunk.Store.StoreId);
            if (boundary.HasValue
                != requiresCheckpointBoundary)
            {
                return false;
            }
            if (!requiresCheckpointBoundary)
            {
                return true;
            }

            if (!_initialCheckpointBoundaryObserved)
            {
                _initialCheckpointBoundary = boundary;
                _initialCheckpointBoundaryObserved = true;
                return true;
            }

            return CheckpointBoundariesEqual(_initialCheckpointBoundary, boundary);
        }

        private static RuntimeCheckpointBoundary? TakeCheckpointBoundary(
            in RuntimeBaselineChunk chunk)
        {
            if (string.IsNullOrEmpty(chunk.CheckpointGroupId))
            {
                return null;
            }

            return new RuntimeCheckpointBoundary(
                chunk.CheckpointGroupId,
                chunk.CompletedTick,
                chunk.JournalCursor,
                chunk.CheckpointHash);
        }

        private static RuntimeCheckpointBoundary TakeCheckpointBoundary(
            in RuntimeCheckpointChunk chunk)
        {
            return new RuntimeCheckpointBoundary(
                chunk.CheckpointGroupId,
                chunk.CompletedTick,
                chunk.JournalCursor,
                chunk.CheckpointHash);
        }

        private static bool CheckpointBoundariesEqual(
            RuntimeCheckpointBoundary? left,
            RuntimeCheckpointBoundary? right)
        {
            if (!left.HasValue || !right.HasValue)
            {
                return left.HasValue == right.HasValue;
            }

            return string.Equals(
                       left.Value.GroupId,
                       right.Value.GroupId,
                       StringComparison.Ordinal)
                   && left.Value.CompletedTick == right.Value.CompletedTick
                   && left.Value.JournalCursor == right.Value.JournalCursor
                   && string.Equals(
                       left.Value.CheckpointHash,
                       right.Value.CheckpointHash,
                       StringComparison.Ordinal);
        }

        private static RuntimeClientReceiveResult Accepted(RuntimeClientReceiveResultKind kind)
        {
            return new RuntimeClientReceiveResult(kind, RuntimeProtocolRejectCode.None, 0, 0);
        }

        private static RuntimeClientReceiveResult Rejected(RuntimeProtocolRejectCode code)
        {
            return new RuntimeClientReceiveResult(RuntimeClientReceiveResultKind.Rejected, code, 0, 0);
        }

        private void ThrowIfDisposed()
        {
            if (!IsCurrent)
                throw new ObjectDisposedException(nameof(RuntimeProtocolClientCoordinator));
        }

        private class InitialStoreState
        {
            public readonly NetStoreRef Store;
            public readonly RuntimeBaselineChunkAssembler Assembler = new();
            public readonly List<RuntimeClientDeltaEnvelope> PendingDeltas = new();
            public RuntimeClientBaselineEnvelope Envelope;
            public RuntimeReplicaBaselineStage Stage;
            public RuntimeClientLogicalEnvelopeReceiver Receiver;
            public int PendingDeltaBytes;
            public double StartedAt;
            public bool HasStarted;
            public bool IsComplete;
            public bool ResyncRequested;
            public bool ApplyToStaging;
            public ulong LastBaselineId;

            public InitialStoreState(NetStoreRef store)
            {
                Store = store;
            }

            public void ResetForReplacement()
            {
                Assembler.Reset();
                Envelope = default;
                Stage = null;
                Receiver = null;
                PendingDeltas.Clear();
                PendingDeltaBytes = 0;
                StartedAt = 0;
                HasStarted = false;
                IsComplete = false;
                ResyncRequested = false;
                ApplyToStaging = false;
            }
        }
    }

    public class RuntimeCoherentClientReceiverRegistration
    {
        public readonly RuntimeCoherentSampleReceiver Receiver;
        public readonly IReadOnlyList<RuntimeTickInputOutbox> Inputs;
        public readonly Action<RuntimeCoherentDecodedProof> Decoded;
        public readonly Action<RuntimeCoherentAppliedProof> Applied;
        public readonly Action Retired;
        public readonly Action<RuntimeCoherentSampleRecoveryRequest> Recovery;

        public RuntimeCoherentClientReceiverRegistration(RuntimeCoherentSampleReceiver receiver, Action<RuntimeCoherentDecodedProof> decoded, Action<RuntimeCoherentAppliedProof> applied, Action retired, Action<RuntimeCoherentSampleRecoveryRequest> recovery)
        {
            Receiver = receiver;
            var inputs = new RuntimeTickInputOutbox[receiver.Inputs.Count];
            for (var i = 0; i < inputs.Length; i++)
            {
                inputs[i] = receiver.Inputs[i];
            }
            Inputs = Array.AsReadOnly(inputs);
            Decoded = decoded;
            Applied = applied;
            Retired = retired;
            Recovery = recovery;
        }
    }

    public readonly struct RtStateStreamFrameData
    {
        public readonly ulong SessionId;
        public readonly NetStoreRef Store;
        public readonly uint StreamTypeId;
        public readonly uint Sequence;
        public readonly uint SimulationTick;
        public readonly byte[] Payload;

        public RtStateStreamFrameData(
            ulong sessionId,
            NetStoreRef store,
            uint streamTypeId,
            uint sequence,
            uint simulationTick,
            byte[] payload)
        {
            SessionId = sessionId;
            Store = store;
            StreamTypeId = streamTypeId;
            Sequence = sequence;
            SimulationTick = simulationTick;
            Payload = payload;
        }
    }
}
