using DingoGameObjectsCMS.Sessions;
using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Transport;
using DingoUnityExtensions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    /// <summary>A replica or authority-local participant attached to one caller-owned transport.</summary>
    public class RuntimeStoreNetClient : IDisposable
    {
        private const double HANDSHAKE_TIMEOUT_SECONDS = 15d;
        private RuntimeProtocolContext _context;
        private RuntimeProtocolClientCoordinator _coordinator;
        private RuntimeSessionClientHandshake _localHandshake;
        private readonly RuntimeProtocolClientOutput _fixtureOutput;
        private readonly bool _sharesAuthority;
        private readonly string _expectedInstanceKey;
        private readonly HashSet<ushort> _retainedApplicationKinds = new();
        private IRuntimeTransport _transport;
        private RuntimeWireLink _link;
        private ulong _clientNonce;
        private ulong _lastGeneration;
        private bool _suspended;
        private bool _disposed;
        private bool _terminalReported;

        public event Action<string> TransportTerminated;
        public event Action<ushort, ArraySegment<byte>> ApplicationMessageReceived;
        public event Action<RuntimeCommandResult> CommandResultReceived;
        public event Action<RuntimeInputReceipt> InputReceiptReceived;
        public event Action<RuntimeTickInputReceiptEnvelope> TickInputReceiptReceived;
        public event Action<RuntimeTickInputBindingIdentity, RuntimeTickInputBindingRetirementReason> TickInputRetired;
        public event Action<RuntimeStateStreamFrame> StateStreamFrameReceived;
        public event Action<bool> ReplicaReadyChanged;

        public bool IsConnected => _link?.ControlSessionId > 0;
        public bool IsReplicaReady => _sharesAuthority ? !_suspended && IsConnected : _coordinator?.IsReplicaReady ?? false;
        public ulong SessionId => _link?.SessionId ?? _coordinator?.SessionId ?? 0;
        public Guid AuthorityGeneration { get; private set; }
        public int AssignedConnectionId { get; private set; } = -1;
        public RuntimeNetworkTelemetry Telemetry => _coordinator?.Telemetry;

        public RuntimeStoreNetClient(RuntimeProtocolContext context, ulong clientNonce, string expectedInstanceKey, bool sharesAuthority = false)
            : this(context, clientNonce, expectedInstanceKey, sharesAuthority, null)
        {
        }

        public static RuntimeStoreNetClient ForInMemory(RuntimeProtocolContext context, ulong clientNonce, RuntimeProtocolClientOutput output)
            => new(context, clientNonce, "protocol-fixture", false, output ?? throw new ArgumentNullException(nameof(output)));

        private RuntimeStoreNetClient(RuntimeProtocolContext context, ulong clientNonce, string expectedInstanceKey, bool sharesAuthority, RuntimeProtocolClientOutput fixtureOutput)
        {
            RuntimeStoreNetServer.ValidateInstanceKey(expectedInstanceKey);
            if (clientNonce == 0)
                throw new ArgumentOutOfRangeException(nameof(clientNonce));
            _clientNonce = clientNonce;
            _expectedInstanceKey = expectedInstanceKey;
            _sharesAuthority = sharesAuthority;
            _fixtureOutput = fixtureOutput;
            InstallRuntime(context);
            CoroutineParent.AddLateUpdater(this, Update, RuntimeStore.UPDATE_ORDER + 2);
        }

        public void AttachTransport(IRuntimeTransport transport)
        {
            if (_disposed || _fixtureOutput != null || _transport != null || transport == null)
                throw new InvalidOperationException("The client requires exactly one current transport.");
            if (_sharesAuthority && transport is not RuntimeInMemoryTransport)
                throw new ArgumentException("Only a local in-memory participant may share the authority Store.", nameof(transport));
            _transport = transport;
            _transport.EventReceived += OnTransportEvent;
        }

        public void SuspendRuntime()
        {
            _suspended = true;
            if (_link != null)
            {
                _link.SessionId = 0;
                _link.HandshakeDeadline = 0;
                _link.ClearAssembly();
            }
            RemoveRuntime();
        }

        public void ResumeRuntime(RuntimeProtocolContext context)
        {
            if (!_suspended || _disposed)
                throw new InvalidOperationException("Suspend the replica before installing a replacement runtime life.");
            _clientNonce = RuntimeStoreNetServer.CreateNonce();
            InstallRuntime(context);
            _suspended = false;
            if (_link != null)
                BeginHandshake();
        }

        public void BeginHandshake()
        {
            if (_disposed || _suspended)
                return;
            if (_link != null)
                _link.HandshakeDeadline = Time.realtimeSinceStartupAsDouble + HANDSHAKE_TIMEOUT_SECONDS;
            if (_sharesAuthority)
                SendHello(_localHandshake.BeginHello(), _clientNonce);
            else
                _coordinator?.BeginHandshake();
        }

        public void Disconnect() => Terminate("CMS participant disconnected.", closeTransport: true);

        /// <summary>Allows a life-transition control kind on the confirmed connection across Store suspension and re-handshake.</summary>
        public void AllowRetainedApplicationMessage(ushort kind)
        {
            if (kind == 0 || _disposed || _transport != null)
                throw new InvalidOperationException("Register retained application kinds before attaching the transport.");
            _retainedApplicationKinds.Add(kind);
        }

        public RuntimeTransportSendResult SendApplicationMessage(ushort kind, ArraySegment<byte> payload)
        {
            var link = _link;
            if (kind == 0 || link == null)
                return RuntimeTransportSendResult.Closed;
            var applicationSession = ApplicationSession(link, kind);
            if (applicationSession == 0)
                return RuntimeTransportSendResult.Closed;
            var limit = link.Transport.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered) - RuntimeWireCodec.HEADER_BYTES - sizeof(ushort);
            if (payload.Count > limit)
                return RuntimeTransportSendResult.TooLarge;
            return link.Send(new RtApplication { Kind = kind, Payload = payload }, AuthorityGeneration, applicationSession, RuntimeTransportDelivery.ReliableOrdered, false);
        }

        public ulong SendInput(GameRuntimeCommand command, uint expectedGeneration) => _coordinator?.SendInput(command, expectedGeneration) ?? 0;
        public bool ForgetInput(ulong sequence) => _coordinator?.ForgetInput(sequence) ?? false;
        public bool RegisterTickInputOutbox(RuntimeTickInputOutbox outbox) => _coordinator?.RegisterTickInputOutbox(outbox) ?? false;
        public RuntimeTickInputOutbox CreateTickInputOutbox<T>(RuntimeTickInputBindingIdentity binding, RuntimeTickInputOutboxLimits limits) where T : GameRuntimeComponent, ICommandLogic => _coordinator?.CreateTickInputOutbox<T>(binding, limits);
        public int SendTickInputs(double nowSeconds) => _coordinator?.SendTickInputs(nowSeconds) ?? 0;
        public bool RegisterCoherentSampleReceiver(RuntimeCoherentSampleReceiver receiver) => _coordinator?.RegisterCoherentSampleReceiver(receiver) ?? false;
        public bool RetireCoherentSampleStream(RuntimeCoherentStreamIdentity stream) => _coordinator?.RetireCoherentSampleStream(stream) ?? false;
        public RuntimeCoherentSampleReceiveResult ReceiveCoherentSampleFragment(RuntimeCoherentSampleFragment fragment, double nowSeconds) => _coordinator.ReceiveCoherentSampleFragment(fragment, nowSeconds);
        public int MaintainCoherentSamples(double nowSeconds) => _coordinator?.MaintainCoherentSamples(nowSeconds) ?? 0;
        public bool RequestCoherentRecovery(RuntimeCoherentStreamIdentity stream, double nowSeconds) => _coordinator?.RequestCoherentRecovery(stream, nowSeconds) ?? false;
        public bool ReceiveCoherentSampleRetired(RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason) => _coordinator?.ReceiveCoherentSampleRetired(stream, reason) ?? false;
        public ulong SendCommand(GameRuntimeCommand command, uint expectedGeneration) => _coordinator?.SendCommand(command, expectedGeneration) ?? 0;
        public bool ForgetCommand(ulong sequence) => _coordinator?.ForgetCommand(sequence) ?? false;
        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(bool resetWindow = false) => _coordinator?.CaptureTelemetry(resetWindow) ?? default;
        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(double windowSeconds, bool resetWindow = false) => _coordinator?.CaptureTelemetry(windowSeconds, resetWindow) ?? default;

        public void Tick(double now)
        {
            if (_disposed)
                return;
            var link = _link;
            if (link != null)
            {
                link.Maintain(now);
                if (link.Failure != null || link.HandshakeDeadline > 0 && now > link.HandshakeDeadline)
                {
                    Terminate(link.Failure ?? "CMS manifest handshake timed out.", closeTransport: true);
                    return;
                }
            }
            if (_context?.IsCurrent == true)
                _coordinator?.Tick(now);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CoroutineParent.RemoveLateUpdater(this);
            if (_transport != null)
                _transport.EventReceived -= OnTransportEvent;
            _transport = null;
            _link?.Clear();
            _link = null;
            _retainedApplicationKinds.Clear();
            RemoveRuntime();
        }

        private void Update() => Tick(Time.realtimeSinceStartupAsDouble);

        private ulong ApplicationSession(RuntimeWireLink link, ushort kind)
        {
            var retained = _retainedApplicationKinds.Contains(kind);
            return _context?.IsCurrent == true && !_suspended || retained && _suspended ? link.ApplicationSession(retained) : 0;
        }

        private void InstallRuntime(RuntimeProtocolContext context)
        {
            if (context?.IsCurrent != true)
                throw new ArgumentException("The protocol client requires a current runtime life.", nameof(context));
            _context = context;
            if (_sharesAuthority)
            {
                _localHandshake = new RuntimeSessionClientHandshake(_clientNonce, context.ClientExpectation);
                return;
            }
            var output = _fixtureOutput ?? new RuntimeProtocolClientOutput(
                SendHello,
                SendReady,
                (code, detail) => { if (_link != null) _link.Failure = $"CMS replica rejected manifest: {code} {detail}"; },
                value => Send(new RtStoreAck { SessionId = value.SessionId, Store = value.Store, BaselineId = value.BaselineId, DeliverySequence = value.DeliverySequence }),
                value => Send(new RtStoreResyncRequest { SessionId = value.SessionId, Store = value.Store, BaselineId = value.BaselineId, ExpectedDeliverySequence = value.ExpectedDeliverySequence }),
                value => Send(new RtCommandEnvelope { SessionId = SessionId, Value = value }),
                value => Send(new RtCommandJournalResyncRequest { SessionId = value.SessionId, CheckpointGroupId = value.CheckpointGroupId, CheckpointHash = value.CheckpointHash, ExpectedCursor = value.ExpectedCursor, ForceCheckpointBaseline = value.ForceCheckpointBaseline }),
                (session, value) => Send(new RtInputEnvelope { SessionId = session, Value = value }),
                (session, value) => Send(new RtCommandEnvelope { SessionId = session, Value = value }),
                (ulong session, in RuntimeCommandEnvelope envelope) => RuntimeCommandTransportBudget.Fits(session, envelope, RuntimeWireLink.MAX_CLIENT_LOGICAL_BYTES),
                value => Send(new RtTickInputPacket { Value = value }, RuntimeTransportDelivery.Unreliable),
                packet => RuntimeTickInputTransportBudget.Fits(packet, MaxPayload(RuntimeTransportDelivery.Unreliable)),
                proof => Send(new RtCoherentSampleDecoded { Value = proof }),
                proof => Send(new RtCoherentSampleApplied { Value = proof }),
                request => Send(new RtCoherentSampleRecovery { Value = request }),
                (stream, reason) => Send(new RtCoherentSampleRetired { Stream = stream, Reason = reason }),
                (binding, reason) => Send(new RtTickInputRetired { Binding = binding, Reason = reason }));
            _coordinator = new RuntimeProtocolClientCoordinator(context, output, _clientNonce);
            _coordinator.CommandResultReceived += value => CommandResultReceived?.Invoke(value);
            _coordinator.InputReceiptReceived += value => InputReceiptReceived?.Invoke(value);
            _coordinator.TickInputReceiptReceived += value => TickInputReceiptReceived?.Invoke(value);
            _coordinator.TickInputRetired += (binding, reason) => TickInputRetired?.Invoke(binding, reason);
            _coordinator.StateStreamFrameReceived += value => StateStreamFrameReceived?.Invoke(value);
            _coordinator.ReplicaReadyChanged += value => ReplicaReadyChanged?.Invoke(value);
            context.Life.GetInspection().ReadClientReplication = InspectReplication;
        }

        private void RemoveRuntime()
        {
            var coordinator = _coordinator;
            _coordinator = null;
            _localHandshake = null;
            var inspection = _context?.Life.FindInspection();
            if (inspection?.ReadClientReplication == InspectReplication)
                inspection.ReadClientReplication = null;
            coordinator?.Dispose();
        }

        private void OnTransportEvent(RuntimeTransportEvent value)
        {
            if (_disposed || !ReferenceEquals(value.Source, _transport))
                return;
            if (!value.Connection.IsValid || !ReferenceEquals(value.Source, value.Connection.Source))
                return;
            if (value.Kind == RuntimeTransportEventKind.ConnectFailed && _link == null)
            {
                if (value.Connection.Generation <= _lastGeneration)
                    return;
                _lastGeneration = value.Connection.Generation;
                _terminalReported = false;
                Terminate(value.Reason ?? "CMS transport connection failed.", closeTransport: false);
                return;
            }
            if (value.Kind == RuntimeTransportEventKind.Connected && _link == null && !_suspended)
            {
                if (value.Connection.Generation <= _lastGeneration)
                    return;
                _lastGeneration = value.Connection.Generation;
                if (_coordinator == null && _localHandshake == null && _context.IsCurrent)
                {
                    _clientNonce = RuntimeStoreNetServer.CreateNonce();
                    InstallRuntime(_context);
                }
                _terminalReported = false;
                _link = new RuntimeWireLink(_transport, value.Connection);
                BeginHandshake();
                return;
            }
            var link = _link;
            if (link == null || value.Connection != link.Connection)
                return;
            if (value.Kind == RuntimeTransportEventKind.Disconnected)
            {
                Terminate(value.Reason ?? "CMS authority disconnected.", closeTransport: false);
                return;
            }
            if (value.Kind == RuntimeTransportEventKind.Payload && link.Failure == null)
                Receive(link, value.Payload, value.Delivery, null);
        }

        private void Receive(RuntimeWireLink link, ArraySegment<byte> packet, RuntimeTransportDelivery delivery, RuntimeWireHeader? fragmentHeader)
        {
            var reader = new RuntimeWireReader(packet);
            if (!RuntimeWireCodec.TryReadHeader(reader, out var header))
            {
                link.Failure = "Truncated CMS packet header.";
                return;
            }
            if (header.Version != RuntimeWireCodec.VERSION)
            {
                link.Failure = $"CMS wire version mismatch: expected {RuntimeWireCodec.VERSION}, received {header.Version}.";
                return;
            }
            if (fragmentHeader.HasValue && (fragmentHeader.Value.Authority != header.Authority || fragmentHeader.Value.SessionId != header.SessionId || header.Kind is RuntimeWireKind.ReliableFragment or RuntimeWireKind.Application))
            {
                link.Failure = "CMS assembled datagram does not match its fragment identity.";
                return;
            }
            var expectedDelivery = header.Kind is RuntimeWireKind.TickInputOwnership or RuntimeWireKind.CoherentSampleFragment or RuntimeWireKind.StateStreamFrame ? RuntimeTransportDelivery.Unreliable : RuntimeTransportDelivery.ReliableOrdered;
            if (delivery != expectedDelivery || header.Authority == Guid.Empty || AuthorityGeneration != Guid.Empty && header.Authority != AuthorityGeneration)
                return;
            if (header.Kind == RuntimeWireKind.Application)
            {
                if (header.SessionId != 0 && reader.Remaining >= sizeof(ushort))
                {
                    var app = reader.Read<RtApplication>();
                    if (app.Kind != 0 && header.SessionId == ApplicationSession(link, app.Kind))
                        ApplicationMessageReceived?.Invoke(app.Kind, app.Payload);
                }
                return;
            }
            if (_suspended || _context?.IsCurrent != true)
                return;
            if (header.Kind == RuntimeWireKind.ReliableFragment)
            {
                if (link.SessionId != 0 && header.SessionId != link.SessionId)
                    return;
                if (RuntimeStoreNetServer.TryAssembleFragment(link, reader, header, RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES, out var assembled))
                    Receive(link, assembled, delivery, header);
                return;
            }
            if (header.Kind == RuntimeWireKind.SessionManifest)
            {
                if (link.SessionId == 0 && RuntimeStoreNetServer.TryDecode(reader, link, out RtSessionManifest manifest))
                    ReceiveManifest(link, header, manifest);
                return;
            }
            if (header.Kind == RuntimeWireKind.ProtocolReject)
            {
                if ((link.SessionId == header.SessionId || link.SessionId == 0) && RuntimeStoreNetServer.TryDecode(reader, link, out RtProtocolReject reject))
                {
                    _coordinator?.ReceiveReject(reject.Code, reject.Detail);
                    link.Failure = $"CMS authority rejected participant: {reject.Code} {reject.Detail}";
                }
                return;
            }
            if (_sharesAuthority || link.SessionId == 0 || header.SessionId != link.SessionId)
                return;
            Dispatch(link, reader, header.Kind);
        }

        private void ReceiveManifest(RuntimeWireLink link, in RuntimeWireHeader header, in RtSessionManifest manifest)
        {
            if (manifest.ClientNonce != _clientNonce)
                return;
            if (header.SessionId == 0 || manifest.SessionId != header.SessionId || manifest.AssignedConnectionId <= 0 || !string.Equals(manifest.InstanceKey, _expectedInstanceKey, StringComparison.Ordinal))
            {
                link.Failure = "CMS manifest does not match the requested instance, attempt and session.";
                return;
            }

            AuthorityGeneration = header.Authority;
            link.SessionId = manifest.SessionId;
            var result = _sharesAuthority
                ? _localHandshake.ReceiveManifest(manifest.SessionId, manifest.Descriptor, manifest.Assets, manifest.Stores)
                : _coordinator.ReceiveManifest(manifest.SessionId, manifest.Descriptor, manifest.Assets, manifest.Stores);
            if (!result.Accepted)
            {
                link.Failure ??= $"CMS manifest rejected: {result.RejectCode} {result.Detail}";
                return;
            }
            if (_sharesAuthority)
                SendReady(manifest.SessionId);
            if (link.ControlSessionId == 0)
                link.ControlSessionId = manifest.SessionId;
            link.HandshakeDeadline = 0;
            AssignedConnectionId = manifest.AssignedConnectionId;
            Debug.Log($"[DingoCMS] instance={_expectedInstanceKey} authority={AuthorityGeneration} session={SessionId} connection={AssignedConnectionId} manifest accepted");
        }

        private void Dispatch(RuntimeWireLink link, RuntimeWireReader reader, RuntimeWireKind kind)
        {
            var now = Time.realtimeSinceStartupAsDouble;
            switch (kind)
            {
                case RuntimeWireKind.BaselineChunk:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtBaselineChunk baseline))
                        _coordinator.ReceiveBaselineChunk(baseline.Value, now);
                    break;
                case RuntimeWireKind.CheckpointChunk:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCheckpointChunk checkpoint))
                        _coordinator.ReceiveCheckpointChunk(checkpoint.Value, now);
                    break;
                case RuntimeWireKind.StoreDelta:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtStoreDelta delta))
                        _coordinator.ReceiveDelta(RuntimeClientDeltaEnvelope.FromWire(delta), now);
                    break;
                case RuntimeWireKind.CommandResult:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCommandResult result))
                        _coordinator.ReceiveCommandResult(result.SessionId, new RuntimeCommandResult(result.ClientSequence, result.RejectCode));
                    break;
                case RuntimeWireKind.ServerCommandEnvelope:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtServerCommandEnvelope command))
                        _coordinator.ReceiveServerCommand(command.SessionId, command.Value);
                    break;
                case RuntimeWireKind.InputReceipt:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtInputReceipt input))
                        _coordinator.ReceiveInputReceipt(input.SessionId, input.Value);
                    break;
                case RuntimeWireKind.StateStreamFrame:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtStateStreamFrame state))
                        _coordinator.ReceiveStateStream(new RtStateStreamFrameData(state.SessionId, state.Store, state.StreamTypeId, state.Sequence, state.SimulationTick, state.Payload));
                    break;
                case RuntimeWireKind.TickInputOwnership:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtTickInputOwnership ownership))
                        _coordinator.ReceiveTickInputOwnership(ownership.Value);
                    break;
                case RuntimeWireKind.TickInputReceipt:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtTickInputReceipt receipt))
                        _coordinator.ReceiveTickInputReceipt(receipt.Value);
                    break;
                case RuntimeWireKind.TickInputRetired:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtTickInputRetired inputRetired))
                        _coordinator.RetireTickInput(inputRetired.Binding, inputRetired.Reason, false);
                    break;
                case RuntimeWireKind.CoherentSampleFragment:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCoherentSampleFragment fragment))
                        _coordinator.ReceiveCoherentSampleFragment(fragment.Value, now);
                    break;
                case RuntimeWireKind.CoherentSampleRetired:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCoherentSampleRetired retired))
                        _coordinator.ReceiveCoherentSampleRetired(retired.Stream, retired.Reason);
                    break;
                case RuntimeWireKind.CoherentSampleRetirement:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCoherentSampleRetirement retirement))
                        _coordinator.ReceiveCoherentSampleRetirement(retirement.Value, now);
                    break;
                case RuntimeWireKind.CommandJournalBatch:
                    if (RuntimeStoreNetServer.TryDecode(reader, link, out RtCommandJournalBatch journal))
                        ReceiveJournalBatch(link, journal);
                    break;
                default:
                    link.Failure = $"Unsupported authority CMS message kind {(ushort)kind}.";
                    break;
            }
        }

        private void ReceiveJournalBatch(RuntimeWireLink link, in RtCommandJournalBatch journal)
        {
            RuntimeCommandJournalBatch batch;
            try
            {
                batch = RuntimeCommandJournalWireCodec.FromWire(journal);
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException or OverflowException)
            {
                link.Failure = $"Malformed CMS journal batch: {error.Message}";
                return;
            }
            _coordinator.ReceiveJournalBatch(batch);
        }

        private void SendHello(RuntimeSessionDescriptor descriptor, ulong nonce) => Send(new RtSessionHello { ExpectedInstanceKey = _expectedInstanceKey, ClientNonce = nonce, Descriptor = descriptor }, hello: true);
        private void SendReady(ulong sessionId) => Send(new RtSessionReady { SessionId = sessionId });
        private int MaxPayload(RuntimeTransportDelivery delivery) => _transport?.GetMaxPayloadBytes(delivery) ?? 0;

        private void Send<T>(T message, RuntimeTransportDelivery delivery = RuntimeTransportDelivery.ReliableOrdered, bool hello = false) where T : struct
        {
            var link = _link;
            if (link == null)
                return;
            var allowFragment = hello || typeof(T) == typeof(RtCommandEnvelope) || typeof(T) == typeof(RtInputEnvelope);
            var result = link.Send(message, hello ? Guid.Empty : AuthorityGeneration, hello ? 0 : link.SessionId, delivery, allowFragment);
            if (result != RuntimeTransportSendResult.Accepted && (delivery == RuntimeTransportDelivery.ReliableOrdered || result == RuntimeTransportSendResult.Closed))
                link.Failure ??= $"CMS {typeof(T).Name} send failed: {result}.";
        }

        private void Terminate(string reason, bool closeTransport)
        {
            if (_terminalReported || _disposed)
                return;
            _terminalReported = true;
            var link = _link;
            link?.Clear();
            _link = null;
            AssignedConnectionId = -1;
            AuthorityGeneration = Guid.Empty;
            try
            {
                RemoveRuntime();
            }
            finally
            {
                if (closeTransport && link != null)
                    link.Transport.Disconnect(link.Connection);
            }
            TransportTerminated?.Invoke(reason);
        }

        private JObject InspectReplication(RuntimeStore store, int? connectionId)
        {
            if (AssignedConnectionId < 0 || connectionId.HasValue && AssignedConnectionId != connectionId.Value)
                return new JObject { ["ok"] = true, ["state"] = "connection-unavailable" };
            return new JObject { ["ok"] = true, ["state"] = IsReplicaReady ? "ready" : "awaiting-baseline", ["instanceKey"] = _expectedInstanceKey, ["authorityGeneration"] = AuthorityGeneration.ToString(), ["connectionId"] = AssignedConnectionId, ["session"] = SessionId, ["transportGeneration"] = _link?.Connection.Generation, ["localStoreRevision"] = store.StoreRevision };
        }
    }
}
