using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Replay;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public enum RuntimeTickInputReceiveResult : byte { Accepted = 1, Duplicate = 2, UnknownBinding = 3, InvalidAuthority = 4, Conflict = 5, WindowExceeded = 6, Retired = 7 }
    public enum RuntimeTickInputBindingRetirementReason : byte { OwnerRetired = 1, ConnectionRemoved = 2, Conflict = 3, WindowExceeded = 4, RepairExpired = 5, HandlerFailed = 6 }

    /// <summary>Explicit transport retention limits. Repair age applies to an observed required gap, never to idle held input.</summary>
    public readonly struct RuntimeTickInputServerPolicy
    {
        public readonly int MaximumRetainedUnits;
        public readonly int MaximumRetainedOrigins;
        public readonly int MaximumRetainedBytes;
        public readonly ulong MaximumSequenceAhead;
        public readonly double MaximumRepairSeconds;

        public RuntimeTickInputServerPolicy(int maximumRetainedUnits, int maximumRetainedOrigins, int maximumRetainedBytes, ulong maximumSequenceAhead, double maximumRepairSeconds)
        {
            if (maximumRetainedUnits <= 0 || maximumRetainedOrigins <= 0 || maximumRetainedBytes <= 0 || maximumSequenceAhead == 0 || double.IsNaN(maximumRepairSeconds) || double.IsInfinity(maximumRepairSeconds) || maximumRepairSeconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumRetainedUnits), "Tick input requires finite positive explicit retention and repair limits.");
            MaximumRetainedUnits = maximumRetainedUnits;
            MaximumRetainedOrigins = maximumRetainedOrigins;
            MaximumRetainedBytes = maximumRetainedBytes;
            MaximumSequenceAhead = maximumSequenceAhead;
            MaximumRepairSeconds = maximumRepairSeconds;
        }
    }

    /// <summary>One trusted admitted unit is executable; all other groups in the original typed command are data only.</summary>
    public readonly struct RuntimeTickInputExecutionContext
    {
        public readonly RuntimeInputExecutionContext Input;
        public readonly RuntimeTickInputUnitDescriptor Unit;
        public readonly RuntimeInputConsumptionKind Kind;
        public readonly RuntimeTickInputServerAssignment Assignment;
        public int SenderConnectionId => Input.SenderConnectionId;
        public RuntimeCommandAuthority Authority => Input.Authority;

        public RuntimeTickInputExecutionContext(in RuntimeCommandAuthority authority, RuntimeTickInputUnitDescriptor unit, RuntimeInputConsumptionKind kind, RuntimeTickInputServerAssignment assignment)
        {
            Input = new RuntimeInputExecutionContext(authority, unit.Unit.Sequence);
            Unit = unit;
            Kind = kind;
            Assignment = assignment;
        }
    }

    public class RuntimeTickInputCompletion
    {
        private readonly RuntimeTickInputServerCoordinator _owner;
        public readonly RuntimeTickInputServerRegistration Registration;
        public readonly RuntimeTickInputUnitDescriptor Unit;
        public readonly RuntimeTickInputServerAssignment Assignment;
        public RuntimeInputCompletionState State { get; private set; }
        public IReadOnlyList<RuntimeStore> Stores { get; private set; } = Array.Empty<RuntimeStore>();
        public bool IsCurrent => _owner.IsCurrent(this);
        public bool IsPending => State == RuntimeInputCompletionState.Pending && IsCurrent;

        public RuntimeTickInputCompletion(RuntimeTickInputServerCoordinator owner, RuntimeTickInputServerRegistration registration, RuntimeTickInputUnitDescriptor unit, RuntimeTickInputServerAssignment assignment)
        {
            _owner = owner;
            Registration = registration;
            Unit = unit;
            Assignment = assignment;
        }

        public void Reject(RuntimeCommandRejectCode code) => _owner.Reject(this, code);

        public void Processed(params RuntimeStore[] stores)
        {
            if (!IsPending)
                return;
            if (!_owner.TryOwnProcessedStores(this, stores, out var owned))
                return;
            Stores = owned.Length == 0 ? Array.Empty<RuntimeStore>() : Array.AsReadOnly(owned);
            State = RuntimeInputCompletionState.Processed;
            _owner.ScheduleCompletion();
        }

        public void Finish(RuntimeInputCompletionState state) => State = state;
    }

    /// <summary>Server-established actor lifetime. The client cannot create or replace this registration by sending a packet.</summary>
    public class RuntimeTickInputServerRegistration : IDisposable
    {
        private Action _dispose;
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly int SenderConnectionId;
        public readonly uint TypeId;
        public readonly RuntimeInputConsumptionSchema Consumption;
        public readonly RuntimeTickInputServerPolicy Policy;
        public readonly RuntimeCommandRatePolicy RatePolicy;
        public readonly Func<bool> Current;
        public readonly Func<RuntimeTickInputUnitDescriptor, RuntimeTickInputServerAssignment> AssignFirstOpenTick;
        public readonly Func<GameRuntimeCommand, RuntimeCommandAuthority, RuntimeCommandRejectCode> Validate;
        public readonly Action<GameRuntimeCommand, RuntimeTickInputExecutionContext, RuntimeTickInputCompletion> Bind;
        public bool IsActive => _dispose != null;

        public RuntimeTickInputServerRegistration(RuntimeTickInputBindingIdentity binding, int senderConnectionId, uint typeId, RuntimeInputConsumptionSchema consumption, RuntimeTickInputServerPolicy policy, RuntimeCommandRatePolicy ratePolicy, Func<bool> current, Func<RuntimeTickInputUnitDescriptor, RuntimeTickInputServerAssignment> assignFirstOpenTick, Func<GameRuntimeCommand, RuntimeCommandAuthority, RuntimeCommandRejectCode> validate, Action<GameRuntimeCommand, RuntimeTickInputExecutionContext, RuntimeTickInputCompletion> bind, Action dispose)
        {
            Binding = binding;
            SenderConnectionId = senderConnectionId;
            TypeId = typeId;
            Consumption = consumption;
            Policy = policy;
            RatePolicy = ratePolicy;
            Current = current;
            AssignFirstOpenTick = assignFirstOpenTick;
            Validate = validate;
            Bind = bind;
            _dispose = dispose;
        }

        public void Dispose() { var dispose = _dispose; _dispose = null; dispose?.Invoke(); }
    }

    public class RuntimeTickInputServerOrigin
    {
        public readonly RuntimeTickInputOriginIdentity Identity;
        public readonly ulong ClientTick;
        public readonly ulong FirstUnitSequence;
        public readonly ulong LastUnitSequence;
        public readonly byte[] Payload;
        public readonly string Fingerprint;
        public int References;

        public RuntimeTickInputServerOrigin(RuntimeTickInputOriginBundle bundle)
        {
            Identity = bundle.Origin;
            ClientTick = bundle.ClientTick;
            FirstUnitSequence = bundle.FirstUnitSequence;
            LastUnitSequence = bundle.LastUnitSequence;
            Payload = bundle.Payload;
            Fingerprint = RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(Payload));
        }
    }

    public class RuntimeTickInputServerUnit
    {
        public readonly RuntimeTickInputWireUnit Wire;
        public readonly RuntimeInputUnitSchema Schema;
        public readonly RuntimeTickInputServerOrigin Origin;
        public readonly RuntimeCommandAuthority Authority;
        public readonly Action<RuntimeTickInputReceiptEnvelope> Receipt;
        public readonly Func<bool> ConnectionCurrent;
        public readonly double FirstSeen;
        public RuntimeTickInputCompletion Completion;
        public RuntimeTickInputReceiptEnvelope FinalReceipt;
        public RuntimeTickInputUnitConsumption Consumption;
        public bool Delivered;
        public bool Terminal;
        public int StoreBudgetBytes;
        public RuntimeInputStoreRevision[] Dependencies = Array.Empty<RuntimeInputStoreRevision>();

        public RuntimeTickInputServerUnit(RuntimeTickInputWireUnit wire, RuntimeInputUnitSchema schema, RuntimeTickInputServerOrigin origin, in RuntimeCommandAuthority authority, Action<RuntimeTickInputReceiptEnvelope> receipt, Func<bool> connectionCurrent, double firstSeen)
        {
            Wire = wire;
            Schema = schema;
            Origin = origin;
            Authority = authority;
            Receipt = receipt;
            ConnectionCurrent = connectionCurrent;
            FirstSeen = firstSeen;
        }
    }

    public class RuntimeTickInputServerBinding
    {
        public readonly RuntimeTickInputServerRegistration Registration;
        public readonly Dictionary<ulong, RuntimeTickInputServerOrigin> Origins = new();
        public readonly SortedDictionary<ulong, RuntimeTickInputServerUnit> Units = new();
        public readonly Dictionary<ulong, ulong> RequiredSuccessors = new();
        public readonly Dictionary<uint, ulong> LatestContinuousOrigins = new();
        public readonly Dictionary<ulong, string> PacketFingerprints = new();
        public readonly Queue<ulong> PacketOrder = new();
        public readonly Dictionary<NetStoreRef, ulong> CommittedStores = new();
        public readonly HashSet<NetStoreRef> RetainedStoreReferences = new();
        public ulong RetainedThrough;
        public ulong TerminalThrough;
        public ulong RequiredDeliveredThrough;
        public ulong ProducedThrough;
        public ulong RequiredFrontier;
        public ulong PrunedOriginThrough;
        public int RetainedBytes;
        public int PendingContinuousCount;
        public int ZeroReferenceOriginCount;
        public double GapStarted;
        public bool HasGap;
        public bool HasAdmittedPacket;
        public double RateTokens;
        public double RateTime;
        public bool RateInitialized;

        public RuntimeTickInputServerBinding(RuntimeTickInputServerRegistration registration) { Registration = registration; }
    }

    /// <summary>Owns unreliable input admission, ordered delivery and exact final receipts. The domain supplies clocks and simulation.</summary>
    public class RuntimeTickInputServerCoordinator : IDisposable
    {
        private const int MAX_COMPLETION_FLUSH_PASSES = 64;
        private const int UNIT_RETAINED_BYTES = 256;
        private const int ORIGIN_RETAINED_BYTES = 128;
        private const int STORE_RETAINED_BYTES = 256;
        private readonly Dictionary<RuntimeTickInputBindingIdentity, RuntimeTickInputServerBinding> _bindings = new();
        private readonly Dictionary<RuntimeTickInputBindingIdentity, int> _usedBindings = new();
        private readonly int _maximumRegistrations;
        private bool _disposed, _scheduled, _flushing, _reschedule;
        private bool _drainRequested;
        private int _dispatchDepth;
        public readonly RuntimeCommandSchemaRegistry Schema;
        public event Action<RuntimeTickInputServerRegistration, RuntimeTickInputBindingRetirementReason> BindingRetired;
        public event Action<RuntimeTickInputServerRegistration, RuntimeTickInputUnitConsumption> UnitFinalized;
        public int BindingCount => _bindings.Count;

        public RuntimeSessionLife Life { get; }
        private readonly RuntimeNetworkPatchCodecContext _codec;

        public RuntimeTickInputServerCoordinator(RuntimeCommandSchemaRegistry schema, int maximumRegistrations = 256, RuntimeSessionLife life = null)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            Life = life;
            _codec = life == null ? RuntimeNetworkPatchCodecContext.PayloadOnly : RuntimeNetworkPatchCodecContext.ForLife(life, StoreRealm.Server);
            if (!schema.IsSealed)
                throw new ArgumentException("Tick input schemas must be sealed.", nameof(schema));
            if (maximumRegistrations <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumRegistrations));
            _maximumRegistrations = maximumRegistrations;
        }

        public RuntimeTickInputServerRegistration Register<T>(RuntimeTickInputBindingIdentity binding, int senderConnectionId, Action<T, RuntimeTickInputExecutionContext, RuntimeTickInputCompletion> binder, RuntimeCommandValidator<T> validator, Func<RuntimeTickInputUnitDescriptor, RuntimeTickInputServerAssignment> assignFirstOpenTick, RuntimeTickInputServerPolicy policy, RuntimeCommandRatePolicy ratePolicy, Func<bool> isCurrent) where T : GameRuntimeComponent, ICommandLogic
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeTickInputServerCoordinator));
            if (!binding.IsValid || binder == null || validator == null || assignFirstOpenTick == null || isCurrent == null || policy.MaximumRetainedUnits <= 0 || double.IsNaN(ratePolicy.MessagesPerSecond) || double.IsInfinity(ratePolicy.MessagesPerSecond) || ratePolicy.MessagesPerSecond <= 0 || ratePolicy.Burst <= 0)
                throw new ArgumentException("Tick input registration requires an authoritative binding, typed executor and explicit valid policies.");
            if (_usedBindings.ContainsKey(binding))
                throw new InvalidOperationException("A retired or active tick input binding cannot be reused; establish a new registration epoch.");
            if (_usedBindings.Count >= _maximumRegistrations)
                throw new InvalidOperationException("Tick input registration history exhausted its bounded session budget.");
            var consumption = Schema.GetConsumption(typeof(T));
            RuntimeTickInputServerRegistration registration = null;
            registration = new RuntimeTickInputServerRegistration(binding, senderConnectionId, consumption.TypeId, consumption, policy, ratePolicy, isCurrent, assignFirstOpenTick, (command, authority) => command.TryGet<T>(out var component) ? validator(component, authority) : RuntimeCommandRejectCode.MalformedPayload, (command, context, completion) => binder(command.Get<T>(), context, completion), () => RetireRegistration(registration));
            _bindings.Add(binding, new RuntimeTickInputServerBinding(registration));
            _usedBindings.Add(binding, senderConnectionId);
            return registration;
        }

        public bool TryGetRegistration(RuntimeTickInputBindingIdentity binding, out RuntimeTickInputServerRegistration registration)
        {
            registration = _bindings.TryGetValue(binding, out var state) ? state.Registration : null;
            return registration != null && registration.IsActive;
        }

        /// <summary>A journal must observe the exact registration before any packet admission, including facts later pruned from transport caches.</summary>
        public bool CanAttachConsumptionJournal(RuntimeTickInputServerRegistration registration)
        {
            return !_disposed && registration != null && _bindings.TryGetValue(registration.Binding, out var state) && ReferenceEquals(state.Registration, registration) && !state.HasAdmittedPacket && Current(state) && !state.HasAdmittedPacket;
        }

        /// <summary>Retires only the authenticated sender's current exact binding; a client cannot establish its replacement.</summary>
        public bool RetireBinding(RuntimeTickInputBindingIdentity binding, int senderConnectionId, RuntimeTickInputBindingRetirementReason reason)
        {
            if (_disposed || !RuntimeProtocolEnumValidation.IsDefined(reason) || !_bindings.TryGetValue(binding, out var state) || !state.Registration.IsActive || state.Registration.SenderConnectionId != senderConnectionId)
                return false;
            Retire(state, reason);
            return true;
        }

        /// <summary>Closes all matching cohort registrations and pending completions before the first retirement observer runs.</summary>
        public int RetireBindings(IReadOnlyList<RuntimeTickInputBindingIdentity> bindings, int senderConnectionId, RuntimeTickInputBindingRetirementReason reason)
        {
            if (_disposed || bindings == null || !RuntimeProtocolEnumValidation.IsDefined(reason))
                return 0;
            var retired = new List<RuntimeTickInputServerBinding>();
            foreach (var binding in bindings)
            {
                if (_bindings.TryGetValue(binding, out var state) && state.Registration.IsActive && state.Registration.SenderConnectionId == senderConnectionId && Detach(state))
                    retired.Add(state);
            }
            foreach (var state in retired)
            {
                NotifyRetired(state, reason);
            }
            return retired.Count;
        }

        public RuntimeTickInputReceiveResult Receive(RuntimeTickInputPacket packet, in RuntimeCommandAuthority authority, double nowSeconds, Action<RuntimeTickInputOwnershipAck> ownershipAck, Action<RuntimeTickInputReceiptEnvelope> receipt, Func<bool> connectionCurrent)
        {
            if (_disposed)
                return RuntimeTickInputReceiveResult.Retired;
            if (packet == null || !FiniteTime(nowSeconds) || ownershipAck == null || receipt == null || connectionCurrent == null)
                throw new ArgumentException("Tick input receive requires a packet, finite time and owner callbacks.");
            if (!_bindings.TryGetValue(packet.Identity.Binding, out var state))
                return RuntimeTickInputReceiveResult.UnknownBinding;
            if (!Current(state) || !CallbackCurrent(connectionCurrent))
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                return RuntimeTickInputReceiveResult.Retired;
            }
            if (state.HasGap && nowSeconds - state.GapStarted >= state.Registration.Policy.MaximumRepairSeconds)
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.RepairExpired);
                return RuntimeTickInputReceiveResult.Retired;
            }
            var registration = state.Registration;
            var scoped = authority.WithExpectedStoreGeneration(registration.Binding.Actor.Store.StoreGeneration);
            if (authority.SenderConnectionId != registration.SenderConnectionId || !authority.SessionReady || !scoped.AllowsStoreGeneration(registration.Binding.Actor.Store.StoreGeneration) || !scoped.CanAccessObject(registration.Binding.Actor))
                return RuntimeTickInputReceiveResult.InvalidAuthority;
            if (!Current(state) || !CallbackCurrent(connectionCurrent) || !Current(state))
                return RuntimeTickInputReceiveResult.Retired;
            if (packet.CommandTypeId != registration.TypeId)
                return Conflict(state);
            if (packet.ProducedThrough > state.TerminalThrough && packet.ProducedThrough - state.TerminalThrough > registration.Policy.MaximumSequenceAhead)
                return WindowExceeded(state);
            var fingerprint = RuntimeReplayHash.ToHex(RuntimeReplayHash.CalculateSha256(RuntimeTickInputPacketCodec.Encode(packet)));
            if (state.PacketFingerprints.TryGetValue(packet.Identity.Sequence, out var knownPacket) && knownPacket != fingerprint)
                return Conflict(state);
            var origins = new Dictionary<ulong, RuntimeTickInputServerOrigin>();
            var additions = new List<(RuntimeTickInputWireUnit Wire, RuntimeInputUnitSchema Schema, RuntimeTickInputServerOrigin Origin)>();
            foreach (var bundle in packet.Origins)
            {
                var hasNewUnit = bundle.Units.Any(unit => unit.Descriptor.Unit.Sequence > state.TerminalThrough && !state.Units.ContainsKey(unit.Descriptor.Unit.Sequence));
                if (!hasNewUnit && !state.Origins.ContainsKey(bundle.Origin.Sequence))
                    continue;
                var origin = new RuntimeTickInputServerOrigin(bundle);
                if (origin.LastUnitSequence - origin.FirstUnitSequence + 1 > (ulong)registration.Consumption.Units.Count)
                    return Conflict(state);
                if (state.Origins.TryGetValue(bundle.Origin.Sequence, out var knownOrigin))
                {
                    if (knownOrigin.ClientTick != origin.ClientTick || knownOrigin.Fingerprint != origin.Fingerprint || knownOrigin.FirstUnitSequence != origin.FirstUnitSequence || knownOrigin.LastUnitSequence != origin.LastUnitSequence)
                        return Conflict(state);
                    origin = knownOrigin;
                }
                else
                {
                    if (origin.Identity.Sequence <= state.PrunedOriginThrough || ConflictsWithOrigin(state, origins, origin))
                        return Conflict(state);
                    origins.Add(bundle.Origin.Sequence, origin);
                }
                foreach (var wire in bundle.Units)
                {
                    var descriptor = wire.Descriptor;
                    if (state.Units.TryGetValue(descriptor.Unit.Sequence, out var knownUnit))
                    {
                        if (!SameUnit(knownUnit.Wire, wire))
                            return Conflict(state);
                        continue;
                    }
                    if (descriptor.Unit.Sequence <= state.TerminalThrough)
                        continue;
                    var group = FindUnitSchema(registration.Consumption, descriptor.GroupId);
                    if (group == null || group.Kind == RuntimeInputConsumptionKind.Continuous && wire.PreviousRequiredUnitSequence != 0 || group.Kind == RuntimeInputConsumptionKind.OrderedTransition && (wire.PreviousRequiredUnitSequence < state.RequiredDeliveredThrough || descriptor.Unit.Sequence < state.RequiredDeliveredThrough || descriptor.Unit.Sequence > packet.RequiredFrontier))
                        return Conflict(state);
                    if (group.Kind == RuntimeInputConsumptionKind.OrderedTransition && (state.RequiredSuccessors.TryGetValue(wire.PreviousRequiredUnitSequence, out var successor) && successor != descriptor.Unit.Sequence || additions.Any(value => value.Schema.Kind == RuntimeInputConsumptionKind.OrderedTransition && value.Wire.PreviousRequiredUnitSequence == wire.PreviousRequiredUnitSequence)))
                        return Conflict(state);
                    additions.Add((wire, group, origin));
                }
            }
            foreach (var addition in additions.Where(value => value.Schema.Kind == RuntimeInputConsumptionKind.OrderedTransition))
            {
                var predecessor = addition.Wire.PreviousRequiredUnitSequence;
                if (state.Units.TryGetValue(predecessor, out var knownPredecessor) && knownPredecessor.Schema.Kind != RuntimeInputConsumptionKind.OrderedTransition || additions.Any(value => value.Wire.Descriptor.Unit.Sequence == predecessor && value.Schema.Kind != RuntimeInputConsumptionKind.OrderedTransition))
                    return Conflict(state);
            }
            if (state.Units.TryGetValue(packet.RequiredFrontier, out var knownFrontier) && knownFrontier.Schema.Kind != RuntimeInputConsumptionKind.OrderedTransition || additions.Any(value => value.Wire.Descriptor.Unit.Sequence == packet.RequiredFrontier && value.Schema.Kind != RuntimeInputConsumptionKind.OrderedTransition))
                return Conflict(state);
            Prune(state, additions.Count, origins.Count, additions.Count * UNIT_RETAINED_BYTES + origins.Values.Sum(value => value.Payload.Length + ORIGIN_RETAINED_BYTES), new HashSet<RuntimeTickInputServerOrigin>(additions.Select(value => value.Origin)));
            var extraBytes = additions.Count * UNIT_RETAINED_BYTES + origins.Values.Sum(value => value.Payload.Length + ORIGIN_RETAINED_BYTES);
            if (state.Units.Count + additions.Count > registration.Policy.MaximumRetainedUnits || state.Origins.Count + origins.Count > registration.Policy.MaximumRetainedOrigins || (long)state.RetainedBytes + extraBytes > registration.Policy.MaximumRetainedBytes)
                return WindowExceeded(state);
            state.HasAdmittedPacket = true;
            foreach (var origin in origins.Values)
            {
                state.Origins.Add(origin.Identity.Sequence, origin);
                state.ZeroReferenceOriginCount++;
                state.RetainedBytes += origin.Payload.Length + ORIGIN_RETAINED_BYTES;
            }
            foreach (var addition in additions)
            {
                var unit = new RuntimeTickInputServerUnit(addition.Wire, addition.Schema, addition.Origin, scoped, receipt, connectionCurrent, nowSeconds);
                state.Units.Add(addition.Wire.Descriptor.Unit.Sequence, unit);
                if (addition.Schema.Kind == RuntimeInputConsumptionKind.Continuous)
                    state.PendingContinuousCount++;
                state.RetainedBytes += UNIT_RETAINED_BYTES;
                if (addition.Origin.References++ == 0)
                    state.ZeroReferenceOriginCount--;
                if (addition.Schema.Kind == RuntimeInputConsumptionKind.OrderedTransition)
                    state.RequiredSuccessors.Add(addition.Wire.PreviousRequiredUnitSequence, addition.Wire.Descriptor.Unit.Sequence);
            }
            state.ProducedThrough = Math.Max(state.ProducedThrough, packet.ProducedThrough);
            state.RequiredFrontier = Math.Max(state.RequiredFrontier, packet.RequiredFrontier);
            RememberPacket(state, packet.Identity.Sequence, fingerprint);
            while (state.RetainedThrough != ulong.MaxValue && state.Units.ContainsKey(state.RetainedThrough + 1))
            {
                state.RetainedThrough++;
            }
            try { ownershipAck(new RuntimeTickInputOwnershipAck(registration.Binding, state.RetainedThrough, state.RetainedThrough == state.ProducedThrough ? Array.Empty<ulong>() : state.Units.Keys.Where(value => value > state.RetainedThrough).ToArray())); }
            catch (Exception error) { Debug.LogException(error); Retire(state, RuntimeTickInputBindingRetirementReason.HandlerFailed); return RuntimeTickInputReceiveResult.Retired; }
            if (!Current(state))
                return RuntimeTickInputReceiveResult.Retired;
            if (additions.Count > 0)
                _drainRequested = true;
            if (_dispatchDepth == 0 && Current(state))
                DrainAll(nowSeconds);
            foreach (var active in _bindings.Values.ToArray())
            {
                UpdateGap(active, nowSeconds);
            }
            return additions.Count == 0 ? RuntimeTickInputReceiveResult.Duplicate : RuntimeTickInputReceiveResult.Accepted;
        }

        public void Tick(double nowSeconds)
        {
            if (_disposed)
                return;
            if (!FiniteTime(nowSeconds))
                throw new ArgumentOutOfRangeException(nameof(nowSeconds));
            foreach (var state in _bindings.Values.ToArray())
            {
                if (!Current(state))
                    Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                else if (state.HasGap && nowSeconds - state.GapStarted >= state.Registration.Policy.MaximumRepairSeconds)
                    Retire(state, RuntimeTickInputBindingRetirementReason.RepairExpired);
            }
        }

        public bool TryGetTerminalStatus(RuntimeTickInputUnitIdentity unit, out RuntimeTickInputUnitConsumption status)
        {
            status = default;
            if (!_bindings.TryGetValue(unit.Binding, out var state) || !state.Units.TryGetValue(unit.Sequence, out var entry) || !entry.Terminal)
                return false;
            status = entry.Consumption;
            return true;
        }

        public bool IsCurrent(RuntimeTickInputCompletion completion)
        {
            if (completion == null || !_bindings.TryGetValue(completion.Registration.Binding, out var state) || !ReferenceEquals(state.Registration, completion.Registration) || !state.Units.TryGetValue(completion.Unit.Unit.Sequence, out var entry) || !ReferenceEquals(entry.Completion, completion) || entry.Terminal)
                return false;
            return OwnsEntry(state, entry) && ReferenceEquals(entry.Completion, completion) && !entry.Terminal;
        }

        public bool TryOwnProcessedStores(RuntimeTickInputCompletion completion, RuntimeStore[] stores, out RuntimeStore[] owned)
        {
            owned = Array.Empty<RuntimeStore>();
            if (!IsCurrent(completion))
                return false;
            var state = _bindings[completion.Registration.Binding];
            if (stores?.Length > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES)
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.WindowExceeded);
                return false;
            }
            owned = stores == null || stores.Length == 0 ? Array.Empty<RuntimeStore>() : stores.Distinct().ToArray();
            var bytes = checked(owned.Length * STORE_RETAINED_BYTES);
            Prune(state, 0, 0, bytes, null);
            if ((long)state.RetainedBytes + bytes > state.Registration.Policy.MaximumRetainedBytes)
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.WindowExceeded);
                owned = Array.Empty<RuntimeStore>();
                return false;
            }
            state.Units[completion.Unit.Unit.Sequence].StoreBudgetBytes = bytes;
            state.RetainedBytes += bytes;
            return true;
        }

        public void Reject(RuntimeTickInputCompletion completion, RuntimeCommandRejectCode code)
        {
            if (!RuntimeTickInputCanonical.IsRejectCode(code))
                throw new ArgumentException("Tick input rejection requires a known failure code.", nameof(code));
            if (!IsCurrent(completion))
                return;
            if (completion.State == RuntimeInputCompletionState.Processed)
            {
                Retire(_bindings[completion.Registration.Binding], RuntimeTickInputBindingRetirementReason.HandlerFailed);
                return;
            }
            if (completion.State == RuntimeInputCompletionState.Pending)
                FinishUnit(_bindings[completion.Registration.Binding], completion.Unit.Unit.Sequence, code, Array.Empty<RuntimeInputStoreRevision>());
        }

        public void ScheduleCompletion()
        {
            if (_disposed)
                return;
            if (_flushing)
            {
                _reschedule = true;
                return;
            }
            if (_scheduled)
                return;
            _scheduled = true;
            CoroutineParent.AddLateUpdater(this, FlushCompletions, RuntimeStore.UPDATE_ORDER + 1);
        }

        public void FlushCompletions()
        {
            if (_disposed)
                return;
            if (_flushing)
            {
                _reschedule = true;
                return;
            }
            CoroutineParent.RemoveLateUpdater(this);
            _scheduled = false;
            _flushing = true;
            try
            {
                foreach (var state in _bindings.Values.ToArray())
                {
                    if (!Current(state))
                    {
                        Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                        continue;
                    }
                    foreach (var entry in UncommittedCandidates(state).ToArray())
                    {
                        if (!_bindings.TryGetValue(state.Registration.Binding, out var current) || !ReferenceEquals(current, state) || !state.Registration.IsActive)
                            break;
                        if (!entry.Terminal && !CallbackCurrent(entry.ConnectionCurrent))
                        {
                            Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                            break;
                        }
                    }
                }
                var processed = new List<RuntimeTickInputServerUnit>();
                foreach (var state in _bindings.Values.ToArray())
                {
                    if (!_bindings.TryGetValue(state.Registration.Binding, out var current) || !ReferenceEquals(current, state))
                        continue;
                    foreach (var entry in UncommittedCandidates(state).ToArray())
                    {
                        if (entry.Completion?.State == RuntimeInputCompletionState.Processed && IsCurrent(entry.Completion))
                            processed.Add(entry);
                    }
                }
                var stores = processed.SelectMany(entry => entry.Completion.Stores).Where(store => store != null).Distinct().ToArray();
                var failures = new HashSet<RuntimeStore>();
                var quiescent = false;
                for (var pass = 0; pass < MAX_COMPLETION_FLUSH_PASSES && !_disposed; pass++)
                {
                    var changed = false;
                    foreach (var store in stores)
                    {
                        if (_disposed)
                            break;
                        if (failures.Contains(store))
                            continue;
                        if (!Active(store))
                        {
                            failures.Add(store);
                            continue;
                        }
                        try { changed |= store.FlushToQuiescence() > 0; }
                        catch (Exception error) { Debug.LogException(error); failures.Add(store); }
                    }
                    if (!changed)
                    {
                        quiescent = true;
                        break;
                    }
                }
                if (!quiescent && !_disposed)
                {
                    failures.UnionWith(stores);
                    Debug.LogException(new InvalidOperationException("Tick input completion stores did not reach shared quiescence after 64 flush passes."));
                }
                foreach (var entry in processed)
                {
                    var completion = entry.Completion;
                    if (!IsCurrent(completion))
                        continue;
                    if (completion.Stores.Count == 0)
                        FinishUnit(_bindings[completion.Registration.Binding], completion.Unit.Unit.Sequence, RuntimeCommandRejectCode.None, Array.Empty<RuntimeInputStoreRevision>());
                    else if (completion.Stores.Any(store => !Active(store) || failures.Contains(store)))
                        Retire(_bindings[completion.Registration.Binding], RuntimeTickInputBindingRetirementReason.HandlerFailed);
                    else
                        FinishUnit(_bindings[completion.Registration.Binding], completion.Unit.Unit.Sequence, RuntimeCommandRejectCode.None, completion.Stores.Distinct().Select(store => new RuntimeInputStoreRevision(new NetStoreRef(store.Id, store.StoreGeneration), store.StoreRevision)).ToArray());
                }
            }
            finally
            {
                _flushing = false;
                var again = _reschedule || _bindings.Values.Any(state => UncommittedCandidates(state).Any(entry => entry.Completion?.State == RuntimeInputCompletionState.Processed && !entry.Terminal));
                _reschedule = false;
                if (!_disposed && again)
                    ScheduleCompletion();
            }
        }

        public void RemoveConnection(int connectionId)
        {
            var retired = _bindings.Values.Where(value => value.Registration.SenderConnectionId == connectionId).ToArray();
            foreach (var state in retired)
            {
                Detach(state);
            }
            foreach (var pair in _usedBindings.Where(pair => pair.Value == connectionId).ToArray())
            {
                _usedBindings.Remove(pair.Key);
            }
            foreach (var state in retired)
            {
                NotifyRetired(state, RuntimeTickInputBindingRetirementReason.ConnectionRemoved);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CoroutineParent.RemoveLateUpdater(this);
            _scheduled = false;
            var retired = _bindings.Values.ToArray();
            foreach (var state in retired)
            {
                Detach(state);
            }
            _usedBindings.Clear();
            foreach (var state in retired)
            {
                NotifyRetired(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
            }
        }

        private void DrainAll(double nowSeconds)
        {
            _dispatchDepth++;
            try
            {
                do
                {
                    _drainRequested = false;
                    foreach (var state in _bindings.Values.ToArray())
                    {
                        if (Current(state))
                            Drain(state, nowSeconds);
                    }
                }
                while (_drainRequested && !_disposed);
            }
            finally { _dispatchDepth--; }
        }

        private void Drain(RuntimeTickInputServerBinding state, double nowSeconds)
        {
            _dispatchDepth++;
            try
            {
                var progress = true;
                while (progress && Current(state))
                {
                    progress = false;
                    if (state.PendingContinuousCount > 0)
                    {
                        var continuous = UncommittedCandidates(state).Where(entry => !entry.Delivered && entry.Schema.Kind == RuntimeInputConsumptionKind.Continuous).OrderByDescending(entry => entry.Origin.Identity.Sequence).ToArray();
                        foreach (var entry in continuous)
                        {
                            if (!Current(state))
                                break;
                            Deliver(state, entry, nowSeconds);
                            progress = true;
                        }
                    }
                    if (Current(state) && state.RequiredSuccessors.TryGetValue(state.RequiredDeliveredThrough, out var sequence) && state.Units.TryGetValue(sequence, out var required))
                    {
                        if (!required.Delivered)
                            Deliver(state, required, nowSeconds);
                        if (!Current(state))
                            break;
                        state.RequiredSuccessors.Remove(state.RequiredDeliveredThrough);
                        state.RequiredDeliveredThrough = sequence;
                        progress = true;
                    }
                }
            }
            finally { _dispatchDepth--; }
        }

        private void Deliver(RuntimeTickInputServerBinding state, RuntimeTickInputServerUnit entry, double nowSeconds)
        {
            if (entry.Delivered || !Current(state))
                return;
            entry.Delivered = true;
            if (entry.Schema.Kind == RuntimeInputConsumptionKind.Continuous)
                state.PendingContinuousCount--;
            if (!CallbackCurrent(entry.ConnectionCurrent) || !entry.Authority.SessionReady || !entry.Authority.AllowsStoreGeneration(state.Registration.Binding.Actor.Store.StoreGeneration) || !entry.Authority.CanAccessObject(state.Registration.Binding.Actor))
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
                return;
            }
            if (!OwnsEntry(state, entry))
                return;
            if (entry.Origin.Payload.Length > Schema.GetPayloadLimit(state.Registration.TypeId))
            {
                FinishUnit(state, entry.Wire.Descriptor.Unit.Sequence, RuntimeCommandRejectCode.PayloadTooLarge, Array.Empty<RuntimeInputStoreRevision>());
                return;
            }
            if (!ConsumeRate(state, nowSeconds))
            {
                FinishUnit(state, entry.Wire.Descriptor.Unit.Sequence, RuntimeCommandRejectCode.RateLimited, Array.Empty<RuntimeInputStoreRevision>());
                return;
            }
            GameRuntimeCommand command;
            try { command = Schema.Decode(state.Registration.TypeId, entry.Origin.Payload, _codec); }
            catch (Exception error) { Debug.LogException(error); FinishUnit(state, entry.Wire.Descriptor.Unit.Sequence, RuntimeCommandRejectCode.MalformedPayload, Array.Empty<RuntimeInputStoreRevision>()); return; }
            if (!OwnsEntry(state, entry))
                return;
            RuntimeCommandRejectCode validation;
            try { validation = state.Registration.Validate(command, entry.Authority); }
            catch (Exception error) { Debug.LogException(error); validation = RuntimeCommandRejectCode.ValidationFailed; }
            if (!OwnsEntry(state, entry))
                return;
            if (validation != RuntimeCommandRejectCode.None)
            {
                FinishUnit(state, entry.Wire.Descriptor.Unit.Sequence, RuntimeCommandRejectCode.ValidationFailed, Array.Empty<RuntimeInputStoreRevision>());
                return;
            }
            RuntimeTickInputServerAssignment assignment;
            try { assignment = state.Registration.AssignFirstOpenTick(entry.Wire.Descriptor); }
            catch (Exception error) { Debug.LogException(error); Retire(state, RuntimeTickInputBindingRetirementReason.HandlerFailed); return; }
            if (!OwnsEntry(state, entry))
                return;
            if (!assignment.IsValid || !assignment.Unit.Equals(entry.Wire.Descriptor.Unit))
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.HandlerFailed);
                return;
            }
            entry.Completion = new RuntimeTickInputCompletion(this, state.Registration, entry.Wire.Descriptor, assignment);
            if (entry.Schema.Kind == RuntimeInputConsumptionKind.Continuous && state.LatestContinuousOrigins.TryGetValue(entry.Schema.UnitId, out var latest) && latest > entry.Origin.Identity.Sequence)
            {
                entry.Completion.Processed();
                return;
            }
            try
            {
                state.Registration.Bind(command, new RuntimeTickInputExecutionContext(entry.Authority, entry.Wire.Descriptor, entry.Schema.Kind, assignment), entry.Completion);
                if (IsCurrent(entry.Completion))
                    RuntimeCommandExecutionUtils.Execute(command);
                // Freshness advances at accepted Model transfer; a later domain result cannot revive already finalized older input.
                if (entry.Schema.Kind == RuntimeInputConsumptionKind.Continuous && IsCurrent(entry.Completion) && (entry.Completion.State is RuntimeInputCompletionState.Pending or RuntimeInputCompletionState.Processed) && (!state.LatestContinuousOrigins.TryGetValue(entry.Schema.UnitId, out var accepted) || accepted < entry.Origin.Identity.Sequence))
                    state.LatestContinuousOrigins[entry.Schema.UnitId] = entry.Origin.Identity.Sequence;
            }
            catch (Exception error) { Debug.LogException(error); Retire(state, RuntimeTickInputBindingRetirementReason.HandlerFailed); }
        }

        private void FinishUnit(RuntimeTickInputServerBinding state, ulong sequence, RuntimeCommandRejectCode code, RuntimeInputStoreRevision[] stores)
        {
            if (!state.Units.TryGetValue(sequence, out var entry) || !OwnsEntry(state, entry) || entry.Terminal)
                return;
            var newStores = stores.Length == 0 ? 0 : stores.Select(value => value.Store).Where(store => !state.RetainedStoreReferences.Contains(store)).Distinct().Count();
            if (state.RetainedStoreReferences.Count + newStores > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES || (long)state.RetainedBytes + newStores * STORE_RETAINED_BYTES > state.Registration.Policy.MaximumRetainedBytes)
            {
                Retire(state, RuntimeTickInputBindingRetirementReason.WindowExceeded);
                return;
            }
            state.RetainedBytes += newStores * STORE_RETAINED_BYTES;
            foreach (var store in stores)
            {
                state.RetainedStoreReferences.Add(store.Store);
            }
            entry.Terminal = true;
            entry.Dependencies = stores;
            entry.Completion?.Finish(RuntimeInputCompletionState.Finalized);
            entry.Consumption = code == RuntimeCommandRejectCode.None ? RuntimeTickInputUnitConsumption.Consumed(entry.Completion.Assignment) : RuntimeTickInputUnitConsumption.Rejected(entry.Wire.Descriptor.Unit, code);
            while (state.TerminalThrough != ulong.MaxValue && state.Units.TryGetValue(state.TerminalThrough + 1, out var next) && next.Terminal)
            {
                foreach (var dependency in next.Dependencies)
                {
                    if (!state.CommittedStores.TryGetValue(dependency.Store, out var revision) || revision < dependency.StoreRevision)
                        state.CommittedStores[dependency.Store] = dependency.StoreRevision;
                }
                state.TerminalThrough++;
            }
            RuntimeInputStoreRevision[] receiptStores = null;
            if (code == RuntimeCommandRejectCode.None && (state.CommittedStores.Count > 0 || stores.Length > 0))
            {
                var dependencies = new Dictionary<NetStoreRef, ulong>(state.CommittedStores);
                foreach (var dependency in stores)
                {
                    if (!dependencies.TryGetValue(dependency.Store, out var revision) || revision < dependency.StoreRevision)
                        dependencies[dependency.Store] = dependency.StoreRevision;
                }
                receiptStores = dependencies.Select(pair => new RuntimeInputStoreRevision(pair.Key, pair.Value)).ToArray();
            }
            entry.FinalReceipt = new RuntimeTickInputReceiptEnvelope(entry.Wire.Descriptor.Unit, new RuntimeInputReceipt(sequence, code == RuntimeCommandRejectCode.None ? state.TerminalThrough : 0, code, receiptStores));
            if (OwnsEntry(state, entry) && UnitFinalized != null)
            {
                foreach (Action<RuntimeTickInputServerRegistration, RuntimeTickInputUnitConsumption> callback in UnitFinalized.GetInvocationList())
                {
                    if (!OwnsEntry(state, entry))
                        break;
                    Publish(state, () => callback(state.Registration, entry.Consumption));
                }
            }
            if (OwnsEntry(state, entry))
            {
                try { entry.Receipt(entry.FinalReceipt); }
                catch (Exception error) { Debug.LogException(error); Retire(state, RuntimeTickInputBindingRetirementReason.HandlerFailed); }
            }
        }

        private void UpdateGap(RuntimeTickInputServerBinding state, double nowSeconds)
        {
            if (!Current(state))
                return;
            var missing = state.RequiredFrontier > state.RequiredDeliveredThrough;
            if (missing && !state.HasGap)
                state.GapStarted = nowSeconds;
            state.HasGap = missing;
        }

        private void Prune(RuntimeTickInputServerBinding state, int additionalUnits, int additionalOrigins, int additionalBytes, HashSet<RuntimeTickInputServerOrigin> reusedOrigins)
        {
            // Zero-reference certificates can still protect missing siblings. Clean them at the same boundary, even without budget pressure.
            if (state.ZeroReferenceOriginCount > 0)
            {
                foreach (var origin in state.Origins.Values.Where(origin => origin.References == 0 && state.TerminalThrough >= origin.LastUnitSequence && (reusedOrigins == null || !reusedOrigins.Contains(origin))).ToArray())
                {
                    PruneOrigin(state, origin);
                }
            }
            if (FitsRetention(state, additionalUnits, additionalOrigins, additionalBytes))
                return;
            foreach (var pair in state.Units.ToArray())
            {
                if (FitsRetention(state, additionalUnits, additionalOrigins, additionalBytes))
                    break;
                var entry = pair.Value;
                if (!entry.Terminal || pair.Key > state.TerminalThrough || entry.Schema.Kind == RuntimeInputConsumptionKind.OrderedTransition && pair.Key > state.RequiredDeliveredThrough)
                    continue;
                state.Units.Remove(pair.Key);
                state.RetainedBytes -= UNIT_RETAINED_BYTES + entry.StoreBudgetBytes;
                if (--entry.Origin.References == 0)
                {
                    state.ZeroReferenceOriginCount++;
                    if (state.TerminalThrough >= entry.Origin.LastUnitSequence && (reusedOrigins == null || !reusedOrigins.Contains(entry.Origin)))
                        PruneOrigin(state, entry.Origin);
                }
            }
        }

        private static IEnumerable<RuntimeTickInputServerUnit> UncommittedCandidates(RuntimeTickInputServerBinding state)
        {
            var through = state.TerminalThrough;
            var produced = state.ProducedThrough;
            if (state.RetainedThrough != produced || produced - through == (ulong)state.Units.Count)
            {
                foreach (var entry in state.Units.Values)
                {
                    yield return entry;
                }
                yield break;
            }
            // Complete custody has no holes above the terminal prefix; pruning cannot remove these candidates.
            for (var sequence = through; sequence < produced;)
            {
                sequence++;
                yield return state.Units[sequence];
            }
        }

        private static bool ConflictsWithOrigin(RuntimeTickInputServerBinding state, Dictionary<ulong, RuntimeTickInputServerOrigin> staged, RuntimeTickInputServerOrigin origin)
        {
            // The retained complete-prefix tail owns the maximum known range. Out-of-order recovery keeps the full check.
            var conflict = state.RetainedThrough == state.ProducedThrough && state.Units.TryGetValue(state.RetainedThrough, out var tail) && tail.Origin.Identity.Sequence < origin.Identity.Sequence ? tail.Origin.LastUnitSequence >= origin.FirstUnitSequence : state.Origins.Values.Any(other => other.Identity.Sequence < origin.Identity.Sequence ? other.LastUnitSequence >= origin.FirstUnitSequence : origin.LastUnitSequence >= other.FirstUnitSequence);
            return conflict || staged.Values.Any(other => other.Identity.Sequence < origin.Identity.Sequence ? other.LastUnitSequence >= origin.FirstUnitSequence : origin.LastUnitSequence >= other.FirstUnitSequence);
        }

        private static RuntimeInputUnitSchema FindUnitSchema(RuntimeInputConsumptionSchema consumption, uint groupId)
        {
            var low = 0;
            var high = consumption.Units.Count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var candidate = consumption.Units[middle];
                if (candidate.UnitId == groupId)
                    return candidate;
                if (candidate.UnitId < groupId)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return null;
        }

        private static bool FitsRetention(RuntimeTickInputServerBinding state, int additionalUnits, int additionalOrigins, int additionalBytes) => state.Units.Count + additionalUnits <= state.Registration.Policy.MaximumRetainedUnits && state.Origins.Count + additionalOrigins <= state.Registration.Policy.MaximumRetainedOrigins && (long)state.RetainedBytes + additionalBytes <= state.Registration.Policy.MaximumRetainedBytes;

        private static void PruneOrigin(RuntimeTickInputServerBinding state, RuntimeTickInputServerOrigin origin)
        {
            state.Origins.Remove(origin.Identity.Sequence);
            state.ZeroReferenceOriginCount--;
            state.RetainedBytes -= origin.Payload.Length + ORIGIN_RETAINED_BYTES;
            state.PrunedOriginThrough = Math.Max(state.PrunedOriginThrough, origin.Identity.Sequence);
        }

        private void RememberPacket(RuntimeTickInputServerBinding state, ulong sequence, string fingerprint)
        {
            if (state.PacketFingerprints.ContainsKey(sequence))
                return;
            while (state.PacketOrder.Count >= state.Registration.Policy.MaximumRetainedUnits)
            {
                state.PacketFingerprints.Remove(state.PacketOrder.Dequeue());
            }
            state.PacketFingerprints.Add(sequence, fingerprint);
            state.PacketOrder.Enqueue(sequence);
        }

        private bool ConsumeRate(RuntimeTickInputServerBinding state, double nowSeconds)
        {
            var policy = state.Registration.RatePolicy;
            if (!state.RateInitialized)
            {
                state.RateInitialized = true;
                state.RateTokens = policy.Burst;
                state.RateTime = nowSeconds;
            }
            state.RateTokens = Math.Min(policy.Burst, state.RateTokens + Math.Max(0, nowSeconds - state.RateTime) * policy.MessagesPerSecond);
            state.RateTime = Math.Max(state.RateTime, nowSeconds);
            if (state.RateTokens < 1)
                return false;
            state.RateTokens--;
            return true;
        }

        private RuntimeTickInputReceiveResult Conflict(RuntimeTickInputServerBinding state) { Retire(state, RuntimeTickInputBindingRetirementReason.Conflict); return RuntimeTickInputReceiveResult.Conflict; }
        private RuntimeTickInputReceiveResult WindowExceeded(RuntimeTickInputServerBinding state) { Retire(state, RuntimeTickInputBindingRetirementReason.WindowExceeded); return RuntimeTickInputReceiveResult.WindowExceeded; }

        private void RetireRegistration(RuntimeTickInputServerRegistration registration)
        {
            if (registration != null && _bindings.TryGetValue(registration.Binding, out var state) && ReferenceEquals(state.Registration, registration))
                Retire(state, RuntimeTickInputBindingRetirementReason.OwnerRetired);
        }

        private void Retire(RuntimeTickInputServerBinding state, RuntimeTickInputBindingRetirementReason reason)
        {
            if (Detach(state))
                NotifyRetired(state, reason);
        }

        private bool Detach(RuntimeTickInputServerBinding state)
        {
            if (!_bindings.TryGetValue(state.Registration.Binding, out var current) || !ReferenceEquals(current, state))
                return false;
            _bindings.Remove(state.Registration.Binding);
            foreach (var entry in state.Units.Values)
            {
                if (!entry.Terminal)
                    entry.Completion?.Finish(RuntimeInputCompletionState.Retired);
            }
            state.Units.Clear();
            state.Origins.Clear();
            state.RequiredSuccessors.Clear();
            state.PacketFingerprints.Clear();
            state.PacketOrder.Clear();
            state.CommittedStores.Clear();
            state.RetainedStoreReferences.Clear();
            state.RetainedBytes = 0;
            state.PendingContinuousCount = 0;
            state.ZeroReferenceOriginCount = 0;
            state.Registration.Dispose();
            return true;
        }

        private void NotifyRetired(RuntimeTickInputServerBinding state, RuntimeTickInputBindingRetirementReason reason)
        {
            if (BindingRetired == null)
                return;
            foreach (Action<RuntimeTickInputServerRegistration, RuntimeTickInputBindingRetirementReason> callback in BindingRetired.GetInvocationList())
            {
                try { callback(state.Registration, reason); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        // Only Register adds a state; Detach closes its registration before any external callback can observe removal.
        // A registration never reactivates, so its existing active lifetime fences both sides of the owner callback.
        private bool Current(RuntimeTickInputServerBinding state) => !_disposed && state.Registration.IsActive && Life?.IsCurrent != false && CallbackCurrent(state.Registration.Current) && !_disposed && Life?.IsCurrent != false && state.Registration.IsActive;

        private bool OwnsEntry(RuntimeTickInputServerBinding state, RuntimeTickInputServerUnit entry)
        {
            var sequence = entry.Wire.Descriptor.Unit.Sequence;
            return Current(state) && state.Units.TryGetValue(sequence, out var current) && ReferenceEquals(current, entry) && CallbackCurrent(entry.ConnectionCurrent) && Current(state) && state.Units.TryGetValue(sequence, out current) && ReferenceEquals(current, entry);
        }

        private void Publish(RuntimeTickInputServerBinding state, Action action)
        {
            if (!Current(state))
                return;
            try { action(); }
            catch (Exception error) { Debug.LogException(error); }
        }

        private static bool SameUnit(RuntimeTickInputWireUnit first, RuntimeTickInputWireUnit second) => first.Descriptor.Unit.Equals(second.Descriptor.Unit) && first.Descriptor.Origin.Equals(second.Descriptor.Origin) && first.Descriptor.GroupId == second.Descriptor.GroupId && first.Descriptor.ClientTick == second.Descriptor.ClientTick && first.PreviousRequiredUnitSequence == second.PreviousRequiredUnitSequence;
        private bool Active(RuntimeStore store) => Life?.IsCurrent == true && store != null &&
            Life.Context.Stores.TryGetRuntimeStore(store.Id, store.StoreGeneration, StoreRealm.Server, out var current) &&
            ReferenceEquals(current, store) && !store.Retired;
        private static bool FiniteTime(double time) => !double.IsNaN(time) && !double.IsInfinity(time) && time >= 0;

        private static bool CallbackCurrent(Func<bool> current)
        {
            try { return current == null || current(); }
            catch (Exception error) { Debug.LogException(error); return false; }
        }
    }
}
