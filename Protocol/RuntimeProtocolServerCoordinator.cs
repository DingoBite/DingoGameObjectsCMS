using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Stores;
using DingoGameObjectsCMS.Transport;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public class RuntimeProtocolServerOutput
    {
        public readonly Action<int, RuntimeSessionManifestSnapshot> Manifest;
        public readonly Action<int, RuntimeProtocolRejectCode, string> Reject;
        public readonly Action<int, RuntimeBaselineChunk> BaselineChunk;
        public readonly Action<int, RuntimeClientDeltaEnvelope> Delta;
        public readonly Action<int, RuntimeCommandResult> CommandResult;
        public readonly Action<int, RtStateStreamFrameData> StateStream;
        internal Func<int, RtStateStreamFrameData, RuntimeTransportSendResult> TrySendStateStream { get; set; }
        public readonly Action<int, RuntimeCommandJournalBatch> JournalBatch;
        public readonly Action<int, RuntimeCheckpointChunk> CheckpointChunk;
        public readonly RuntimeReliableDeltaTransportBudgetCheck ReliableDeltaFitsTransport;
        public readonly RuntimeBaselineChunkPayloadBudget BaselineChunkPayloadBytes;
        public readonly Func<int, RuntimeSessionManifestSnapshot, RuntimeSessionHandshakeResult> ValidateManifest;
        public readonly Func<RuntimeCommandJournalBatch, bool> JournalBatchFitsTransport;
        public readonly Action<int, ulong, RuntimeInputReceipt> InputReceipt;
        public readonly Action<int, ulong, RuntimeCommandResult> SessionCommandResult;
        public readonly Action<int, ulong, RuntimeCommandEnvelope> ServerCommand;
        public readonly RuntimeCommandTransportBudgetCheck ServerCommandFitsTransport;
        public readonly Action<int, RuntimeTickInputOwnershipAck> TickInputOwnership;
        public readonly Action<int, RuntimeTickInputReceiptEnvelope> TickInputReceipt;
        public readonly Action<int, RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> TickInputRetired;
        public readonly Action<int, RuntimeCoherentSampleFragment> CoherentSampleFragment;
        public readonly Func<int, int> CoherentSamplePayloadBytes;
        public readonly Action<int, RuntimeCoherentStreamIdentity, RuntimeCoherentSampleRetirementReason> CoherentSampleRetired;
        public readonly Action<int, RuntimeCoherentSampleRetirement> CoherentSampleRetirement;
        public readonly Func<int, ulong, bool> AdmitParticipant;

        public RuntimeProtocolServerOutput(
            Action<int, RuntimeSessionManifestSnapshot> manifest,
            Action<int, RuntimeProtocolRejectCode, string> reject,
            Action<int, RuntimeBaselineChunk> baselineChunk,
            Action<int, RuntimeClientDeltaEnvelope> delta,
            Action<int, RuntimeCommandResult> commandResult,
            RuntimeReliableDeltaTransportBudgetCheck reliableDeltaFitsTransport,
            RuntimeBaselineChunkPayloadBudget baselineChunkPayloadBytes,
            Action<int, RtStateStreamFrameData> stateStream = null,
            Action<int, RuntimeCommandJournalBatch> journalBatch = null,
            Action<int, RuntimeCheckpointChunk> checkpointChunk = null,
            Func<int, RuntimeSessionManifestSnapshot, RuntimeSessionHandshakeResult> validateManifest = null,
            Func<RuntimeCommandJournalBatch, bool> journalBatchFitsTransport = null,
            Action<int, ulong, RuntimeInputReceipt> inputReceipt = null,
            Action<int, ulong, RuntimeCommandResult> sessionCommandResult = null,
            Action<int, ulong, RuntimeCommandEnvelope> serverCommand = null,
            RuntimeCommandTransportBudgetCheck serverCommandFitsTransport = null,
            Action<int, RuntimeTickInputOwnershipAck> tickInputOwnership = null,
            Action<int, RuntimeTickInputReceiptEnvelope> tickInputReceipt = null,
            Action<int, RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> tickInputRetired = null,
            Action<int, RuntimeCoherentSampleFragment> coherentSampleFragment = null,
            Func<int, int> coherentSamplePayloadBytes = null,
            Action<int, RuntimeCoherentStreamIdentity, RuntimeCoherentSampleRetirementReason> coherentSampleRetired = null,
            Action<int, RuntimeCoherentSampleRetirement> coherentSampleRetirement = null,
            Func<int, ulong, bool> admitParticipant = null)
        {
            Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            Reject = reject ?? throw new ArgumentNullException(nameof(reject));
            BaselineChunk = baselineChunk ?? throw new ArgumentNullException(nameof(baselineChunk));
            Delta = delta ?? throw new ArgumentNullException(nameof(delta));
            CommandResult = commandResult ?? throw new ArgumentNullException(nameof(commandResult));
            ReliableDeltaFitsTransport = reliableDeltaFitsTransport
                                         ?? throw new ArgumentNullException(nameof(reliableDeltaFitsTransport));
            StateStream = stateStream ?? ((connectionId, value) => { });
            JournalBatch = journalBatch;
            CheckpointChunk = checkpointChunk;
            ValidateManifest = validateManifest;
            JournalBatchFitsTransport = journalBatchFitsTransport ?? (_ => true);
            InputReceipt = inputReceipt;
            SessionCommandResult = sessionCommandResult;
            ServerCommand = serverCommand;
            ServerCommandFitsTransport = serverCommandFitsTransport;
            TickInputOwnership = tickInputOwnership;
            TickInputReceipt = tickInputReceipt;
            TickInputRetired = tickInputRetired;
            CoherentSampleFragment = coherentSampleFragment;
            CoherentSamplePayloadBytes = coherentSamplePayloadBytes;
            CoherentSampleRetired = coherentSampleRetired;
            CoherentSampleRetirement = coherentSampleRetirement;
            AdmitParticipant = admitParticipant;
            BaselineChunkPayloadBytes = baselineChunkPayloadBytes
                                        ?? throw new ArgumentNullException(
                                            nameof(baselineChunkPayloadBytes));
        }
    }

    public class RuntimeProtocolServerCoordinator : IDisposable
    {
        private const int DEFAULT_JOURNAL_REVISIONS = 1_024;
        private const long DEFAULT_JOURNAL_BYTES = 16L * 1024L * 1024L;

        private readonly RuntimeProtocolContext _context;
        private readonly RuntimeProtocolServerOutput _output;
        private readonly RuntimeServerStoreProjection _projection;
        private readonly RuntimeStoreBaselineCodec _baselineCodec;
        private readonly RuntimeStoreDeltaCodec _deltaCodec;
        private readonly RuntimeStateStreamFrameCodec _stateStreamCodec = new();
        private readonly RuntimeNetworkTelemetry _telemetry;
        private readonly Dictionary<int, ConnectionState> _connections = new();
        private readonly HashSet<int> _closingConnections = new();
        private readonly Dictionary<NetStoreRef, StoreState> _stores = new();
        private readonly Func<ulong> _allocateSessionId;
        private ulong _nextSessionId;
        private bool _disposed;
        private bool _sessionInvalidated;
        private bool _serverCommandPublicationInProgress;

        private bool HasCurrentLife => !_disposed && _context.IsCurrent;
        public int ConnectionCount => _connections.Count;
        public bool IsSessionInvalidated => _sessionInvalidated;
        public RuntimeNetworkTelemetry Telemetry => _telemetry;
        public event Action<int, ulong> ConnectionReady;
        public event Action<int> ConnectionInvalidated;
        public event Action<int, NetStoreRef, RuntimeConnectionStoreReplicationState> BaselineStarted;
        public event Action<int> ConnectionRemoved;
        public event Action<RuntimeInputReceipt> InputReceiptReceived;

        public RuntimeProtocolServerCoordinator(
            RuntimeProtocolContext context,
            RuntimeProtocolServerOutput output,
            ulong firstSessionId = 1,
            RuntimeNetworkTelemetry telemetry = null,
            Func<ulong> allocateSessionId = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            if (context.ManifestTemplate == null)
                throw new InvalidOperationException("Protocol server requires an authoritative manifest template.");
            if (context.Inputs != null && output.InputReceipt == null)
                throw new InvalidOperationException("Input processing requires a protocol receipt output.");
            if (context.TickInputs != null && (output.TickInputOwnership == null || output.TickInputReceipt == null || output.TickInputRetired == null))
                throw new InvalidOperationException("Tick Input processing requires ownership, final receipt and retirement outputs.");
            if ((context.ManifestTemplate.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.CoherentSamples) != 0 && (output.CoherentSampleFragment == null || output.CoherentSamplePayloadBytes == null || output.CoherentSampleRetired == null || output.CoherentSampleRetirement == null))
                throw new InvalidOperationException("Coherent sample delivery requires fragment, transport budget, stream and sample retirement outputs.");
            if (firstSessionId == 0)
                throw new ArgumentOutOfRangeException(nameof(firstSessionId));

            _nextSessionId = firstSessionId;
            _allocateSessionId = allocateSessionId;
            _telemetry = telemetry ?? new RuntimeNetworkTelemetry();
            _projection = new RuntimeServerStoreProjection(context);
            _baselineCodec = new RuntimeStoreBaselineCodec(context.PatchCodecs);
            _deltaCodec = new RuntimeStoreDeltaCodec(context.PatchCodecs);
            if (!context.IsCurrent)
                throw new InvalidOperationException("Cannot attach a protocol server to an inactive runtime life.");
            var hasCheckpointProvider = HasCheckpointProvider(context);
            if (hasCheckpointProvider)
            {
                if (_output.JournalBatch == null)
                {
                    throw new InvalidOperationException(
                        "Checkpoint journal transport requires a server journal output.");
                }
                if (context.RecoveryCheckpointProvider != null
                    && _output.CheckpointChunk == null)
                {
                    throw new InvalidOperationException(
                        "Recovery checkpoint transport requires a server checkpoint chunk output.");
                }

            }
            var manifestStores = context.GetManifestStores();
            for (var i = 0; i < manifestStores.Count; i++)
            {
                var storeReference = manifestStores[i];
                var store = context.GetRequiredAuthoritativeStore(storeReference);
                var journal = new RuntimeStoreRevisionJournal(
                    store.Id,
                    store.Realm,
                    store.StoreGeneration,
                    store.StoreRevision,
                    new RuntimeStoreRevisionJournalLimits(DEFAULT_JOURNAL_REVISIONS, DEFAULT_JOURNAL_BYTES));
                var state = new StoreState(storeReference, store, journal);
                state.BatchHandler = batch => OnCommittedBatch(state, batch);
                _stores.Add(storeReference, state);
            }
            if (context.Life != null && !context.Life.TryAddResource(this))
                throw new InvalidOperationException("Cannot attach a protocol server to an inactive runtime life.");
            if (hasCheckpointProvider)
                context.CommandsBus.Journal.EntryRecorded += OnJournalEntryRecorded;
            foreach (var state in _stores.Values)
            {
                state.Store.CommittedBatch += state.BatchHandler;
            }
            _context.Stores.StoreLifecycleChanged += OnStoreLifecycleChanged;
            if (context.TickInputs != null)
                context.TickInputs.BindingRetired += OnTickInputBindingRetired;
        }

        public void AddConnection(int connectionId)
        {
            ThrowIfDisposed();
            if (_closingConnections.Contains(connectionId))
                throw new InvalidOperationException("A connection identity cannot be reused during its previous owner's retirement callbacks.");
            if (!_connections.TryAdd(connectionId, new ConnectionState()))
                throw new InvalidOperationException($"Protocol connection {connectionId} is already registered.");
        }

        public void RemoveConnection(int connectionId)
        {
            if (!_connections.Remove(connectionId, out var connection))
                return;
            var ownsClose = _closingConnections.Add(connectionId);
            connection.LiveCommandsReady = false;
            try
            {
                _telemetry.RemoveConnection(connectionId);
                _context.CommandRegistry?.RemoveConnection(connectionId);
                _context.Inputs?.RemoveConnection(connectionId);
                _context.TypedCommands?.RemoveConnection(connectionId);
                _context.TickInputs?.RemoveConnection(connectionId);
                ClearCoherentSampleSenders(connection, RuntimeCoherentSampleRetirementReason.SessionChanged);
            }
            finally
            {
                if (ownsClose)
                    _closingConnections.Remove(connectionId);
            }
            ConnectionRemoved?.Invoke(connectionId);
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

        public bool TryGetConnectionStoreState(
            int connectionId,
            in NetStoreRef store,
            out RuntimeConnectionStoreReplicationState state)
        {
            state = null;
            if (!_connections.TryGetValue(connectionId, out var connection)
                || connection.Handshake?.CanCreateReplica != true
                || !connection.Stores.TryGetValue(store, out var connectionStore))
            {
                return false;
            }

            state = connectionStore.Replication;
            return true;
        }

        public IReadOnlyList<RuntimeReadyConnection> GetReadyConnections()
        {
            var result = new List<RuntimeReadyConnection>();
            foreach (var pair in _connections)
            {
                if (pair.Value.LiveCommandsReady && pair.Value.Handshake?.CanCreateReplica == true)
                    result.Add(new RuntimeReadyConnection(pair.Key, pair.Value.Handshake.SessionId));
            }
            result.Sort((left, right) => left.ConnectionId.CompareTo(right.ConnectionId));
            return Array.AsReadOnly(result.ToArray());
        }

        public RuntimeSessionHandshakeResult ReceiveHello(
            int connectionId,
            in RuntimeSessionDescriptor descriptor,
            ulong clientNonce)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            if (connection.Handshake != null)
                return Reject(connectionId, RuntimeProtocolRejectCode.InvalidEnvelope, "Connection already sent a protocol hello.");

            var sessionId = TakeSessionId();
            connection.Handshake = new RuntimeSessionServerHandshake(sessionId, _context.ManifestTemplate);
            var result = connection.Handshake.ReceiveHello(descriptor, clientNonce, _output.ValidateManifest == null ? null : manifest => _output.ValidateManifest(connectionId, manifest));
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended while preparing its session manifest.");
            if (!result.Accepted)
            {
                _output.Reject(connectionId, result.RejectCode, result.Detail);
                return result;
            }

            _output.Manifest(connectionId, connection.Handshake.Manifest);
            return result;
        }

        public RuntimeSessionHandshakeResult ReceiveReady(int connectionId, ulong sessionId, bool sharesAuthority = false)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            if (connection.Handshake == null)
                return Reject(connectionId, RuntimeProtocolRejectCode.InvalidEnvelope, "Ready arrived before protocol hello.");

            var result = connection.Handshake.ReceiveReady(sessionId);
            if (!result.Accepted)
            {
                _output.Reject(connectionId, result.RejectCode, result.Detail);
                return result;
            }

            if (sharesAuthority)
            {
                var admitted = Admit(connectionId, sessionId, connection);
                if (admitted.Accepted)
                {
                    connection.LiveCommandsReady = true;
                    ConnectionReady?.Invoke(connectionId, sessionId);
                }
                return admitted;
            }

            RuntimeRecoveryCheckpoint recoveryCheckpoint;
            var checkpointBoundary =
                TakeProvidedCheckpoint(out recoveryCheckpoint);
            if (HasCheckpointProvider(_context))
            {
                if (!checkpointBoundary.HasValue)
                {
                    return RejectReady(connectionId, connection,
                        RuntimeProtocolRejectCode.SessionNotReady,
                        "No completed checkpoint is available for journal recovery.");
                }

                var read = _context.CommandsBus.Journal.ReadAfter(
                    checkpointBoundary.Value.GroupId,
                    checkpointBoundary.Value.JournalCursor);
                if (!read.Succeeded)
                {
                    return RejectReady(connectionId, connection,
                        RuntimeProtocolRejectCode.SessionNotReady,
                        $"Checkpoint journal recovery is unavailable: {read.Status}.");
                }
                if (!_context.CommandsBus.Journal.TryGetWindow(
                        checkpointBoundary.Value.GroupId,
                        out var window)
                    || !window.Scope.Equals(
                        _context.JournalSubscriptionScope))
                {
                    return RejectReady(connectionId, connection,
                        RuntimeProtocolRejectCode.InvalidManifest,
                        "Checkpoint journal window scope does not exactly match the protocol subscription scope.");
                }
            }

            var admission = Admit(connectionId, sessionId, connection);
            if (!admission.Accepted)
                return admission;

            connection.CheckpointBoundary = checkpointBoundary;
            connection.RecoveryCheckpoint = recoveryCheckpoint;
            connection.JournalSendCursor =
                checkpointBoundary?.JournalCursor ?? 0;

            var frozenBaselines = new List<RuntimeActiveBaselineTransfer>(_stores.Count);
            foreach (var pair in new List<KeyValuePair<NetStoreRef, StoreState>>(_stores))
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended while preparing its baseline.");
                var storeState = new ConnectionStoreState(
                    new RuntimeConnectionStoreReplicationState(pair.Key, pair.Value.Store.StoreRevision));
                connection.Stores.Add(pair.Key, storeState);
                frozenBaselines.Add(PrepareBaseline(connectionId, connection, pair.Value, storeState));
            }
            ValidateFrozenBaselines(frozenBaselines);
            for (var index = 0; index < frozenBaselines.Count; index++)
            {
                PublishPreparedBaseline(connectionId, connection, frozenBaselines[index]);
            }
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended while preparing its baseline.");
            if (checkpointBoundary.HasValue)
            {
                if (recoveryCheckpoint != null)
                {
                    SendCheckpoint(
                        connectionId,
                        connection,
                        recoveryCheckpoint);
                }
                SendJournalCatchup(
                    connectionId,
                    connection,
                    forceMarker: true);
            }

            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended while publishing its baseline.");
            connection.LiveCommandsReady = true;
            ConnectionReady?.Invoke(connectionId, sessionId);

            return result;
        }

        private RuntimeSessionHandshakeResult Admit(int connectionId, ulong sessionId, ConnectionState connection)
        {
            bool Current() => HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection) && connection.Handshake?.CanCreateReplica == true && connection.Handshake.SessionId == sessionId;
            if (!Current())
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended before participant admission.");
            var accepted = false;
            try
            {
                accepted = _output.AdmitParticipant?.Invoke(connectionId, sessionId) ?? true;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            if (!Current())
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection ended during participant admission.");
            return accepted ? RuntimeSessionHandshakeResult.Success()
                : RejectReady(connectionId, connection, RuntimeProtocolRejectCode.SessionNotReady, "The session owner denied participant admission.");
        }

        private RuntimeSessionHandshakeResult RejectReady(int connectionId, ConnectionState connection, RuntimeProtocolRejectCode code, string detail)
        {
            connection.Handshake.ReceiveReject(code, detail);
            return Reject(connectionId, code, detail);
        }

        public RuntimeSessionHandshakeResult SendStateStream(int connectionId, in RtStateStreamFrameData value)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            var resolution = ResolveStateStreamSend(
                connection,
                value.SessionId,
                value.Store,
                value.StreamTypeId,
                out var storeState,
                out var profile);
            if (!resolution.Accepted)
                return resolution;
            if (value.Payload == null || value.Payload.Length == 0 || value.Payload.Length > RuntimeStateStreamProtocol.MAX_PAYLOAD_BYTES)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidEnvelope, "State stream payload size is invalid.");

            RuntimeStateStreamFrame frame;
            try
            {
                frame = DecodeStateStreamPayload(value.Payload);
            }
            catch (Exception exception) when (exception is FormatException || exception is ArgumentException)
            {
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidEnvelope, exception.Message);
            }
            if (frame == null
                || frame.Store != value.Store
                || frame.StreamTypeId != value.StreamTypeId
                || frame.Sequence != value.Sequence
                || frame.SimulationTick != value.SimulationTick)
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    "State stream wire header does not match its packed payload.");
            }

            var validation = ValidateStateStreamFrame(value.Store, storeState, profile, frame);
            return validation.Accepted
                ? PublishStateStream(connectionId, value)
                : validation;
        }

        public RuntimeSessionHandshakeResult SendStateStream(
            int connectionId,
            RuntimeStateStreamFrame frame)
        {
            ThrowIfDisposed();
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            var connection = GetConnection(connectionId);
            var sessionId = connection.Handshake?.SessionId ?? 0;
            var resolution = ResolveStateStreamSend(
                connection,
                sessionId,
                frame.Store,
                frame.StreamTypeId,
                out var storeState,
                out var profile);
            if (!resolution.Accepted)
                return resolution;

            var encodeMeasure = RuntimeNetworkEncodeMeasure.Begin();
            RuntimeSessionHandshakeResult validation;
            byte[] payload = null;
            try
            {
                validation = ValidateStateStreamFrame(frame.Store, storeState, profile, frame);
                if (validation.Accepted)
                    payload = EncodeStateStreamFrame(frame);
            }
            catch (Exception exception) when (exception is FormatException
                                              || exception is ArgumentException
                                              || exception is InvalidOperationException
                                              || exception is OverflowException)
            {
                validation = RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    exception.Message);
            }
            finally
            {
                _telemetry.RecordEncode(
                    RuntimeNetworkStreamKey.HotState(frame.StreamTypeId),
                    encodeMeasure.Complete());
            }

            if (!validation.Accepted)
                return validation;
            if (payload == null || payload.Length == 0 || payload.Length > RuntimeStateStreamProtocol.MAX_PAYLOAD_BYTES)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.InvalidEnvelope, "State stream payload size is invalid.");

            return PublishStateStream(connectionId, new RtStateStreamFrameData(
                sessionId,
                frame.Store,
                frame.StreamTypeId,
                frame.Sequence,
                frame.SimulationTick,
                payload));
        }

        public RuntimeSessionHandshakeResult ReceiveAck(int connectionId, in RtStoreAckData ack)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            var authorization = Authorize(connection, ack.SessionId, ack.Store);
            if (!authorization.Accepted)
                return Reject(connectionId, authorization.RejectCode, authorization.Detail);
            if (!connection.Stores.TryGetValue(ack.Store, out var storeState))
                return Reject(connectionId, RuntimeProtocolRejectCode.InvalidStore, $"ACK references unknown store '{ack.Store}'.");

            var result = storeState.Replication.Acknowledge(ack.BaselineId, ack.DeliverySequence);
            // Rebaselining can overtake an ACK already travelling from the client.
            // The superseded baseline must not acknowledge the new queue or disconnect
            // a valid peer; Acknowledge leaves replication state untouched in this case.
            if (result == RuntimeConnectionAckResult.Accepted
                || result == RuntimeConnectionAckResult.Duplicate
                || result == RuntimeConnectionAckResult.Stale
                || result == RuntimeConnectionAckResult.StaleBaseline)
            {
                _telemetry.ObserveConnectionStore(connectionId, storeState.Replication);
                return RuntimeSessionHandshakeResult.Success();
            }

            return Reject(connectionId, RuntimeProtocolRejectCode.InvalidEnvelope, $"Rejected ACK: {result}.");
        }

        public RuntimeSessionHandshakeResult ReceiveResync(int connectionId, in RtStoreResyncData request)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            var authorization = Authorize(connection, request.SessionId, request.Store);
            if (!authorization.Accepted)
                return Reject(connectionId, authorization.RejectCode, authorization.Detail);
            if (!connection.Stores.TryGetValue(request.Store, out var connectionStore)
                || !_stores.TryGetValue(request.Store, out var storeState))
            {
                return Reject(connectionId, RuntimeProtocolRejectCode.InvalidStore, $"Resync references unknown store '{request.Store}'.");
            }

            _telemetry.RecordResync();

            if (request.BaselineId == connectionStore.Replication.BaselineId)
            {
                var activeBaseline = connectionStore.Replication.ActiveBaseline;
                if (activeBaseline != null
                    && request.ExpectedDeliverySequence == activeBaseline.DeliverySequence)
                {
                    SendBaselineChunks(connectionId, connection, activeBaseline);
                    return RuntimeSessionHandshakeResult.Success();
                }

                if (connectionStore.Replication.TryGetPendingReliableEnvelope(request.ExpectedDeliverySequence, out var pending)
                    && pending.PayloadBytes > 0)
                {
                    SendDelta(connectionId, connection, request.Store, pending);
                    return RuntimeSessionHandshakeResult.Success();
                }
            }

            BeginBaseline(connectionId, connection, storeState, connectionStore);
            return RuntimeSessionHandshakeResult.Success();
        }

        public RuntimeSessionHandshakeResult ReceiveJournalResync(
            int connectionId,
            in RtCommandJournalResyncData request)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            if (connection.Handshake?.CanCreateReplica != true
                || request.SessionId != connection.Handshake.SessionId
                || !connection.CheckpointBoundary.HasValue)
            {
                return Reject(
                    connectionId,
                    RuntimeProtocolRejectCode.SessionNotReady,
                    "Journal resync references a session without an active checkpoint boundary.");
            }

            var boundary = connection.CheckpointBoundary.Value;
            if (!string.Equals(
                    request.CheckpointGroupId,
                    boundary.GroupId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    request.CheckpointHash,
                    boundary.CheckpointHash,
                    StringComparison.Ordinal)
                || request.ExpectedCursor < boundary.JournalCursor
                || request.ExpectedCursor > _context.CommandsBus.Journal.Cursor)
            {
                return Reject(
                    connectionId,
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    "Journal resync checkpoint identity or cursor is invalid.");
            }

            if (request.ForceCheckpointBaseline)
            {
                var nextBoundary = TakeProvidedCheckpoint(
                    out var nextRecoveryCheckpoint);
                if (!nextBoundary.HasValue
                    || nextBoundary.Value.JournalCursor
                        != _context.CommandsBus.Journal.Cursor)
                {
                    return Reject(
                        connectionId,
                        RuntimeProtocolRejectCode.SessionNotReady,
                        "Journal apply failure requires a new checkpoint at the current journal cursor.");
                }

                SendCheckpointBaselineGroup(
                    connectionId,
                    connection,
                    nextBoundary.Value,
                    nextRecoveryCheckpoint);
                return RuntimeSessionHandshakeResult.Success();
            }

            connection.JournalSendCursor = request.ExpectedCursor;
            try
            {
                SendJournalCatchup(
                    connectionId,
                    connection,
                    forceMarker: true);
                return RuntimeSessionHandshakeResult.Success();
            }
            catch (Exception exception)
            {
                var failureDetail = exception.Message;
                var nextBoundary = TakeProvidedCheckpoint(
                    out var nextRecoveryCheckpoint);
                if (nextBoundary.HasValue
                    && nextBoundary.Value.JournalCursor
                    > request.ExpectedCursor)
                {
                    try
                    {
                        SendCheckpointBaselineGroup(
                            connectionId,
                            connection,
                            nextBoundary.Value,
                            nextRecoveryCheckpoint);
                        return RuntimeSessionHandshakeResult.Success();
                    }
                    catch (Exception fallbackException)
                    {
                        failureDetail =
                            $"{failureDetail}; checkpoint fallback failed: {fallbackException.Message}";
                    }
                }

                return Reject(
                    connectionId,
                    RuntimeProtocolRejectCode.SessionNotReady,
                    $"Journal recovery window is unavailable: {failureDetail}");
            }
        }

        private void SendCheckpointBaselineGroup(
            int connectionId,
            ConnectionState connection,
            in RuntimeCheckpointBoundary boundary,
            RuntimeRecoveryCheckpoint recoveryCheckpoint)
        {
            connection.CheckpointBoundary = boundary;
            connection.RecoveryCheckpoint = recoveryCheckpoint;
            connection.JournalSendCursor =
                boundary.JournalCursor;
            var frozenBaselines = new List<RuntimeActiveBaselineTransfer>(_stores.Count);
            foreach (var pair in new List<KeyValuePair<NetStoreRef, StoreState>>(_stores))
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return;
                if (!connection.Stores.TryGetValue(
                        pair.Key,
                        out var connectionStore))
                {
                    throw new InvalidOperationException(
                        $"Journal recovery group is missing store '{pair.Key}'.");
                }

                frozenBaselines.Add(PrepareBaseline(
                    connectionId,
                    connection,
                    pair.Value,
                    connectionStore));
            }

            ValidateFrozenBaselines(frozenBaselines);
            for (var index = 0; index < frozenBaselines.Count; index++)
            {
                PublishPreparedBaseline(connectionId, connection, frozenBaselines[index]);
            }

            if (recoveryCheckpoint != null)
            {
                SendCheckpoint(
                    connectionId,
                    connection,
                    recoveryCheckpoint);
            }

            SendJournalCatchup(
                connectionId,
                connection,
                forceMarker: true);
        }

        public RuntimeCommandResult ReceiveCommand(int connectionId, in RuntimeCommandEnvelope envelope, double nowSeconds)
        {
            return ReceiveCommand(connectionId, GetConnection(connectionId).Handshake?.SessionId ?? 0, envelope, nowSeconds);
        }

        public RuntimeCommandResult ReceiveCommand(int connectionId, ulong sessionId, in RuntimeCommandEnvelope envelope, double nowSeconds)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            bool Current() => HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection) && connection.LiveCommandsReady && connection.Handshake?.CanCreateReplica == true && sessionId != 0 && connection.Handshake.SessionId == sessionId;
            if (!Current())
                return ReplyCommand(connectionId, sessionId, new RuntimeCommandResult(envelope.ClientSequence, RuntimeCommandRejectCode.SessionNotReady));

            if (connection.CommandReplays != null && connection.CommandReplays.TryGet(envelope, out var replay))
                return ReplyCommand(connectionId, sessionId, replay);

            if (_context.CommandRegistry == null && _context.TypedCommands == null)
                return ReplyCommand(connectionId, sessionId, new RuntimeCommandResult(envelope.ClientSequence, RuntimeCommandRejectCode.UnknownCommand));

            var track = envelope.ClientSequence != 0 && (envelope.Payload?.Length ?? 0) <= RuntimeCommandSchemaRegistry.MAX_COMMAND_PAYLOAD_BYTES;
            var pending = track ? new RuntimeCommandReplayEntry(envelope) : default;
            var authority = new RuntimeCommandAuthority(connectionId, true, generation => AllowsGeneration(connection, generation), objectMembershipValidator: target => IsAcknowledged(connection, target));
            var result = _context.TypedCommands != null ? _context.TypedCommands.Receive(envelope, authority, nowSeconds, Current) : _context.CommandRegistry.Dispatch(envelope, authority, nowSeconds);
            if (Current())
            {
                if (track && result.RejectCode is not (RuntimeCommandRejectCode.InvalidSequence or RuntimeCommandRejectCode.SessionNotReady))
                {
                    connection.CommandReplays ??= new RuntimeCommandReplayWindow();
                    connection.CommandReplays.Add(pending.WithResult(result));
                }
                ReplyCommand(connectionId, sessionId, result);
            }
            return result;
        }

        private RuntimeCommandResult ReplyCommand(int connectionId, ulong sessionId, RuntimeCommandResult result)
        {
            if (_output.SessionCommandResult != null)
                _output.SessionCommandResult(connectionId, sessionId, result);
            else
                _output.CommandResult(connectionId, result);
            return result;
        }

        public int SendServerCommand(GameRuntimeCommand command, uint expectedGeneration, IReadOnlyList<int> recipients)
        {
            if (_serverCommandPublicationInProgress)
                return 0;
            _serverCommandPublicationInProgress = true;
            try
            {
                return SendServerCommandCore(command, expectedGeneration, recipients);
            }
            finally
            {
                _serverCommandPublicationInProgress = false;
            }
        }

        private int SendServerCommandCore(GameRuntimeCommand command, uint expectedGeneration, IReadOnlyList<int> recipients)
        {
            if (!HasCurrentLife || _sessionInvalidated || _context.ServerCommandSchema == null || _output.ServerCommand == null || recipients == null)
                return 0;
            var ready = new List<(int Id, ConnectionState State, ulong Session)>();
            var seen = new HashSet<int>();
            foreach (var id in recipients)
            {
                if (seen.Add(id) && _connections.TryGetValue(id, out var connection) && connection.LiveCommandsReady && connection.Handshake?.CanCreateReplica == true && AllowsGeneration(connection, expectedGeneration))
                    ready.Add((id, connection, connection.Handshake.SessionId));
            }
            if (ready.Count == 0)
                return 0;
            var payload = _context.ServerCommandSchema.Encode(command, _context.NetworkCodec(StoreRealm.Server), out var type);
            if (payload.Length > RuntimeProtocol.MAX_SERVER_COMMAND_BYTES)
                throw new InvalidOperationException("Server command exceeds the reliable command payload limit.");
            foreach (var target in ready)
            {
                if (target.State.ServerCommandSequence == ulong.MaxValue)
                    throw new InvalidOperationException("Server command sequence is exhausted.");
                var candidate = new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = target.State.ServerCommandSequence + 1, ExpectedStoreGeneration = expectedGeneration, Payload = payload };
                if (_output.ServerCommandFitsTransport?.Invoke(target.Session, candidate) == false)
                    return 0;
            }
            var sent = 0;
            foreach (var target in ready)
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(target.Id, target.State) || !target.State.LiveCommandsReady || target.State.Handshake?.CanCreateReplica != true || target.State.Handshake.SessionId != target.Session || !AllowsGeneration(target.State, expectedGeneration))
                    continue;
                if (target.State.ServerCommandSequence == ulong.MaxValue)
                    throw new InvalidOperationException("Server command sequence is exhausted.");
                var envelope = new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = ++target.State.ServerCommandSequence, ExpectedStoreGeneration = expectedGeneration, Payload = payload };
                _output.ServerCommand(target.Id, target.Session, envelope);
                sent++;
            }
            return sent;
        }

        public bool ReceiveTickInput(int connectionId, RuntimeTickInputPacket packet, double nowSeconds)
        {
            if (!HasCurrentLife || _sessionInvalidated || packet == null || _context.TickInputs == null || !_connections.TryGetValue(connectionId, out var connection))
                return false;
            var binding = packet.Identity.Binding;
            bool IsCurrent() => HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection) && connection.LiveCommandsReady && connection.Handshake?.CanCreateReplica == true && connection.Handshake.SessionId == binding.SessionId;
            if (!IsCurrent() || (connection.Handshake.PeerFeatures & _context.ManifestTemplate.Descriptor.SupportedFeatures & RuntimeProtocolFeatures.TickInput) == 0)
                return false;
            var authority = new RuntimeCommandAuthority(connectionId, true, generation => AllowsGeneration(connection, generation), binding.Actor.Store.StoreGeneration, target => IsAcknowledged(connection, target));
            _context.TickInputs.Receive(packet, authority, nowSeconds, ack =>
            {
                if (IsCurrent())
                    _output.TickInputOwnership(connectionId, ack);
            }, receipt =>
            {
                if (IsCurrent())
                    _output.TickInputReceipt(connectionId, receipt);
            }, IsCurrent);
            return true;
        }

        public bool RegisterCoherentSampleSender(int connectionId, RuntimeCoherentSampleSender sender)
        {
            if (sender == null || sender.IsDisposed || sender.ConnectionId != connectionId || !_connections.TryGetValue(connectionId, out var connection) || !CanUseCoherentSamples(connectionId, connection, sender.Stream.SessionId) || connection.UsedCoherentSampleStreams.Count >= RuntimeProtocol.MAX_PENDING_ENVELOPES || connection.UsedCoherentSampleStreams.Contains(sender.Stream))
                return false;
            if (!ReferenceEquals(sender.Cache.Codecs, _context.PatchCodecs) || !_context.CoherentSampleProfiles.TryGet(sender.Profile.StableKey, out var profile) || profile.ProfileHash != sender.Profile.ProfileHash)
                return false;
            bool Current() => CanUseCoherentSamples(connectionId, connection, sender.Stream.SessionId) && connection.CoherentSampleSenders.TryGetValue(sender.Stream, out var registered) && ReferenceEquals(registered, sender);
            if (!sender.BindProtocolOwner(Current, manifest => AuthorizeCoherentSample(connectionId, connection, sender, manifest), _ => _context.TickInputs?.RetireBindings(sender.InputBindings, connectionId, RuntimeTickInputBindingRetirementReason.OwnerRetired)))
                return false;
            connection.CoherentSampleSenders.Add(sender.Stream, sender);
            connection.UsedCoherentSampleStreams.Add(sender.Stream);
            sender.Retired += reason => OnCoherentSampleSenderRetired(connectionId, connection, sender, reason);
            sender.RetirementAdvanced += retirement =>
            {
                if (!Current())
                    return;
                try { _output.CoherentSampleRetirement(connectionId, retirement); }
                catch (Exception exception) { Debug.LogException(exception); sender.Retire(RuntimeCoherentSampleRetirementReason.TransportUnavailable); }
            };
            return true;
        }

        public RuntimeCoherentSampleRecoveryResult ReceiveCoherentRecovery(int connectionId, RuntimeCoherentSampleRecoveryRequest request, double nowSeconds)
        {
            return request.IsValid && TryGetCoherentSampleSender(connectionId, request.Stream, out var sender) ? sender.ReceiveRecovery(request, nowSeconds) : RuntimeCoherentSampleRecoveryResult.Invalid;
        }

        public bool ReceiveCoherentSampleRetired(int connectionId, RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason)
        {
            return RuntimeProtocolEnumValidation.IsDefined(reason) && TryGetCoherentSampleSender(connectionId, stream, out var sender) && RetireCoherentSampleStream(connectionId, stream, reason);
        }

        public bool ReceiveTickInputRetired(int connectionId, RuntimeTickInputBindingIdentity binding, RuntimeTickInputBindingRetirementReason reason)
        {
            return HasCurrentLife && !_sessionInvalidated && _context.TickInputs != null && _connections.TryGetValue(connectionId, out var connection) && CanUseTickInputRetirement(connection, binding.SessionId) && _context.TickInputs.RetireBinding(binding, connectionId, reason);
        }

        private bool CanUseTickInputRetirement(ConnectionState connection, ulong sessionId) => connection.LiveCommandsReady && connection.Handshake?.CanCreateReplica == true && connection.Handshake.SessionId == sessionId && (_context.ManifestTemplate.Descriptor.SupportedFeatures & connection.Handshake.PeerFeatures & RuntimeProtocolFeatures.TickInput) != 0;

        public void MaintainCoherentSamples(double nowSeconds)
        {
            if (!HasCurrentLife || _sessionInvalidated)
                return;
            foreach (var pair in new List<KeyValuePair<int, ConnectionState>>(_connections))
            {
                foreach (var sender in new List<RuntimeCoherentSampleSender>(pair.Value.CoherentSampleSenders.Values))
                {
                    if (!CanUseCoherentSamples(pair.Key, pair.Value, sender.Stream.SessionId))
                        continue;
                    try
                    {
                        if (sender.MaintainRecovery(nowSeconds) > 0)
                            sender.ResendRecovery(_output.CoherentSamplePayloadBytes(pair.Key), fragment => _output.CoherentSampleFragment(pair.Key, fragment));
                    }
                    catch (Exception exception) { Debug.LogException(exception); sender.Retire(RuntimeCoherentSampleRetirementReason.HandlerFailed); }
                }
            }
        }

        public RuntimeCoherentSampleSendResult SendCoherentSample(RuntimeCoherentSampleSender sender, RuntimeCoherentSampleLease sample, RuntimeCoherentSampleInputProofSet inputs)
        {
            if (sender == null || !_connections.TryGetValue(sender.ConnectionId, out var connection) || !CanUseCoherentSamples(sender.ConnectionId, connection, sender.Stream.SessionId) || !connection.CoherentSampleSenders.TryGetValue(sender.Stream, out var registered) || !ReferenceEquals(registered, sender))
                return RuntimeCoherentSampleSendResult.NotReady;
            if (inputs == null)
                return RuntimeCoherentSampleSendResult.InvalidSample;
            foreach (var proof in inputs.Proofs)
            {
                if (_context.TickInputs == null || !_context.TickInputs.TryGetRegistration(proof.Binding, out var input) || input.SenderConnectionId != sender.ConnectionId || proof.Binding.SessionId != sender.Stream.SessionId)
                    return RuntimeCoherentSampleSendResult.InvalidSample;
                foreach (var other in connection.CoherentSampleSenders.Values)
                {
                    if (ReferenceEquals(other, sender))
                        continue;
                    foreach (var binding in other.InputBindings)
                    {
                        if (binding.Equals(proof.Binding))
                            return RuntimeCoherentSampleSendResult.InvalidSample;
                    }
                }
            }
            if (!sender.TryBindInputRoster(inputs))
                return RuntimeCoherentSampleSendResult.InvalidSample;
            var payloadBytes = _output.CoherentSamplePayloadBytes(sender.ConnectionId);
            if (!CanUseCoherentSamples(sender.ConnectionId, connection, sender.Stream.SessionId) || sender.IsDisposed)
                return RuntimeCoherentSampleSendResult.Retired;
            return sender.SendCompleted(sample, inputs, payloadBytes, fragment => _output.CoherentSampleFragment(sender.ConnectionId, fragment));
        }

        public RuntimeCoherentSampleProofResult ReceiveCoherentDecoded(int connectionId, RuntimeCoherentDecodedProof proof, double nowSeconds)
        {
            if (!TryGetCoherentSampleSender(connectionId, proof.Sample.Stream, out var sender))
                return RuntimeCoherentSampleProofResult.InvalidProof;
            if (!sender.ObserveRecoveryTime(nowSeconds))
                return sender.IsDisposed ? RuntimeCoherentSampleProofResult.Retired : RuntimeCoherentSampleProofResult.InvalidProof;
            return sender.ReceiveDecoded(proof);
        }

        public RuntimeCoherentSampleProofResult ReceiveCoherentApplied(int connectionId, RuntimeCoherentAppliedProof proof, double nowSeconds)
        {
            if (!TryGetCoherentSampleSender(connectionId, proof.Sample.Stream, out var sender))
                return RuntimeCoherentSampleProofResult.InvalidProof;
            if (!sender.ObserveRecoveryTime(nowSeconds))
                return sender.IsDisposed ? RuntimeCoherentSampleProofResult.Retired : RuntimeCoherentSampleProofResult.InvalidProof;
            return sender.ReceiveApplied(proof);
        }

        public bool RetireCoherentSampleStream(int connectionId, RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason = RuntimeCoherentSampleRetirementReason.OwnerRetired)
        {
            if (!_connections.TryGetValue(connectionId, out var connection) || !connection.CoherentSampleSenders.TryGetValue(stream, out var sender))
                return false;
            sender.Retire(reason);
            return true;
        }

        private bool TryGetCoherentSampleSender(int connectionId, RuntimeCoherentStreamIdentity stream, out RuntimeCoherentSampleSender sender)
        {
            sender = null;
            return _connections.TryGetValue(connectionId, out var connection) && CanUseCoherentSamples(connectionId, connection, stream.SessionId) && connection.CoherentSampleSenders.TryGetValue(stream, out sender) && !sender.IsDisposed;
        }

        private bool CanUseCoherentSamples(int connectionId, ConnectionState connection, ulong sessionId) => HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection) && connection.LiveCommandsReady && connection.Handshake?.CanCreateReplica == true && connection.Handshake.SessionId == sessionId && (_context.ManifestTemplate.Descriptor.SupportedFeatures & connection.Handshake.PeerFeatures & RuntimeProtocolFeatures.CoherentSamples) != 0 && _output.CoherentSampleFragment != null && _output.CoherentSamplePayloadBytes != null && _output.CoherentSampleRetired != null;

        private bool AuthorizeCoherentSample(int connectionId, ConnectionState connection, RuntimeCoherentSampleSender sender, RuntimeCoherentSampleManifest manifest)
        {
            if (!CanUseCoherentSamples(connectionId, connection, manifest.Sample.Stream.SessionId))
                return false;
            foreach (var binding in sender.InputBindings)
            {
                if (_context.TickInputs == null || !_context.TickInputs.TryGetRegistration(binding, out var input) || input.SenderConnectionId != connectionId || binding.SessionId != sender.Stream.SessionId || !(input.Current?.Invoke() ?? true) || !input.IsActive)
                    return false;
                foreach (var other in connection.CoherentSampleSenders.Values)
                {
                    if (ReferenceEquals(other, sender))
                        continue;
                    foreach (var otherBinding in other.InputBindings)
                    {
                        if (otherBinding.Equals(binding))
                            return false;
                    }
                }
            }
            if (!CanUseCoherentSamples(connectionId, connection, manifest.Sample.Stream.SessionId))
                return false;
            foreach (var dependency in manifest.Stores)
            {
                if (!connection.Handshake.AuthorizeStoreAccess(manifest.Sample.Stream.SessionId, dependency.Store).Accepted || !connection.Stores.TryGetValue(dependency.Store, out var store) || store.Replication.BaselineId == 0 || store.Replication.NeedsBaseline || store.Replication.ActiveBaseline != null)
                    return false;
            }
            // The domain resolver authorizes exact historical body incarnations/dependencies. Latest presentation membership cannot replace that retained scope.
            if (sender.HasExplicitScopeAuthorization)
                return CanUseCoherentSamples(connectionId, connection, manifest.Sample.Stream.SessionId);
            foreach (var value in manifest.Objects)
            {
                if (value.ObjectId > 0 && value.Presence == RuntimeCoherentPresence.Present && (!connection.Stores.TryGetValue(value.Store, out var store) || !store.Replication.IsProjected(new NetObjectRef(value.Store, value.ObjectId)) || !store.Replication.IsAcknowledged(new NetObjectRef(value.Store, value.ObjectId))))
                    return false;
            }
            foreach (var dependency in manifest.Dependencies)
            {
                if (dependency.ObjectId > 0 && (dependency.Stage is RuntimeCoherentDependencyStage.Decode or RuntimeCoherentDependencyStage.DecodeAndApply) && (!connection.Stores.TryGetValue(dependency.Store, out var store) || !store.Replication.IsProjected(new NetObjectRef(dependency.Store, dependency.ObjectId)) || !store.Replication.IsAcknowledged(new NetObjectRef(dependency.Store, dependency.ObjectId))))
                    return false;
            }
            return CanUseCoherentSamples(connectionId, connection, manifest.Sample.Stream.SessionId);
        }

        private void OnCoherentSampleSenderRetired(int connectionId, ConnectionState connection, RuntimeCoherentSampleSender sender, RuntimeCoherentSampleRetirementReason reason)
        {
            if (!connection.CoherentSampleSenders.TryGetValue(sender.Stream, out var current) || !ReferenceEquals(current, sender))
                return;
            connection.CoherentSampleSenders.Remove(sender.Stream);
            if (CanUseCoherentSamples(connectionId, connection, sender.Stream.SessionId))
                _output.CoherentSampleRetired(connectionId, sender.Stream, reason);
        }

        private void ClearCoherentSampleSenders(ConnectionState connection, RuntimeCoherentSampleRetirementReason reason)
        {
            var senders = new List<RuntimeCoherentSampleSender>(connection.CoherentSampleSenders.Values);
            connection.CoherentSampleSenders.Clear();
            foreach (var sender in senders)
            {
                sender.Retire(reason);
            }
        }

        public void MaintainTickInputs(double nowSeconds)
        {
            MaintainCoherentSamples(nowSeconds);
            if (HasCurrentLife && !_sessionInvalidated)
                _context.TickInputs?.Tick(nowSeconds);
        }

        private void OnTickInputBindingRetired(RuntimeTickInputServerRegistration registration, RuntimeTickInputBindingRetirementReason reason)
        {
            if (!HasCurrentLife || _sessionInvalidated || !_connections.TryGetValue(registration.SenderConnectionId, out var connection) || connection.Handshake?.CanCreateReplica != true || connection.Handshake.SessionId != registration.Binding.SessionId)
                return;
            foreach (var sender in new List<RuntimeCoherentSampleSender>(connection.CoherentSampleSenders.Values))
            {
                if (sender.IsDisposed)
                    continue;
                foreach (var binding in sender.InputBindings)
                {
                    if (!binding.Equals(registration.Binding))
                        continue;
                    sender.Retire(RuntimeCoherentSampleRetirementReason.OwnerRetired);
                    break;
                }
            }
            if (!IsCurrentConnection(registration.SenderConnectionId, connection) || !connection.LiveCommandsReady)
                return;
            try { _output.TickInputRetired(registration.SenderConnectionId, registration.Binding, reason); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        public void ReceiveInput(int connectionId, ulong sessionId, in RuntimeCommandEnvelope envelope, double nowSeconds)
        {
            if (!HasCurrentLife || _sessionInvalidated)
                return;
            if (!_connections.TryGetValue(connectionId, out var connection))
                return;
            if (connection.Handshake?.CanCreateReplica != true || connection.Handshake.SessionId != sessionId)
            {
                _output.InputReceipt?.Invoke(connectionId, sessionId, new RuntimeInputReceipt(envelope.ClientSequence, 0, RuntimeCommandRejectCode.SessionNotReady, Array.Empty<RuntimeInputStoreRevision>()));
                return;
            }
            if (_context.Inputs == null)
            {
                _output.InputReceipt?.Invoke(connectionId, sessionId, new RuntimeInputReceipt(envelope.ClientSequence, 0, RuntimeCommandRejectCode.UnknownCommand, Array.Empty<RuntimeInputStoreRevision>()));
                return;
            }

            bool IsCurrent() => HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection) && connection.Handshake?.CanCreateReplica == true && connection.Handshake.SessionId == sessionId;
            var authority = new RuntimeCommandAuthority(connectionId, true, generation => AllowsGeneration(connection, generation), objectMembershipValidator: target => IsAcknowledged(connection, target));
            _context.Inputs.Receive(connectionId, envelope, authority, nowSeconds, receipt =>
            {
                if (IsCurrent())
                    _output.InputReceipt?.Invoke(connectionId, sessionId, receipt);
            }, IsCurrent);
        }

        public ulong SendInput(GameRuntimeCommand command, uint expectedGeneration, int senderConnectionId = 0)
        {
            if (!HasCurrentLife || _sessionInvalidated || _context.Inputs == null)
                return 0;
            bool IsCurrent() => HasCurrentLife && !_sessionInvalidated;
            bool AllowsLocalGeneration(uint generation)
            {
                foreach (var reference in _stores.Keys)
                {
                    if (reference.StoreGeneration == generation)
                        return true;
                }
                return false;
            }
            var authority = new RuntimeCommandAuthority(senderConnectionId, true, AllowsLocalGeneration, expectedGeneration, target => _context.TryGetAuthoritativeStore(target.Store, out var store) && store.TryTakeRO(target.ObjectId, out _));
            return _context.Inputs.DispatchLocal(command, authority, receipt =>
            {
                if (IsCurrent())
                    InputReceiptReceived?.Invoke(receipt);
            }, IsCurrent);
        }

        public bool ForgetInput(ulong sequence) => HasCurrentLife && !_sessionInvalidated && _context.Inputs?.ForgetLocalInput(sequence) == true;

        public void RequestBaseline(int connectionId, in NetStoreRef storeReference)
        {
            ThrowIfDisposed();
            var connection = GetConnection(connectionId);
            if (connection.Handshake?.CanCreateReplica != true
                || !connection.Stores.TryGetValue(storeReference, out var connectionStore)
                || !_stores.TryGetValue(storeReference, out var storeState))
            {
                throw new InvalidOperationException($"Connection {connectionId} cannot baseline store '{storeReference}'.");
            }

            BeginBaseline(connectionId, connection, storeState, connectionStore);
        }

        public RuntimeInterestRefreshResult RefreshInterest(
            int connectionId,
            in NetStoreRef storeReference)
        {
            ThrowIfDisposed();
            if (!_connections.TryGetValue(connectionId, out var connection)
                || connection.Handshake?.CanCreateReplica != true)
            {
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.NotReady,
                    detail: $"Connection {connectionId} has not completed protocol readiness.");
            }

            if (!connection.Stores.TryGetValue(storeReference, out var connectionStore)
                || !_stores.TryGetValue(storeReference, out var storeState))
            {
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.InvalidStore,
                    detail: $"Connection {connectionId} cannot refresh unknown store '{storeReference}'.");
            }

            var projectionCommitted = false;
            try
            {
                SynchronizeObservedRevision(storeState, connectionStore);
                if (connectionStore.Replication.BaselineId == 0
                    || connectionStore.Replication.NeedsBaseline)
                {
                    BeginBaseline(connectionId, connection, storeState, connectionStore);
                    return new RuntimeInterestRefreshResult(
                        RuntimeInterestRefreshStatus.NeedsBaseline,
                        connectionStore.Replication.ActiveBaseline?.DeliverySequence ?? 0,
                        "Interest change was folded into a replacement baseline.");
                }

                var stagedShadow = connectionStore.Shadow.Clone();
                var nextSequence = checked(connectionStore.Replication.HighestDeliverySequence + 1);
                var delta = _projection.BuildInterestDelta(
                    storeState.Store,
                    connectionId,
                    connectionStore.Replication,
                    stagedShadow,
                    nextSequence,
                    out var enters,
                    out var leaves);
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return new RuntimeInterestRefreshResult(RuntimeInterestRefreshStatus.NotReady, detail: "Connection ended while projecting its interest.");
                if (delta == null)
                {
                    return new RuntimeInterestRefreshResult(
                        RuntimeInterestRefreshStatus.NoChange,
                        detail: "The projected membership and topology are unchanged.");
                }

                var encodeMeasure = RuntimeNetworkEncodeMeasure.Begin();
                var payload = _deltaCodec.Encode(delta);
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return new RuntimeInterestRefreshResult(RuntimeInterestRefreshStatus.NotReady, detail: "Connection ended while encoding its interest.");
                _telemetry.RecordEncode(
                    RuntimeNetworkStreamKey.ReliableStore,
                    encodeMeasure.Complete());
                var transportEnvelope = new RuntimeReliableDeltaTransportEnvelope(
                    connection.Handshake.SessionId,
                    storeState.Reference,
                    connectionStore.Replication.BaselineId,
                    delta.DeliverySequence,
                    delta.FromRevision,
                    delta.ToRevision,
                    payload,
                    delta.Kind);
                var fitsTransport = _output.ReliableDeltaFitsTransport(transportEnvelope);
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return new RuntimeInterestRefreshResult(RuntimeInterestRefreshStatus.NotReady, detail: "Connection ended while preparing interest delivery.");
                if (!fitsTransport)
                {
                    BeginBaseline(connectionId, connection, storeState, connectionStore);
                    return new RuntimeInterestRefreshResult(
                        RuntimeInterestRefreshStatus.NeedsBaseline,
                        connectionStore.Replication.ActiveBaseline?.DeliverySequence ?? 0,
                        "Interest delta exceeded the reliable transport budget and was replaced by a baseline.");
                }

                var enqueue = connectionStore.Replication.TryEnqueueInterestDeltaOwned(payload, enters, leaves, out var envelope);
                if (enqueue == RuntimeConnectionDeltaEnqueueResult.NeedsBaseline)
                {
                    BeginBaseline(connectionId, connection, storeState, connectionStore);
                    return new RuntimeInterestRefreshResult(
                        RuntimeInterestRefreshStatus.NeedsBaseline,
                        connectionStore.Replication.ActiveBaseline?.DeliverySequence ?? 0,
                        "Interest delta queue overflowed and was replaced by a baseline.");
                }

                if (enqueue != RuntimeConnectionDeltaEnqueueResult.Enqueued)
                {
                    return new RuntimeInterestRefreshResult(
                        RuntimeInterestRefreshStatus.InvalidProjection,
                        detail: $"Interest membership transition was rejected: {enqueue}.");
                }

                projectionCommitted = true;
                if (envelope.DeliverySequence != delta.DeliverySequence)
                    throw new InvalidOperationException("Reliable queue allocated an unexpected interest delivery sequence.");

                connectionStore.Shadow.ReplaceWith(stagedShadow);
                _telemetry.ObserveConnectionStore(connectionId, connectionStore.Replication);
                SendDelta(connectionId, connection, storeState.Reference, envelope);
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.Enqueued,
                    envelope.DeliverySequence);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                               || exception is ArgumentException
                                               || exception is FormatException)
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return new RuntimeInterestRefreshResult(RuntimeInterestRefreshStatus.NotReady, detail: "Connection ended during interest refresh.");
                if (projectionCommitted)
                    throw;
                return new RuntimeInterestRefreshResult(
                    RuntimeInterestRefreshStatus.InvalidProjection,
                    detail: exception.Message);
            }
        }

        public int RefreshInterest(int connectionId)
        {
            ThrowIfDisposed();
            if (!_connections.TryGetValue(connectionId, out var connection))
                return 0;
            var enqueued = 0;
            foreach (var storeReference in new List<NetStoreRef>(_stores.Keys))
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    break;
                var result = RefreshInterest(connectionId, storeReference);
                if (result.Status == RuntimeInterestRefreshStatus.Enqueued)
                    enqueued++;
            }

            return enqueued;
        }

        public int RefreshInterestAll()
        {
            ThrowIfDisposed();
            var enqueued = 0;
            var connections = new List<KeyValuePair<int, ConnectionState>>(_connections);
            foreach (var pair in connections)
            {
                if (!HasCurrentLife || _sessionInvalidated)
                    break;
                if (IsCurrentConnection(pair.Key, pair.Value))
                    enqueued += RefreshInterest(pair.Key);
            }

            return enqueued;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_context.TickInputs != null)
                _context.TickInputs.BindingRetired -= OnTickInputBindingRetired;
            if (HasCheckpointProvider(_context))
            {
                _context.CommandsBus.Journal.EntryRecorded -= OnJournalEntryRecorded;
            }
            _context.Stores.StoreLifecycleChanged -= OnStoreLifecycleChanged;
            foreach (var pair in _stores)
            {
                pair.Value.Store.CommittedBatch -= pair.Value.BatchHandler;
            }

            List<Exception> failures = null;
            foreach (var connectionId in new List<int>(_connections.Keys))
            {
                try
                {
                    RemoveConnection(connectionId);
                }
                catch (Exception error)
                {
                    failures ??= new List<Exception>();
                    failures.Add(error);
                }
            }
            _stores.Clear();
            if (failures != null)
                throw new AggregateException("Protocol server cleanup failed after all connections were retired.", failures);
        }

        private void OnCommittedBatch(StoreState storeState, RuntimeStoreCommittedBatch batch)
        {
            if (!HasCurrentLife || _sessionInvalidated)
                return;

            _telemetry.RecordCommittedBatch(batch);

            RuntimeStoreRevisionRecord revision;
            try
            {
                revision = storeState.Journal.Append(batch);
            }
            catch (Exception exception)
            {
                RejectAll(RuntimeProtocolRejectCode.InvalidEnvelope, exception.Message);
                return;
            }

            foreach (var pair in new List<KeyValuePair<int, ConnectionState>>(_connections))
            {
                var connectionId = pair.Key;
                var connection = pair.Value;
                if (!HasCurrentLife || _sessionInvalidated)
                    return;
                if (!IsCurrentConnection(connectionId, connection))
                    continue;
                if (connection.Handshake?.CanCreateReplica != true
                    || !connection.Stores.TryGetValue(storeState.Reference, out var connectionStore))
                {
                    continue;
                }

                try
                {
                    if (revision.ReplicationSuppressed)
                    {
                        connectionStore.Replication.ObserveFilteredRevision(revision.StoreRevision);
                        continue;
                    }

                    var nextSequence = checked(connectionStore.Replication.HighestDeliverySequence + 1);
                    var delta = _projection.BuildDelta(
                        storeState.Store,
                        revision,
                        connectionId,
                        connectionStore.Replication,
                        connectionStore.Shadow,
                        nextSequence,
                        out var enters,
                        out var leaves);
                    if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                        continue;
                    if (delta == null)
                    {
                        connectionStore.Replication.ObserveFilteredRevision(revision.StoreRevision);
                        continue;
                    }

                    var encodeMeasure = RuntimeNetworkEncodeMeasure.Begin();
                    var payload = _deltaCodec.Encode(delta);
                    if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                        continue;
                    _telemetry.RecordEncode(
                        RuntimeNetworkStreamKey.ReliableStore,
                        encodeMeasure.Complete());
                    var transportEnvelope = new RuntimeReliableDeltaTransportEnvelope(
                        connection.Handshake.SessionId,
                        storeState.Reference,
                        connectionStore.Replication.BaselineId,
                        delta.DeliverySequence,
                        delta.FromRevision,
                        delta.ToRevision,
                        payload,
                        delta.Kind);
                    var fitsTransport = _output.ReliableDeltaFitsTransport(transportEnvelope);
                    if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                        continue;
                    if (!fitsTransport)
                    {
                        BeginBaseline(connectionId, connection, storeState, connectionStore);
                        continue;
                    }

                    var enqueue = connectionStore.Replication.TryEnqueueDeltaOwned(delta.FromRevision, delta.ToRevision, payload, enters, leaves, out var envelope);
                    if (enqueue != RuntimeConnectionDeltaEnqueueResult.Enqueued)
                    {
                        BeginBaseline(connectionId, connection, storeState, connectionStore);
                        continue;
                    }

                    if (envelope.DeliverySequence != delta.DeliverySequence)
                        throw new InvalidOperationException("Reliable queue allocated an unexpected delivery sequence.");
                    _telemetry.ObserveConnectionStore(connectionId, connectionStore.Replication);
                    SendDelta(connectionId, connection, storeState.Reference, envelope);
                }
                catch (Exception exception)
                {
                    if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                        continue;
                    try
                    {
                        BeginBaseline(connectionId, connection, storeState, connectionStore);
                    }
                    catch (Exception baselineException)
                    {
                        if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                            continue;
                        RejectConnection(
                            connectionId,
                            connection,
                            RuntimeProtocolRejectCode.InvalidEnvelope,
                            $"Delta projection failed: {exception.Message}; rebaseline failed: {baselineException.Message}");
                    }
                }
            }
        }

        private void OnJournalEntryRecorded(RuntimeCommandJournalEntry entry)
        {
            if (!HasCurrentLife || _sessionInvalidated)
            {
                return;
            }

            foreach (var pair in new List<KeyValuePair<int, ConnectionState>>(_connections))
            {
                var connection = pair.Value;
                if (!HasCurrentLife || _sessionInvalidated)
                    return;
                if (!IsCurrentConnection(pair.Key, connection))
                    continue;
                if (connection.Handshake?.CanCreateReplica != true
                    || !connection.CheckpointBoundary.HasValue)
                {
                    continue;
                }

                try
                {
                    if (connection.JournalSendCursor >= entry.Sequence)
                    {
                        continue;
                    }
                    if (connection.JournalSendCursor + 1 == entry.Sequence)
                    {
                        var visibleEntries =
                            _context.JournalSubscriptionScope.Covers(
                                entry.Scope)
                                ? new[] { entry }
                                : Array.Empty<RuntimeCommandJournalEntry>();
                        SendJournalBatch(
                            pair.Key,
                            connection,
                            connection.CheckpointBoundary.Value,
                            connection.JournalSendCursor,
                            entry.Sequence,
                            visibleEntries,
                            force: true,
                            completesCatchup: false);
                        continue;
                    }

                    SendJournalCatchup(
                        pair.Key,
                        connection,
                        forceMarker: false);
                }
                catch (Exception exception)
                {
                    if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(pair.Key, connection))
                        continue;
                    RejectConnection(
                        pair.Key,
                        connection,
                        RuntimeProtocolRejectCode.InvalidEnvelope,
                        $"Journal catch-up failed: {exception.Message}");
                }
            }
        }

        private void OnStoreLifecycleChanged(RuntimeStoreLifecycleChange change)
        {
            if (!HasCurrentLife || _sessionInvalidated || change.Realm != StoreRealm.Server)
                return;

            var isRequiredStore = false;
            foreach (var storeReference in _stores.Keys)
            {
                if (storeReference.StoreId.Equals(change.StoreId))
                {
                    isRequiredStore = true;
                    break;
                }
            }
            if (!isRequiredStore)
                return;

            _sessionInvalidated = true;
            foreach (var pair in new List<KeyValuePair<int, ConnectionState>>(_connections))
            {
                if (_disposed)
                    return;
                var connectionId = pair.Key;
                if (!IsCurrentConnection(connectionId, pair.Value))
                    continue;
                RejectConnection(
                    connectionId,
                    pair.Value,
                    RuntimeProtocolRejectCode.InvalidStore,
                    $"Required store '{change.StoreId}' changed lifecycle after the immutable session manifest was frozen.");
            }
        }

        private void BeginBaseline(
            int connectionId,
            ConnectionState connection,
            StoreState storeState,
            ConnectionStoreState connectionStore)
        {
            PublishPreparedBaseline(connectionId, connection, PrepareBaseline(connectionId, connection, storeState, connectionStore));
        }

        // Freeze every member of a checkpoint cohort before invoking any output
        // or publication observer. Output callbacks may advance the live host.
        private RuntimeActiveBaselineTransfer PrepareBaseline(int connectionId, ConnectionState connection, StoreState storeState, ConnectionStoreState connectionStore)
        {
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return null;
            SynchronizeObservedRevision(storeState, connectionStore);
            var nextBaselineId = checked(connectionStore.Replication.BaselineId + 1);
            var stagedShadow = new RuntimeConnectionStoreShadow();
            var baseline = _projection.BuildBaseline(
                storeState.Store,
                connectionId,
                nextBaselineId,
                stagedShadow,
                out var membership);
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return null;
            var encodeMeasure = RuntimeNetworkEncodeMeasure.Begin();
            var payload = _baselineCodec.Encode(baseline);
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return null;
            _telemetry.RecordEncode(
                RuntimeNetworkStreamKey.Baseline,
                encodeMeasure.Complete());
            var transfer = connectionStore.Replication.BeginBaselineOwned(baseline.StoreRevision, payload, membership);
            _telemetry.RecordBaselineSize(payload.Length);
            if (transfer.BaselineId != baseline.BaselineId)
                throw new InvalidOperationException("Connection baseline state allocated an unexpected baseline id.");
            connectionStore.Shadow.ReplaceWith(stagedShadow);
            _telemetry.ObserveConnectionStore(connectionId, connectionStore.Replication);
            return transfer;
        }

        private void ValidateFrozenBaselines(IReadOnlyList<RuntimeActiveBaselineTransfer> baselines)
        {
            for (var index = 0; index < baselines.Count; index++)
            {
                var transfer = baselines[index];
                if (transfer == null)
                    continue;
                if (!_stores.TryGetValue(transfer.Store, out var source) || source.Store.StoreRevision != transfer.StoreRevision)
                    throw new InvalidOperationException("A checkpoint store changed while its baseline cohort was being frozen.");
            }
        }

        private void PublishPreparedBaseline(int connectionId, ConnectionState connection, RuntimeActiveBaselineTransfer transfer)
        {
            if (transfer == null || !HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return;
            var connectionStore = connection.Stores[transfer.Store];
            BaselineStarted?.Invoke(connectionId, transfer.Store, connectionStore.Replication);
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return;
            SendBaselineChunks(connectionId, connection, transfer);
        }

        private void SynchronizeObservedRevision(StoreState storeState, ConnectionStoreState connectionStore)
        {
            if (connectionStore.Replication.StoreRevision == storeState.Store.StoreRevision)
                return;

            var read = storeState.Journal.ReadAfter(connectionStore.Replication.StoreRevision);
            if (read.RequiresBaseline)
                throw new InvalidOperationException(
                    $"Store '{storeState.Reference}' revision journal cannot bridge {connectionStore.Replication.StoreRevision} to {storeState.Store.StoreRevision}.");
            for (var i = 0; i < read.Revisions.Count; i++)
            {
                connectionStore.Replication.ObserveFilteredRevision(read.Revisions[i].StoreRevision);
            }
        }

        private void SendBaselineChunks(int connectionId, ConnectionState connection, RuntimeActiveBaselineTransfer transfer)
        {
            RuntimeCheckpointBoundary? checkpointBoundary = null;
            if (connection.CheckpointBoundary.HasValue
                && _context.JournalSubscriptionScope != null
                && _context.JournalSubscriptionScope.Contains(
                    transfer.Store.StoreId))
            {
                checkpointBoundary =
                    connection.CheckpointBoundary;
            }

            var payload = transfer.PayloadForChunking;
            var transportHeader = new RuntimeBaselineChunk
            {
                SessionId = connection.Handshake.SessionId,
                Store = transfer.Store,
                BaselineId = transfer.BaselineId,
                DeliverySequence = transfer.DeliverySequence,
                StoreRevision = transfer.StoreRevision,
                CheckpointGroupId = checkpointBoundary?.GroupId,
                CompletedTick = checkpointBoundary?.CompletedTick ?? 0,
                JournalCursor = checkpointBoundary?.JournalCursor ?? 0,
                CheckpointHash = checkpointBoundary?.CheckpointHash,
                ChunkIndex = 0,
                ChunkCount = 1,
                LogicalLength = payload.Length,
                PayloadHash = new byte[32],
                Payload = Array.Empty<byte>(),
            };
            var chunkPayloadBytes =
                _output.BaselineChunkPayloadBytes(transportHeader);
            var chunks = RuntimeBaselineChunker.Split(
                connection.Handshake.SessionId,
                transfer.Store,
                transfer.BaselineId,
                transfer.DeliverySequence,
                transfer.StoreRevision,
                payload,
                checkpointBoundary,
                chunkPayloadBytes);
            for (var i = 0; i < chunks.Count; i++)
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return;
                _output.BaselineChunk(connectionId, chunks[i]);
                _telemetry.RecordSent(
                    RuntimeNetworkStreamKey.Baseline,
                    chunks[i].Payload?.Length ?? 0);
            }
        }

        private void SendCheckpoint(
            int connectionId,
            ConnectionState connection,
            RuntimeRecoveryCheckpoint checkpoint)
        {
            if (checkpoint == null)
            {
                throw new ArgumentNullException(nameof(checkpoint));
            }
            if (!connection.CheckpointBoundary.HasValue
                || !CheckpointBoundariesEqual(
                    connection.CheckpointBoundary.Value,
                    checkpoint.Boundary))
            {
                throw new InvalidOperationException(
                    "Connection checkpoint payload does not match its baseline boundary.");
            }

            var chunks = RuntimeCheckpointChunker.Split(
                connection.Handshake.SessionId,
                checkpoint);
            for (var i = 0; i < chunks.Count; i++)
            {
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return;
                _output.CheckpointChunk(connectionId, chunks[i]);
            }
        }

        private void SendJournalCatchup(
            int connectionId,
            ConnectionState connection,
            bool forceMarker)
        {
            var boundary = connection.CheckpointBoundary
                           ?? throw new InvalidOperationException(
                               "Connection has no checkpoint journal boundary.");
            var read = _context.CommandsBus.Journal.ReadAfter(
                boundary.GroupId,
                connection.JournalSendCursor);
            if (!read.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Journal read after cursor {connection.JournalSendCursor} failed: {read.Status}.");
            }

            var fromCursor = read.RequestedCursor;
            var batchEntries = new List<RuntimeCommandJournalEntry>();
            var batchBytes = 0;
            for (var i = 0; i < read.Entries.Count; i++)
            {
                var entry = read.Entries[i];
                var entryBytes = entry.EncodedCommand.PayloadBytes;
                if (entryBytes > RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES)
                {
                    throw new InvalidOperationException(
                        $"Journal entry {entry.Sequence} is {entryBytes} bytes; network batch limit is {RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES}.");
                }

                var wouldOverflow = batchEntries.Count >= RuntimeProtocol.MAX_JOURNAL_BATCH_ENTRIES
                                    || batchBytes + entryBytes > RuntimeProtocol.MAX_JOURNAL_BATCH_BYTES;
                if (wouldOverflow)
                {
                    SendJournalBatch(
                        connectionId,
                        connection,
                        boundary,
                        fromCursor,
                        batchEntries[batchEntries.Count - 1].Sequence,
                        batchEntries,
                        completesCatchup: false);
                    fromCursor = batchEntries[batchEntries.Count - 1].Sequence;
                    batchEntries.Clear();
                    batchBytes = 0;
                }

                batchEntries.Add(entry);
                batchBytes += entryBytes;
            }

            SendJournalBatch(
                connectionId,
                connection,
                boundary,
                fromCursor,
                read.ScannedThroughCursor,
                batchEntries,
                forceMarker,
                completesCatchup: forceMarker);
        }

        private void SendJournalBatch(
            int connectionId,
            ConnectionState connection,
            in RuntimeCheckpointBoundary boundary,
            ulong fromCursor,
            ulong scannedThroughCursor,
            IReadOnlyList<RuntimeCommandJournalEntry> entries,
            bool force = false,
            bool completesCatchup = false)
        {
            if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                return;
            if (!force
                && scannedThroughCursor == fromCursor
                && entries.Count == 0)
            {
                return;
            }

            var pending = new List<RuntimeCommandJournalEntry>();
            var nextCursor = fromCursor;
            for (var i = 0; i < entries.Count; i++)
            {
                pending.Add(entries[i]);
                var candidate = new RuntimeCommandJournalBatch(connection.Handshake.SessionId, boundary.GroupId, boundary.CheckpointHash, nextCursor, entries[i].Sequence, pending, false);
                if (_output.JournalBatchFitsTransport(candidate))
                    continue;
                pending.RemoveAt(pending.Count - 1);
                if (pending.Count == 0)
                    throw new InvalidOperationException($"Journal entry {entries[i].Sequence} cannot fit the reliable transport budget.");
                var endCursor = pending[pending.Count - 1].Sequence;
                SendBoundedJournalBatch(connectionId, connection, boundary, nextCursor, endCursor, pending, false);
                if (!HasCurrentLife || _sessionInvalidated || !IsCurrentConnection(connectionId, connection))
                    return;
                nextCursor = endCursor;
                pending.Clear();
                pending.Add(entries[i]);
            }
            SendBoundedJournalBatch(connectionId, connection, boundary, nextCursor, scannedThroughCursor, pending, completesCatchup);
        }

        private void SendBoundedJournalBatch(int connectionId, ConnectionState connection, in RuntimeCheckpointBoundary boundary, ulong fromCursor, ulong scannedThroughCursor, IReadOnlyList<RuntimeCommandJournalEntry> entries, bool completesCatchup)
        {
            var batch = new RuntimeCommandJournalBatch(
                connection.Handshake.SessionId,
                boundary.GroupId,
                boundary.CheckpointHash,
                fromCursor,
                scannedThroughCursor,
                entries,
                completesCatchup);
            if (!_output.JournalBatchFitsTransport(batch))
                throw new InvalidOperationException("Journal batch cannot fit the reliable transport budget.");
            _output.JournalBatch(connectionId, batch);
            if (HasCurrentLife && !_sessionInvalidated && IsCurrentConnection(connectionId, connection))
                connection.JournalSendCursor = scannedThroughCursor;
        }

        private void SendDelta(
            int connectionId,
            ConnectionState connection,
            in NetStoreRef store,
            RuntimeReliableEnvelope envelope)
        {
            _output.Delta(connectionId, new RuntimeClientDeltaEnvelope(
                connection.Handshake.SessionId,
                store,
                envelope.BaselineId,
                envelope.DeliverySequence,
                envelope.FromRevision,
                envelope.ToRevision,
                envelope.Payload,
                envelope.Kind));
            _telemetry.RecordSent(
                RuntimeNetworkStreamKey.ReliableStore,
                envelope.PayloadBytes);
        }

        protected virtual byte[] EncodeStateStreamFrame(RuntimeStateStreamFrame frame)
        {
            return _stateStreamCodec.Encode(frame);
        }

        protected virtual RuntimeStateStreamFrame DecodeStateStreamPayload(byte[] payload)
        {
            return _stateStreamCodec.Decode(payload);
        }

        private RuntimeSessionHandshakeResult ResolveStateStreamSend(
            ConnectionState connection,
            ulong sessionId,
            in NetStoreRef store,
            uint streamTypeId,
            out ConnectionStoreState storeState,
            out RuntimeStateStreamProfile profile)
        {
            storeState = null;
            profile = null;
            var authorization = Authorize(connection, sessionId, store);
            if (!authorization.Accepted)
                return authorization;
            if (!connection.Stores.TryGetValue(store, out storeState))
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidStore,
                    $"State stream references unknown store '{store}'.");
            }
            if (!_context.StateStreamProfiles.TryGet(streamTypeId, out profile))
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    $"State stream type id {streamTypeId} is not registered.");
            }
            return RuntimeSessionHandshakeResult.Success();
        }

        private RuntimeCheckpointBoundary? TakeProvidedCheckpoint(
            out RuntimeRecoveryCheckpoint recoveryCheckpoint)
        {
            recoveryCheckpoint =
                _context.RecoveryCheckpointProvider?.Invoke();
            return recoveryCheckpoint != null
                ? recoveryCheckpoint.Boundary
                : _context.CheckpointBoundaryProvider?.Invoke();
        }

        private static bool HasCheckpointProvider(
            RuntimeProtocolContext context)
        {
            return context.CheckpointBoundaryProvider != null
                   || context.RecoveryCheckpointProvider != null;
        }

        private static bool CheckpointBoundariesEqual(
            in RuntimeCheckpointBoundary left,
            in RuntimeCheckpointBoundary right)
        {
            return left.CompletedTick == right.CompletedTick
                   && left.JournalCursor == right.JournalCursor
                   && string.Equals(
                       left.GroupId,
                       right.GroupId,
                       StringComparison.Ordinal)
                   && string.Equals(
                       left.CheckpointHash,
                       right.CheckpointHash,
                       StringComparison.Ordinal);
        }

        private static RuntimeSessionHandshakeResult ValidateStateStreamFrame(
            in NetStoreRef store,
            ConnectionStoreState storeState,
            RuntimeStateStreamProfile profile,
            RuntimeStateStreamFrame frame)
        {
            if (frame == null || frame.Store != store || frame.StreamTypeId != profile.StreamTypeId)
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    "State stream frame store or type does not match its send context.");
            }
            if (profile.Membership == RuntimeStateStreamMembership.AcknowledgedRuntimeObject
                && storeState.Replication.PendingReliableCount != 0)
            {
                return RuntimeSessionHandshakeResult.Reject(
                    RuntimeProtocolRejectCode.InvalidEnvelope,
                    "RuntimeObject state stream is blocked while reliable membership/component changes await ACK.");
            }

            for (var i = 0; i < frame.Samples.Count; i++)
            {
                var sample = frame.Samples[i];
                if (profile.Membership == RuntimeStateStreamMembership.AcknowledgedRuntimeObject)
                {
                    var objectReference = new NetObjectRef(store, sample.Key.Value);
                    if (!objectReference.IsValid
                        || !storeState.Replication.IsProjected(objectReference)
                        || !storeState.Replication.IsAcknowledged(objectReference))
                    {
                        return RuntimeSessionHandshakeResult.Reject(
                            RuntimeProtocolRejectCode.InvalidEnvelope,
                            $"State stream key '{sample.Key}' is not in projected and ACKed RuntimeObject membership.");
                    }
                }

                try
                {
                    profile.ValidatePackedSample(sample);
                }
                catch (Exception exception) when (exception is FormatException
                                                  || exception is ArgumentException
                                                  || exception is InvalidOperationException
                                                  || exception is OverflowException)
                {
                    return RuntimeSessionHandshakeResult.Reject(
                        RuntimeProtocolRejectCode.InvalidEnvelope,
                        $"State stream '{profile.StreamName}' sample '{sample.Key}' is invalid: {exception.Message}");
                }
            }
            return RuntimeSessionHandshakeResult.Success();
        }

        private RuntimeSessionHandshakeResult PublishStateStream(
            int connectionId,
            in RtStateStreamFrameData value)
        {
            if (_output.TrySendStateStream != null)
            {
                var result = _output.TrySendStateStream(connectionId, value);
                if (result != RuntimeTransportSendResult.Accepted)
                {
                    var code = result == RuntimeTransportSendResult.TooLarge
                        ? RuntimeProtocolRejectCode.InvalidEnvelope
                        : RuntimeProtocolRejectCode.SessionNotReady;
                    return RuntimeSessionHandshakeResult.Reject(code, $"State stream transport could not send the frame: {result}.");
                }
            }
            else
                _output.StateStream(connectionId, value);
            _telemetry.RecordSent(
                RuntimeNetworkStreamKey.HotState(value.StreamTypeId),
                value.Payload.Length);
            return RuntimeSessionHandshakeResult.Success();
        }

        private RuntimeSessionHandshakeResult Authorize(
            ConnectionState connection,
            ulong sessionId,
            in NetStoreRef store)
        {
            if (connection.Handshake == null)
                return RuntimeSessionHandshakeResult.Reject(RuntimeProtocolRejectCode.SessionNotReady, "Connection has no protocol handshake.");
            return connection.Handshake.AuthorizeStoreAccess(sessionId, store);
        }

        private bool AllowsGeneration(ConnectionState connection, uint generation)
        {
            if (connection.Handshake?.CanCreateReplica != true || generation == 0)
                return false;
            var stores = connection.Handshake.Manifest.Stores;
            for (var i = 0; i < stores.Count; i++)
            {
                if (stores[i].StoreGeneration == generation)
                    return true;
            }
            return false;
        }

        private static bool IsAcknowledged(ConnectionState connection, in NetObjectRef target)
        {
            return connection.Stores.TryGetValue(target.Store, out var store)
                   && store.Replication.IsAcknowledged(target);
        }

        private RuntimeSessionHandshakeResult Reject(
            int connectionId,
            RuntimeProtocolRejectCode code,
            string detail)
        {
            _output.Reject(connectionId, code, detail);
            return RuntimeSessionHandshakeResult.Reject(code, detail);
        }

        private void RejectAll(RuntimeProtocolRejectCode code, string detail)
        {
            foreach (var pair in new List<KeyValuePair<int, ConnectionState>>(_connections))
            {
                if (_disposed)
                    return;
                if (IsCurrentConnection(pair.Key, pair.Value))
                    RejectConnection(pair.Key, pair.Value, code, detail);
            }
        }

        private void RejectConnection(int connectionId, ConnectionState connection, RuntimeProtocolRejectCode code, string detail)
        {
            var ownsClose = _closingConnections.Add(connectionId);
            connection.LiveCommandsReady = false;
            try
            {
                ClearCoherentSampleSenders(connection, RuntimeCoherentSampleRetirementReason.SessionChanged);
                _context.TickInputs?.RemoveConnection(connectionId);
            }
            finally
            {
                if (ownsClose)
                    _closingConnections.Remove(connectionId);
            }
            try
            {
                _output.Reject(connectionId, code, detail);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            if (_disposed || !IsCurrentConnection(connectionId, connection))
                return;
            try
            {
                ConnectionInvalidated?.Invoke(connectionId);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
        }

        private bool IsCurrentConnection(int connectionId, ConnectionState connection) => _connections.TryGetValue(connectionId, out var current) && ReferenceEquals(current, connection);

        private ConnectionState GetConnection(int connectionId)
        {
            if (_connections.TryGetValue(connectionId, out var connection))
                return connection;
            throw new KeyNotFoundException($"Protocol connection {connectionId} is not registered.");
        }

        private ulong TakeSessionId()
        {
            if (_allocateSessionId != null)
            {
                var allocated = _allocateSessionId();
                if (allocated == 0)
                    throw new InvalidOperationException("Protocol session allocator returned a zero identity.");
                return allocated;
            }
            if (_nextSessionId == 0 || _nextSessionId == ulong.MaxValue)
                throw new InvalidOperationException("Protocol session id range is exhausted.");
            return _nextSessionId++;
        }

        private void ThrowIfDisposed()
        {
            if (!HasCurrentLife)
                throw new ObjectDisposedException(nameof(RuntimeProtocolServerCoordinator));
            if (_sessionInvalidated)
                throw new InvalidOperationException("Protocol session was invalidated by required store lifecycle change.");
        }

        private class StoreState
        {
            public readonly NetStoreRef Reference;
            public readonly RuntimeStore Store;
            public readonly RuntimeStoreRevisionJournal Journal;
            public Action<RuntimeStoreCommittedBatch> BatchHandler;

            public StoreState(NetStoreRef reference, RuntimeStore store, RuntimeStoreRevisionJournal journal)
            {
                Reference = reference;
                Store = store;
                Journal = journal;
            }
        }

        private class ConnectionState
        {
            public RuntimeSessionServerHandshake Handshake;
            public readonly Dictionary<NetStoreRef, ConnectionStoreState> Stores = new();
            public RuntimeCheckpointBoundary? CheckpointBoundary;
            public RuntimeRecoveryCheckpoint RecoveryCheckpoint;
            public ulong JournalSendCursor;
            public ulong ServerCommandSequence;
            public bool LiveCommandsReady;
            public RuntimeCommandReplayWindow CommandReplays;
            public readonly Dictionary<RuntimeCoherentStreamIdentity, RuntimeCoherentSampleSender> CoherentSampleSenders = new();
            public readonly HashSet<RuntimeCoherentStreamIdentity> UsedCoherentSampleStreams = new();
        }

        private class ConnectionStoreState
        {
            public readonly RuntimeConnectionStoreReplicationState Replication;
            public readonly RuntimeConnectionStoreShadow Shadow = new();

            public ConnectionStoreState(RuntimeConnectionStoreReplicationState replication)
            {
                Replication = replication;
            }
        }
    }

    public readonly struct RtStoreAckData
    {
        public readonly ulong SessionId;
        public readonly NetStoreRef Store;
        public readonly ulong BaselineId;
        public readonly ulong DeliverySequence;

        public RtStoreAckData(ulong sessionId, NetStoreRef store, ulong baselineId, ulong deliverySequence)
        {
            SessionId = sessionId;
            Store = store;
            BaselineId = baselineId;
            DeliverySequence = deliverySequence;
        }
    }

    public readonly struct RuntimeReadyConnection
    {
        public readonly int ConnectionId;
        public readonly ulong SessionId;

        public RuntimeReadyConnection(int connectionId, ulong sessionId)
        {
            ConnectionId = connectionId;
            SessionId = sessionId;
        }
    }

    public readonly struct RtStoreResyncData
    {
        public readonly ulong SessionId;
        public readonly NetStoreRef Store;
        public readonly ulong BaselineId;
        public readonly ulong ExpectedDeliverySequence;

        public RtStoreResyncData(ulong sessionId, NetStoreRef store, ulong baselineId, ulong expectedDeliverySequence)
        {
            SessionId = sessionId;
            Store = store;
            BaselineId = baselineId;
            ExpectedDeliverySequence = expectedDeliverySequence;
        }
    }

    public readonly struct RtCommandJournalResyncData
    {
        public readonly ulong SessionId;
        public readonly string CheckpointGroupId;
        public readonly string CheckpointHash;
        public readonly ulong ExpectedCursor;
        public readonly bool ForceCheckpointBaseline;

        public RtCommandJournalResyncData(
            ulong sessionId,
            string checkpointGroupId,
            string checkpointHash,
            ulong expectedCursor,
            bool forceCheckpointBaseline = false)
        {
            SessionId = sessionId;
            CheckpointGroupId = checkpointGroupId;
            CheckpointHash = checkpointHash;
            ExpectedCursor = expectedCursor;
            ForceCheckpointBaseline = forceCheckpointBaseline;
        }
    }
}
