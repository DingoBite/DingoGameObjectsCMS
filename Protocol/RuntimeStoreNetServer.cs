using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Transport;
using DingoUnityExtensions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    /// <summary>One CMS authority and its transport listeners. The caller owns transport start, polling and stop.</summary>
    public class RuntimeStoreNetServer : IDisposable
    {
        private const double HANDSHAKE_TIMEOUT_SECONDS = 15d;
        private readonly Dictionary<IRuntimeTransport, RuntimeWireListener> _transports = new();
        private readonly Dictionary<(IRuntimeTransport, RuntimeTransportConnection), int> _connections = new();
        private readonly Dictionary<int, RuntimeWireLink> _links = new();
        private readonly List<int> _maintenance = new();
        private readonly HashSet<ushort> _retainedApplicationKinds = new();
        private RuntimeProtocolServerCoordinator _coordinator;
        private RuntimeSessionLife _life;
        private bool _disposed;
        private bool _suspended;
        private int _nextConnectionId;
        private int _localConnection;
        private double _lastStateStreamTickTime;

        /// <summary>The owning game confirms the participant before the first Store publication.</summary>
        public Func<int, ulong, bool> AdmitParticipant { get; set; }
        /// <summary>Optionally schedules a decoded remote command. Its continuation is single-use and bound to the receiving link and life.</summary>
        public Action<int, ulong, RuntimeCommandEnvelope, Action<RuntimeCommandEnvelope>> ScheduleRemoteCommand { get; set; }
        public string InstanceKey { get; }
        public Guid AuthorityGeneration { get; }
        public bool IsSessionInvalidated => _coordinator?.IsSessionInvalidated ?? true;
        public RuntimeNetworkTelemetry Telemetry => _coordinator?.Telemetry;
        private bool IsCurrent => !_disposed && _coordinator != null && _life.IsCurrent;

        public event Action<int, RuntimeTransportEvent> TransportConnected;
        public event Action<int, string> TransportDisconnected;
        public event Action<int, ushort, ArraySegment<byte>> ApplicationMessageReceived;
        public event Action<int, ulong> ConnectionReady;
        public event Action<int, ulong, RuntimeCommandResult> CommandResultProduced;
        public event Action<int> ConnectionRemoved;
        public event Action<int, NetStoreRef, RuntimeConnectionStoreReplicationState> BaselineStarted;
        public event Action<RuntimeInputReceipt> InputReceiptReceived;
        public event Action<double> StateStreamSendTick;

        public RuntimeStoreNetServer(RuntimeProtocolContext context, string instanceKey, Guid authorityGeneration)
        {
            ValidateInstanceKey(instanceKey);
            if (authorityGeneration == Guid.Empty)
                throw new ArgumentException("An authority requires a nonzero generation.", nameof(authorityGeneration));
            InstanceKey = instanceKey;
            AuthorityGeneration = authorityGeneration;
            ResumeRuntime(context);
            _lastStateStreamTickTime = Time.realtimeSinceStartupAsDouble;
            CoroutineParent.AddLateUpdater(this, Update, RuntimeStore.UPDATE_ORDER + 3);
        }

        public void AttachTransport(IRuntimeTransport transport, bool sharesAuthority = false)
        {
            if (_disposed || transport == null || !_transports.TryAdd(transport, new RuntimeWireListener(sharesAuthority)))
                throw new InvalidOperationException("The listener must be current, non-null and unattached.");
            if (sharesAuthority && transport is not RuntimeInMemoryTransport)
            {
                _transports.Remove(transport);
                throw new ArgumentException("Only a local in-memory listener may share the authority Store.", nameof(transport));
            }
            transport.EventReceived += OnTransportEvent;
        }

        public void SuspendRuntime()
        {
            var coordinator = _coordinator;
            if (coordinator == null)
                return;
            _coordinator = null;
            _suspended = true;
            var inspection = _life.FindInspection();
            if (inspection?.ReadServerReplication == InspectReplication)
                inspection.ReadServerReplication = null;
            foreach (var link in _links.Values)
            {
                link.SessionId = 0;
                link.ClientNonce = 0;
                link.ClearAssembly();
            }
            coordinator.Dispose();
        }

        public void ResumeRuntime(RuntimeProtocolContext context)
        {
            if (_disposed || _coordinator != null || context?.Life?.IsCurrent != true)
                throw new InvalidOperationException("The authority requires a current unbound runtime life.");
            var output = new RuntimeProtocolServerOutput(
                SendManifest,
                Reject,
                (id, value) => Send(id, new RtBaselineChunk { Value = value }),
                SendDelta,
                (id, result) => SendCommandResult(id, _links[id].SessionId, result),
                (in RuntimeReliableDeltaTransportEnvelope envelope) => RuntimeReliableDeltaTransportBudget.Measure(envelope, RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES).Fits,
                (in RuntimeBaselineChunk header) => RuntimeBaselineChunkTransportBudget.GetPayloadCapacity(header, RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES),
                null,
                (id, batch) => Send(id, RuntimeCommandJournalWireCodec.ToWire(batch)),
                (id, chunk) => Send(id, new RtCheckpointChunk { Value = chunk }),
                (id, manifest) => RuntimeSessionManifestTransportBudget.Validate(BuildManifest(id, manifest), RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES),
                batch => RuntimeJournalTransportBudget.Fits(batch, RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES),
                (id, session, receipt) => Send(id, new RtInputReceipt { SessionId = session, Value = receipt }),
                SendCommandResult,
                (id, session, command) => Send(id, new RtServerCommandEnvelope { SessionId = session, Value = command }),
                (ulong session, in RuntimeCommandEnvelope envelope) => RuntimeServerCommandTransportBudget.Fits(session, envelope, RuntimeWireLink.MAX_LOGICAL_RELIABLE_BYTES),
                SendTickOwnership,
                (id, receipt) => Send(id, new RtTickInputReceipt { Value = receipt }),
                (id, binding, reason) => Send(id, new RtTickInputRetired { Binding = binding, Reason = reason }),
                (id, fragment) => Send(id, new RtCoherentSampleFragment { Value = fragment }, RuntimeTransportDelivery.Unreliable),
                id => _links.TryGetValue(id, out var link) ? RuntimeCoherentSampleTransportBudget.GetPayloadBudget(link.Transport.GetMaxPayloadBytes(RuntimeTransportDelivery.Unreliable)) : 0,
                (id, stream, reason) => Send(id, new RtCoherentSampleRetired { Stream = stream, Reason = reason }),
                (id, retirement) => Send(id, new RtCoherentSampleRetirement { Value = retirement }),
                TryAdmitParticipant)
            {
                TrySendStateStream = SendStateStreamMessage
            };
            _life = context.Life;
            _coordinator = new RuntimeProtocolServerCoordinator(context, output, allocateSessionId: CreateNonce);
            _coordinator.ConnectionReady += OnReady;
            _coordinator.ConnectionRemoved += id => ConnectionRemoved?.Invoke(id);
            _coordinator.ConnectionInvalidated += Disconnect;
            _coordinator.BaselineStarted += (id, store, state) => BaselineStarted?.Invoke(id, store, state);
            _coordinator.InputReceiptReceived += value => InputReceiptReceived?.Invoke(value);
            _life.GetInspection().ReadServerReplication = InspectReplication;
            _suspended = false;
            foreach (var pair in _links)
            {
                pair.Value.HandshakeDeadline = Time.realtimeSinceStartupAsDouble + HANDSHAKE_TIMEOUT_SECONDS;
                _coordinator.AddConnection(pair.Key);
            }
        }

        /// <summary>Allows a life-transition control kind on the confirmed connection across Store suspension and re-handshake.</summary>
        public void AllowRetainedApplicationMessage(ushort kind)
        {
            if (kind == 0 || _disposed || _transports.Count != 0)
                throw new InvalidOperationException("Register retained application kinds before attaching transports.");
            _retainedApplicationKinds.Add(kind);
        }

        public RuntimeTransportSendResult SendApplicationMessage(int connectionId, ushort kind, ArraySegment<byte> payload)
        {
            if (kind == 0 || !_links.TryGetValue(connectionId, out var link))
                return RuntimeTransportSendResult.Closed;
            var applicationSession = ApplicationSession(link, kind);
            if (applicationSession == 0)
                return RuntimeTransportSendResult.Closed;
            var limit = link.Transport.GetMaxPayloadBytes(RuntimeTransportDelivery.ReliableOrdered) - RuntimeWireCodec.HEADER_BYTES - sizeof(ushort);
            if (payload.Count > limit)
                return RuntimeTransportSendResult.TooLarge;
            return link.Send(new RtApplication { Kind = kind, Payload = payload }, AuthorityGeneration, applicationSession, RuntimeTransportDelivery.ReliableOrdered, false);
        }

        public void Disconnect(int connectionId)
        {
            if (!_links.TryGetValue(connectionId, out var link))
                return;
            CloseLink(connectionId, link, link.Failure ?? "CMS disconnected the participant.");
        }

        public void Tick(double now)
        {
            if (_disposed)
                return;
            _maintenance.Clear();
            _maintenance.AddRange(_links.Keys);
            for (var index = 0; index < _maintenance.Count; index++)
            {
                var id = _maintenance[index];
                if (!_links.TryGetValue(id, out var link))
                    continue;
                link.Maintain(now);
                if (link.Failure != null || link.HandshakeDeadline > 0 && now > link.HandshakeDeadline)
                    CloseLink(id, link, link.Failure ?? link.Rejection ?? "CMS participant handshake timed out.");
            }
            if (!IsCurrent || _coordinator.IsSessionInvalidated)
                return;
            _coordinator.MaintainTickInputs(now);
            if (now - _lastStateStreamTickTime < RuntimeStateStreamProtocol.SEND_INTERVAL_SECONDS)
                return;
            _lastStateStreamTickTime = now;
            StateStreamSendTick?.Invoke(now);
        }

        public IReadOnlyList<RuntimeReadyConnection> GetReadyConnections() => _coordinator?.GetReadyConnections() ?? Array.Empty<RuntimeReadyConnection>();
        public RuntimeSessionHandshakeResult SendStateStream(int connectionId, RuntimeStateStreamFrame frame) => _coordinator.SendStateStream(connectionId, frame);
        public ulong SendInput(GameRuntimeCommand command, uint expectedGeneration) => _coordinator?.SendInput(command, expectedGeneration, _localConnection) ?? 0;
        public bool ForgetInput(ulong sequence) => _coordinator?.ForgetInput(sequence) ?? false;
        public bool RegisterCoherentSampleSender(int connectionId, RuntimeCoherentSampleSender sender) => _coordinator?.RegisterCoherentSampleSender(connectionId, sender) ?? false;
        public RuntimeCoherentSampleSendResult SendCoherentSample(RuntimeCoherentSampleSender sender, RuntimeCoherentSampleLease sample, RuntimeCoherentSampleInputProofSet inputs) => _coordinator.SendCoherentSample(sender, sample, inputs);
        public bool RetireCoherentSampleStream(int connectionId, RuntimeCoherentStreamIdentity stream, RuntimeCoherentSampleRetirementReason reason = RuntimeCoherentSampleRetirementReason.OwnerRetired) => _coordinator?.RetireCoherentSampleStream(connectionId, stream, reason) ?? false;
        public int SendServerCommand(GameRuntimeCommand command, uint expectedGeneration, IReadOnlyList<int> recipients) => _coordinator?.SendServerCommand(command, expectedGeneration, recipients) ?? 0;
        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(bool resetWindow = false) => _coordinator?.CaptureTelemetry(resetWindow) ?? default;
        public RuntimeNetworkTelemetrySnapshot CaptureTelemetry(double windowSeconds, bool resetWindow = false) => _coordinator?.CaptureTelemetry(windowSeconds, resetWindow) ?? default;
        public void RequestBaseline(int connectionId, in NetStoreRef store) => _coordinator?.RequestBaseline(connectionId, store);
        public RuntimeInterestRefreshResult RefreshInterest(int connectionId, in NetStoreRef store) => _coordinator?.RefreshInterest(connectionId, store) ?? default;
        public int RefreshInterest(int connectionId) => _coordinator?.RefreshInterest(connectionId) ?? 0;
        public int RefreshInterestAll() => _coordinator?.RefreshInterestAll() ?? 0;
        public bool TryGetConnectionStoreState(int connectionId, in NetStoreRef store, out RuntimeConnectionStoreReplicationState state)
        {
            state = null;
            return _coordinator?.TryGetConnectionStoreState(connectionId, store, out state) == true;
        }
        public bool TryGetAuthoritativeStore(in NetStoreRef store, out RuntimeStore value)
        {
            value = null;
            return IsCurrent && _life.Context.Stores.TryGetRuntimeStore(store.StoreId, store.StoreGeneration, StoreRealm.Server, out value);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CoroutineParent.RemoveLateUpdater(this);
            foreach (var transport in _transports.Keys)
            {
                transport.EventReceived -= OnTransportEvent;
            }
            try
            {
                SuspendRuntime();
            }
            finally
            {
                foreach (var link in _links.Values)
                {
                    link.Clear();
                }
                _transports.Clear();
                _retainedApplicationKinds.Clear();
                AdmitParticipant = null;
                ScheduleRemoteCommand = null;
                _connections.Clear();
                _links.Clear();
                _maintenance.Clear();
            }
        }

        private void Update() => Tick(Time.realtimeSinceStartupAsDouble);

        private ulong ApplicationSession(RuntimeWireLink link, ushort kind)
        {
            var retained = _retainedApplicationKinds.Contains(kind);
            return IsCurrent || retained && _suspended ? link.ApplicationSession(retained) : 0;
        }

        private void OnTransportEvent(RuntimeTransportEvent value)
        {
            if (_disposed || !_transports.TryGetValue(value.Source, out var listener) || !value.Connection.IsValid || !ReferenceEquals(value.Source, value.Connection.Source))
                return;
            var key = (value.Source, value.Connection);
            if (value.Kind == RuntimeTransportEventKind.Connected)
            {
                if (listener.HasRetired(value.Connection) || _connections.ContainsKey(key))
                    return;
                var id = checked(++_nextConnectionId);
                var link = new RuntimeWireLink(value.Source, value.Connection) { ConnectedEvent = value, HandshakeDeadline = Time.realtimeSinceStartupAsDouble + HANDSHAKE_TIMEOUT_SECONDS };
                _connections.Add(key, id);
                _links.Add(id, link);
                if (IsCurrent)
                    _coordinator.AddConnection(id);
                else
                    Reject(id, RuntimeProtocolRejectCode.SessionNotReady, "Authority is preparing its Store life.");
                return;
            }
            if (!_connections.TryGetValue(key, out var connectionId) || !_links.TryGetValue(connectionId, out var current))
                return;
            if (value.Kind == RuntimeTransportEventKind.Disconnected)
            {
                RemoveLink(connectionId, current, value.Reason);
                return;
            }
            if (value.Kind == RuntimeTransportEventKind.Payload && current.Rejection == null && current.Failure == null)
                Receive(connectionId, current, value.Payload, value.Delivery, listener.SharesAuthority, null);
        }

        private void Receive(int id, RuntimeWireLink link, ArraySegment<byte> packet, RuntimeTransportDelivery delivery, bool sharesAuthority, RuntimeWireHeader? fragmentHeader)
        {
            var reader = new RuntimeWireReader(packet);
            if (!RuntimeWireCodec.TryReadHeader(reader, out var header))
            {
                link.Failure = "Truncated CMS packet header.";
                return;
            }
            if (header.Version != RuntimeWireCodec.VERSION)
            {
                Reject(id, RuntimeProtocolRejectCode.ProtocolVersionMismatch, $"Expected CMS wire version {RuntimeWireCodec.VERSION}, received {header.Version}.");
                return;
            }
            var expectedDelivery = header.Kind == RuntimeWireKind.TickInputPacket ? RuntimeTransportDelivery.Unreliable : RuntimeTransportDelivery.ReliableOrdered;
            if (expectedDelivery != delivery)
                return;
            if (fragmentHeader.HasValue && (fragmentHeader.Value.Authority != header.Authority || fragmentHeader.Value.SessionId != header.SessionId || header.Kind is not (RuntimeWireKind.SessionHello or RuntimeWireKind.CommandEnvelope or RuntimeWireKind.InputEnvelope)))
            {
                link.Failure = "CMS assembled client datagram does not match its fragment identity.";
                return;
            }
            if (header.Kind == RuntimeWireKind.ReliableFragment)
            {
                if (IsCurrent && (header.Authority == Guid.Empty && header.SessionId == 0 && link.SessionId == 0 || header.Authority == AuthorityGeneration && link.SessionId != 0 && header.SessionId == link.SessionId))
                {
                    if (TryAssembleFragment(link, reader, header, RuntimeWireLink.MAX_CLIENT_LOGICAL_BYTES, out var assembled))
                        Receive(id, link, assembled, delivery, sharesAuthority, header);
                }
                return;
            }
            if (header.Kind == RuntimeWireKind.Application)
            {
                if (header.Authority == AuthorityGeneration && header.SessionId != 0 && reader.Remaining >= sizeof(ushort))
                {
                    var app = reader.Read<RtApplication>();
                    if (app.Kind != 0 && header.SessionId == ApplicationSession(link, app.Kind))
                        ApplicationMessageReceived?.Invoke(id, app.Kind, app.Payload);
                }
                return;
            }
            if (!IsCurrent)
                return;
            if (header.Kind == RuntimeWireKind.SessionHello)
            {
                if (header.Authority != Guid.Empty || header.SessionId != 0 || link.SessionId != 0)
                    return;
                if (TryDecode(reader, link, out RtSessionHello hello))
                    ReceiveHello(id, link, hello, sharesAuthority);
                return;
            }
            if (header.Authority != AuthorityGeneration || link.SessionId == 0 || header.SessionId != link.SessionId)
                return;
            Dispatch(id, link, reader, header.Kind, sharesAuthority);
        }

        private void ReceiveHello(int id, RuntimeWireLink link, in RtSessionHello hello, bool sharesAuthority)
        {
            if (!string.Equals(hello.ExpectedInstanceKey, InstanceKey, StringComparison.Ordinal))
            {
                Reject(id, RuntimeProtocolRejectCode.InvalidEnvelope, $"Expected instance '{hello.ExpectedInstanceKey}', endpoint serves '{InstanceKey}'.");
                return;
            }
            if (hello.ClientNonce == 0)
            {
                Reject(id, RuntimeProtocolRejectCode.InvalidEnvelope, "CMS Hello requires a nonzero attempt nonce.");
                return;
            }
            link.ClientNonce = hello.ClientNonce;
            var result = _coordinator.ReceiveHello(id, hello.Descriptor, hello.ClientNonce);
            if (result.Accepted && !link.Observed)
            {
                link.Observed = true;
                if (sharesAuthority)
                    _localConnection = id;
                TransportConnected?.Invoke(id, link.ConnectedEvent);
            }
        }

        private void Dispatch(int id, RuntimeWireLink link, RuntimeWireReader reader, RuntimeWireKind kind, bool sharesAuthority)
        {
            if (kind == RuntimeWireKind.SessionReady)
            {
                if (TryDecode(reader, link, out RtSessionReady ready))
                    _coordinator.ReceiveReady(id, ready.SessionId, sharesAuthority);
                return;
            }
            if (kind == RuntimeWireKind.ProtocolReject)
            {
                if (TryDecode(reader, link, out RtProtocolReject reject))
                    link.Failure = $"Participant rejected CMS: {reject.Code} {reject.Detail}";
                return;
            }
            if (sharesAuthority)
                return;
            var now = Time.realtimeSinceStartupAsDouble;
            switch (kind)
            {
                case RuntimeWireKind.StoreAck:
                    if (TryDecode(reader, link, out RtStoreAck ack))
                        _coordinator.ReceiveAck(id, new RtStoreAckData(ack.SessionId, ack.Store, ack.BaselineId, ack.DeliverySequence));
                    break;
                case RuntimeWireKind.StoreResyncRequest:
                    if (TryDecode(reader, link, out RtStoreResyncRequest resync))
                        _coordinator.ReceiveResync(id, new RtStoreResyncData(resync.SessionId, resync.Store, resync.BaselineId, resync.ExpectedDeliverySequence));
                    break;
                case RuntimeWireKind.CommandJournalResyncRequest:
                    if (TryDecode(reader, link, out RtCommandJournalResyncRequest journal))
                        _coordinator.ReceiveJournalResync(id, new RtCommandJournalResyncData(journal.SessionId, journal.CheckpointGroupId, journal.CheckpointHash, journal.ExpectedCursor, journal.ForceCheckpointBaseline));
                    break;
                case RuntimeWireKind.CommandEnvelope:
                    if (TryDecode(reader, link, out RtCommandEnvelope command))
                        ReceiveRemoteCommand(id, link, command, now);
                    break;
                case RuntimeWireKind.InputEnvelope:
                    if (TryDecode(reader, link, out RtInputEnvelope input))
                        _coordinator.ReceiveInput(id, input.SessionId, input.Value, now);
                    break;
                case RuntimeWireKind.TickInputPacket:
                    if (TryDecode(reader, link, out RtTickInputPacket tickInput))
                        _coordinator.ReceiveTickInput(id, tickInput.Value, now);
                    break;
                case RuntimeWireKind.CoherentSampleDecoded:
                    if (TryDecode(reader, link, out RtCoherentSampleDecoded decoded))
                        _coordinator.ReceiveCoherentDecoded(id, decoded.Value, now);
                    break;
                case RuntimeWireKind.CoherentSampleApplied:
                    if (TryDecode(reader, link, out RtCoherentSampleApplied applied))
                        _coordinator.ReceiveCoherentApplied(id, applied.Value, now);
                    break;
                case RuntimeWireKind.CoherentSampleRecovery:
                    if (TryDecode(reader, link, out RtCoherentSampleRecovery recovery))
                        _coordinator.ReceiveCoherentRecovery(id, recovery.Value, now);
                    break;
                case RuntimeWireKind.CoherentSampleRetired:
                    if (TryDecode(reader, link, out RtCoherentSampleRetired retired))
                        _coordinator.ReceiveCoherentSampleRetired(id, retired.Stream, retired.Reason);
                    break;
                case RuntimeWireKind.TickInputRetired:
                    if (TryDecode(reader, link, out RtTickInputRetired tickRetired))
                        _coordinator.ReceiveTickInputRetired(id, tickRetired.Binding, tickRetired.Reason);
                    break;
                default:
                    link.Failure = $"Unsupported client CMS message kind {(ushort)kind}.";
                    break;
            }
        }

        private void ReceiveRemoteCommand(int id, RuntimeWireLink link, RtCommandEnvelope command, double now)
        {
            var schedule = ScheduleRemoteCommand;
            if (schedule == null || command.SessionId != link.SessionId || command.Value.ClientSequence == 0)
            {
                _coordinator.ReceiveCommand(id, command.SessionId, command.Value, now);
                return;
            }

            var owner = _coordinator;
            var delivered = false;
            schedule(id, command.SessionId, command.Value, envelope =>
            {
                if (delivered || !IsCurrent || !ReferenceEquals(owner, _coordinator) || !_links.TryGetValue(id, out var current) || !ReferenceEquals(current, link) || current.SessionId != command.SessionId || current.Failure != null || current.Rejection != null)
                    return;
                delivered = true;
                owner.ReceiveCommand(id, command.SessionId, envelope, Time.realtimeSinceStartupAsDouble);
            });
        }

        private RuntimeTransportSendResult Send<T>(int id, T message, RuntimeTransportDelivery delivery = RuntimeTransportDelivery.ReliableOrdered) where T : struct
        {
            if (!_links.TryGetValue(id, out var link))
                return RuntimeTransportSendResult.Closed;
            var result = link.Send(message, AuthorityGeneration, link.SessionId, delivery, allowFragment: true);
            if (result != RuntimeTransportSendResult.Accepted && (delivery == RuntimeTransportDelivery.ReliableOrdered || result == RuntimeTransportSendResult.Closed))
                link.Failure ??= $"CMS {typeof(T).Name} send failed: {result}.";
            return result;
        }

        private bool TryAdmitParticipant(int id, ulong sessionId)
        {
            return _links.TryGetValue(id, out var link) && link.SessionId == sessionId && link.Failure == null && link.Rejection == null
                && (AdmitParticipant?.Invoke(id, sessionId) ?? true) && IsCurrent && _links.TryGetValue(id, out var current) && ReferenceEquals(link, current)
                && link.SessionId == sessionId && link.Failure == null && link.Rejection == null;
        }

        private void OnReady(int id, ulong sessionId)
        {
            if (!_links.TryGetValue(id, out var link) || link.Failure != null)
                return;
            if (link.ControlSessionId == 0)
                link.ControlSessionId = sessionId;
            link.HandshakeDeadline = 0;
            Debug.Log($"[DingoCMS] instance={InstanceKey} authority={AuthorityGeneration} session={sessionId} connection={id} adapter={link.Transport.GetType().Name} ready");
            ConnectionReady?.Invoke(id, sessionId);
        }

        private RtSessionManifest BuildManifest(int id, RuntimeSessionManifestSnapshot manifest)
        {
            var message = manifest.ToWireManifest();
            message.AssignedConnectionId = id;
            message.InstanceKey = InstanceKey;
            message.ClientNonce = _links[id].ClientNonce;
            return message;
        }

        private void SendManifest(int id, RuntimeSessionManifestSnapshot manifest)
        {
            var message = BuildManifest(id, manifest);
            _links[id].SessionId = message.SessionId;
            Send(id, message);
        }

        private void Reject(int id, RuntimeProtocolRejectCode code, string detail)
        {
            if (!_links.TryGetValue(id, out var link) || link.Rejection != null)
                return;
            link.Rejection = $"CMS rejected participant: {code} {detail}";
            link.HandshakeDeadline = Time.realtimeSinceStartupAsDouble + 5d;
            Send(id, new RtProtocolReject { Code = code, Detail = detail });
            Debug.Log($"[DingoCMS] instance={InstanceKey} authority={AuthorityGeneration} connection={id} reject={code} detail={detail}");
        }

        private void SendDelta(int id, RuntimeClientDeltaEnvelope delta) => Send(id, new RtStoreDelta { Kind = delta.Kind, SessionId = delta.SessionId, Store = delta.Store, BaselineId = delta.BaselineId, DeliverySequence = delta.DeliverySequence, FromRevision = delta.FromRevision, ToRevision = delta.ToRevision, Payload = delta.Payload });
        private void SendCommandResult(int id, ulong sessionId, RuntimeCommandResult result)
        {
            Send(id, new RtCommandResult { SessionId = sessionId, ClientSequence = result.ClientSequence, RejectCode = result.RejectCode });
            CommandResultProduced?.Invoke(id, sessionId, result);
        }
        private RuntimeTransportSendResult SendStateStreamMessage(int id, RtStateStreamFrameData value) => Send(id, new RtStateStreamFrame { SessionId = value.SessionId, Store = value.Store, StreamTypeId = value.StreamTypeId, Sequence = value.Sequence, SimulationTick = value.SimulationTick, Payload = value.Payload }, RuntimeTransportDelivery.Unreliable);

        private void SendTickOwnership(int id, RuntimeTickInputOwnershipAck ack)
        {
            if (!_links.TryGetValue(id, out var link))
                return;
            var limit = link.Transport.GetMaxPayloadBytes(RuntimeTransportDelivery.Unreliable);
            var count = Math.Min(ack.SparseRetainedSequences.Count, RuntimeTickInputPacketCodec.MAX_UNITS);
            while (count >= 0)
            {
                var message = new RtTickInputOwnership { Value = new RuntimeTickInputOwnershipAck(ack.Binding, ack.RetainedThrough, ack.SparseRetainedSequences.Take(count).ToArray()) };
                if (RuntimeTickInputTransportBudget.FitsControl(message, limit))
                {
                    Send(id, message, RuntimeTransportDelivery.Unreliable);
                    return;
                }
                count = count == 0 ? -1 : count / 2;
            }
            link.Failure = "Transport cannot carry a tick-input ownership header.";
        }

        private void CloseLink(int id, RuntimeWireLink link, string reason)
        {
            try
            {
                RemoveLink(id, link, reason);
            }
            finally
            {
                link.Transport.Disconnect(link.Connection);
            }
        }

        private void RemoveLink(int id, RuntimeWireLink link, string reason)
        {
            link.Clear();
            _links.Remove(id);
            _connections.Remove((link.Transport, link.Connection));
            _transports[link.Transport].Retire(link.Connection);
            if (_localConnection == id)
                _localConnection = 0;
            try
            {
                if (IsCurrent)
                    _coordinator.RemoveConnection(id);
            }
            finally
            {
                if (link.Observed)
                    TransportDisconnected?.Invoke(id, reason ?? "CMS transport connection closed.");
            }
        }

        private JObject InspectReplication(RuntimeStore store, int? connectionId)
        {
            var ready = GetReadyConnections();
            var result = new JObject { ["ok"] = true, ["instanceKey"] = InstanceKey, ["authorityGeneration"] = AuthorityGeneration.ToString() };
            if (!connectionId.HasValue)
            {
                result["state"] = ready.Count == 0 ? "no-ready-connections" : "connected";
                result["connections"] = new JArray(ready.Select(value => value.ConnectionId));
                return result;
            }
            result["connectionId"] = connectionId.Value;
            if (!_links.TryGetValue(connectionId.Value, out var link) || link.ControlSessionId == 0)
                result["state"] = "connection-unavailable";
            else
            {
                result["session"] = link.SessionId;
                result["transportGeneration"] = link.Connection.Generation;
                result["state"] = "store-channel-unavailable";
                if (TryGetConnectionStoreState(connectionId.Value, new NetStoreRef(store.Id, store.StoreGeneration), out var state))
                {
                    result["state"] = "connected";
                    result["baselineId"] = state.BaselineId;
                    result["storeRevision"] = state.StoreRevision;
                    result["projectedRevision"] = state.ProjectedRevision;
                    result["acknowledgedRevision"] = state.AcknowledgedRevision;
                    result["projectedObjects"] = state.ProjectedMembershipCount;
                    result["acknowledgedObjects"] = state.AcknowledgedMembershipCount;
                    result["pendingReliable"] = state.PendingReliableCount;
                }
            }
            return result;
        }

        internal static ulong CreateNonce()
        {
            var value = BinaryPrimitives.ReadUInt64LittleEndian(Guid.NewGuid().ToByteArray());
            return value == 0 ? CreateNonce() : value;
        }

        internal static void ValidateInstanceKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) > RuntimeWireCodec.MAX_INSTANCE_KEY_BYTES)
                throw new ArgumentException($"A CMS instance key must use 1–{RuntimeWireCodec.MAX_INSTANCE_KEY_BYTES} UTF-8 bytes.", nameof(key));
        }

        internal static bool TryAssembleFragment(RuntimeWireLink link, RuntimeWireReader reader, in RuntimeWireHeader header, int maxBytes, out ArraySegment<byte> assembled)
        {
            try
            {
                return link.AcceptFragment(reader, header, Time.realtimeSinceStartupAsDouble, out assembled, maxBytes);
            }
            catch (Exception error) when (error is FormatException or EndOfStreamException or ArgumentException or OverflowException)
            {
                assembled = default;
                link.Failure = $"Malformed CMS reliable fragment: {error.Message}";
                return false;
            }
        }

        internal static bool TryDecode<T>(RuntimeWireReader reader, RuntimeWireLink link, out T value) where T : struct
        {
            try
            {
                value = reader.Read<T>();
                reader.RequireEnd();
                return true;
            }
            catch (Exception error) when (error is FormatException or EndOfStreamException or ArgumentException or OverflowException)
            {
                value = default;
                link.Failure = $"Malformed CMS {typeof(T).Name}: {error.Message}";
                return false;
            }
        }
    }

    internal class RuntimeWireListener
    {
        private const int RETIRED_CAPACITY = 256;
        private readonly Queue<RuntimeTransportConnection> _order = new();
        private readonly HashSet<RuntimeTransportConnection> _retired = new();
        public readonly bool SharesAuthority;

        public RuntimeWireListener(bool sharesAuthority) => SharesAuthority = sharesAuthority;

        public bool HasRetired(RuntimeTransportConnection connection) => _retired.Contains(connection);

        public void Retire(RuntimeTransportConnection connection)
        {
            if (!_retired.Add(connection))
                return;
            _order.Enqueue(connection);
            if (_order.Count > RETIRED_CAPACITY)
                _retired.Remove(_order.Dequeue());
        }
    }
}
