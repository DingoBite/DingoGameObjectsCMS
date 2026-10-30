using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Temporal;
using UnityEngine;

namespace DingoGameObjectsCMS.Mirror.Protocol
{
    public class RuntimeTickInputOutboxOrigin
    {
        public readonly RuntimeTickInputOriginIdentity Identity;
        public readonly ulong ClientTick;
        public readonly RuntimeTickInputWireUnit[] Units;
        public readonly long MetadataBytes;
        public byte[] Payload;
        public int RemainingUnits;

        public RuntimeTickInputOutboxOrigin(RuntimeTickInputOriginIdentity identity, ulong clientTick, byte[] payload, RuntimeTickInputWireUnit[] units, long metadataBytes) { Identity = identity; ClientTick = clientTick; Payload = payload; Units = units; MetadataBytes = metadataBytes; RemainingUnits = units.Length; }
    }

    public class RuntimeTickInputOutboxUnit
    {
        public readonly RuntimeTickInputWireUnit Wire;
        public readonly RuntimeInputConsumptionKind Kind;
        public readonly double CapturedAtSeconds;
        public bool Sent;
        public bool Owned;
        public bool Applied;
        public RuntimeTickInputUnitConsumption? AppliedStatus;
        public RuntimeTickInputReceiptEnvelope Receipt;
        public LinkedListNode<RuntimeTickInputOutboxUnit> RepairNode;

        public RuntimeTickInputOutboxUnit(RuntimeTickInputWireUnit wire, RuntimeInputConsumptionKind kind, double capturedAtSeconds) { Wire = wire; Kind = kind; CapturedAtSeconds = capturedAtSeconds; }
        public bool NeedsRepair => !Owned && !Applied && Receipt == null;
    }

    /// <summary>Owns bounded original typed input values and explicit produced units. The domain owns send cadence.</summary>
    public class RuntimeTickInputOutbox : IDisposable
    {
        private const long ORIGIN_METADATA_BYTES = 256;
        private const long ORIGIN_UNIT_BYTES = 64;
        private const long UNIT_METADATA_BYTES = 192;
        private readonly Type _componentType;
        private readonly RuntimePatchCodecContext _codecContext;
        private readonly RuntimeInputConsumptionSchema _consumption;
        private readonly RuntimeTickInputOutboxLimits _limits;
        private readonly Func<RuntimeTickInputPacket, bool> _fitsTransport;
        private Func<RuntimeTickInputPacket, bool> _sessionFitsTransport;
        private Action _retirementOwner;
        private readonly SortedDictionary<ulong, RuntimeTickInputOutboxUnit> _units = new();
        private readonly Dictionary<ulong, RuntimeTickInputOutboxOrigin> _origins = new();
        private readonly Dictionary<uint, ulong> _latestContinuous = new();
        private readonly LinkedList<RuntimeTickInputOutboxUnit> _repairOrder = new();
        private ulong _lastOrigin, _lastUnit, _lastPacket, _lastRequired, _retiredThrough;
        private long _retainedBytes;
        private bool _busy, _preferFresh = true;
        private bool _retirementPublished;
        private RuntimeTickInputAppliedRelease _preparedRelease;
        private RuntimeTickInputOutboxUnit[] _preparedUnits;
        private long _preparedBytes;
        public readonly RuntimeCommandSchemaRegistry Schema;
        public readonly RuntimeTickInputBindingIdentity Binding;
        public readonly uint CommandTypeId;
        public RuntimeTickInputOutboxState State { get; private set; } = RuntimeTickInputOutboxState.Active;
        public bool IsActive => State == RuntimeTickInputOutboxState.Active;
        public bool IsRetired => State == RuntimeTickInputOutboxState.Retired;
        public int RetainedUnitCount => _units.Count;
        public int RetainedOriginCount => _origins.Count;
        public long RetainedBytes => _retainedBytes;
        public ulong ProducedThrough => _lastUnit;
        public ulong RequiredFrontier => _lastRequired;
        public event Action<RuntimeTickInputReceiptEnvelope> ReceiptReceived;
        public event Action Retired;

        public RuntimeTickInputOutbox(RuntimeCommandSchemaRegistry schema, Type commandComponentType, RuntimePatchCodecContext codecContext, RuntimeTickInputBindingIdentity binding, RuntimeTickInputOutboxLimits limits, Func<RuntimeTickInputPacket, bool> fitsTransport = null)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            if (!schema.IsSealed || !binding.IsValid)
                throw new ArgumentException("A tick input producer requires a sealed schema and an exact active binding.");
            _componentType = commandComponentType ?? throw new ArgumentNullException(nameof(commandComponentType));
            _codecContext = codecContext ?? throw new ArgumentNullException(nameof(codecContext));
            _limits = limits ?? throw new ArgumentNullException(nameof(limits));
            _consumption = schema.GetConsumption(commandComponentType);
            CommandTypeId = schema.GetTypeId(commandComponentType);
            Binding = binding;
            _fitsTransport = fitsTransport;
        }

        /// <summary>The session installs its real transport budget once, before producing identities. It supplements the constructor's local policy.</summary>
        public bool BindTransportBudget(Func<RuntimeTickInputPacket, bool> fitsTransport)
        {
            if (!IsActive || _busy || _lastUnit != 0 || fitsTransport == null || _sessionFitsTransport != null)
                return false;
            _sessionFitsTransport = fitsTransport;
            return true;
        }

        /// <summary>Installs one priority lifecycle owner before producing input. Its cohort closes before any public retirement observer.</summary>
        public bool BindRetirementOwner(Action beforeRetired)
        {
            if (!IsActive || _busy || _lastUnit != 0 || beforeRetired == null || _retirementOwner != null)
                return false;
            _retirementOwner = beforeRetired;
            return true;
        }

        public RuntimeTickInputSubmission Submit<T>(T component, ulong clientTick, double capturedAtSeconds, IReadOnlyList<RuntimeInputUnitSchema> producedUnits) where T : GameRuntimeComponent, ICommandLogic
        {
            if (component == null || producedUnits == null || producedUnits.Any(value => value == null || !_consumption.Units.Any(known => ReferenceEquals(known, value))))
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidSelection);
            var command = new GameRuntimeCommand();
            command.AddOrReplace(component);
            return Submit(command, clientTick, capturedAtSeconds, producedUnits.Select(value => value.UnitId).ToArray());
        }

        public RuntimeTickInputSubmission Submit(GameRuntimeCommand command, ulong clientTick, double capturedAtSeconds, IReadOnlyList<uint> producedGroupIds)
        {
            if (!IsActive)
                return new RuntimeTickInputSubmission(IsRetired ? RuntimeTickInputOutboxCode.Retired : RuntimeTickInputOutboxCode.RepairExpired);
            if (_busy)
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.Busy);
            if (!ValidTime(capturedAtSeconds))
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidTime);
            if (command?.Components.Count != 1 || command.Components[0].GetType() != _componentType)
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidCommand);
            if (producedGroupIds == null || producedGroupIds.Count == 0 || producedGroupIds.Count > _consumption.Units.Count || producedGroupIds.Count > RuntimeTickInputPacketCodec.MAX_UNITS || producedGroupIds.Distinct().Count() != producedGroupIds.Count)
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidSelection);
            var groups = new RuntimeInputUnitSchema[producedGroupIds.Count];
            for (var i = 0; i < groups.Length; i++)
            {
                groups[i] = _consumption.Units.FirstOrDefault(value => value.UnitId == producedGroupIds[i]);
                if (groups[i] == null)
                    return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidSelection);
            }
            if (_lastOrigin == ulong.MaxValue || (ulong)groups.Length > ulong.MaxValue - _lastUnit || _lastPacket == ulong.MaxValue)
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.SequenceExhausted);
            if (_units.Count > _limits.MaxRetainedUnits - groups.Length || _origins.Count >= _limits.MaxRetainedOrigins)
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.BudgetExceeded);
            _busy = true;
            try
            {
                byte[] payload;
                try { payload = Schema.Encode(command, _codecContext, out _); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or FormatException) { return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.InvalidCommand); }
                if (!IsActive)
                    return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.Retired);
                var metadataBytes = ORIGIN_METADATA_BYTES + ORIGIN_UNIT_BYTES * groups.Length;
                var bytes = metadataBytes + payload.Length + UNIT_METADATA_BYTES * groups.Length;
                if (bytes > _limits.MaxRetainedBytes - _retainedBytes)
                    return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.BudgetExceeded);
                var origin = new RuntimeTickInputOriginIdentity(Binding, _lastOrigin + 1);
                var wires = new RuntimeTickInputWireUnit[groups.Length];
                var required = _lastRequired;
                for (var i = 0; i < groups.Length; i++)
                {
                    var identity = new RuntimeTickInputUnitIdentity(Binding, _lastUnit + (ulong)i + 1);
                    var descriptor = new RuntimeTickInputUnitDescriptor(identity, origin, groups[i].UnitId, clientTick);
                    var ordered = groups[i].Kind == RuntimeInputConsumptionKind.OrderedTransition;
                    wires[i] = new RuntimeTickInputWireUnit(descriptor, ordered ? required : 0);
                    if (ordered)
                        required = identity.Sequence;
                }
                RuntimeTickInputOriginBundle trialOrigin = null;
                for (var i = 0; i < wires.Length; i++)
                {
                    trialOrigin = trialOrigin == null ? new RuntimeTickInputOriginBundle(origin, clientTick, payload, new[] { wires[i] }, wires[0].Descriptor.Unit.Sequence, wires[wires.Length - 1].Descriptor.Unit.Sequence) : trialOrigin.WithUnits(new[] { wires[i] });
                    var trial = new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(Binding, _lastPacket + 1), CommandTypeId, _lastUnit + (ulong)wires.Length, required, new[] { trialOrigin });
                    var fits = Fits(trial, out var code);
                    if (!IsActive)
                        return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.Retired);
                    if (!fits)
                        return new RuntimeTickInputSubmission(code);
                }
                _origins.Add(origin.Sequence, new RuntimeTickInputOutboxOrigin(origin, clientTick, payload, wires, metadataBytes));
                for (var i = 0; i < wires.Length; i++)
                {
                    var unit = new RuntimeTickInputOutboxUnit(wires[i], groups[i].Kind, capturedAtSeconds);
                    unit.RepairNode = _repairOrder.AddLast(unit);
                    _units.Add(wires[i].Descriptor.Unit.Sequence, unit);
                    if (groups[i].Kind == RuntimeInputConsumptionKind.Continuous)
                        _latestContinuous[groups[i].UnitId] = wires[i].Descriptor.Unit.Sequence;
                }
                _lastOrigin = origin.Sequence;
                _lastUnit += (ulong)wires.Length;
                _lastRequired = required;
                _retainedBytes += bytes;
                return new RuntimeTickInputSubmission(RuntimeTickInputOutboxCode.Success, origin, wires.Select(value => value.Descriptor).ToArray());
            }
            finally { _busy = false; }
        }

        public RuntimeTickInputPacketBuild BuildPacket(double nowSeconds)
        {
            if (!IsActive)
                return new RuntimeTickInputPacketBuild(IsRetired ? RuntimeTickInputOutboxCode.Retired : RuntimeTickInputOutboxCode.RepairExpired);
            if (_busy)
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.Busy);
            if (!ValidTime(nowSeconds))
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.InvalidTime);
            if (_lastPacket == ulong.MaxValue)
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.SequenceExhausted);
            var repair = _repairOrder.ToArray();
            if (repair.Length == 0)
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.NoPacket);
            if (repair.Any(value => nowSeconds - value.CapturedAtSeconds > _limits.MaxRepairAgeSeconds))
            {
                State = RuntimeTickInputOutboxState.RepairUnavailable;
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.RepairExpired);
            }
            _busy = true;
            try
            {
                var fresh = _latestContinuous.Values.Where(sequence => _units.TryGetValue(sequence, out var unit) && unit.NeedsRepair).OrderBy(value => value).Select(value => _units[value]).ToArray();
                var candidates = new List<(RuntimeTickInputOutboxUnit Unit, bool Repair)>();
                for (var i = 0; i < Math.Max(fresh.Length, repair.Length); i++)
                {
                    if (_preferFresh && i < fresh.Length)
                        candidates.Add((fresh[i], false));
                    if (i < repair.Length)
                        candidates.Add((repair[i], true));
                    if (!_preferFresh && i < fresh.Length)
                        candidates.Add((fresh[i], false));
                }
                var selected = new List<RuntimeTickInputOutboxUnit>();
                var selectedIds = new HashSet<ulong>();
                RuntimeTickInputPacket packet = null;
                var repaired = new List<RuntimeTickInputOutboxUnit>();
                foreach (var candidate in candidates)
                {
                    var unit = candidate.Unit;
                    if (selected.Count == _limits.MaxUnitsPerPacket)
                        break;
                    var sequence = unit.Wire.Descriptor.Unit.Sequence;
                    if (selectedIds.Contains(sequence))
                        continue;
                    RuntimeTickInputPacket trial;
                    try
                    {
                        var origin = _origins[unit.Wire.Descriptor.Origin.Sequence];
                        if (RuntimeTickInputPacketCodec.MeasureWithAdditionalUnit(packet, origin.Identity, origin.Payload.Length) > _limits.MaxPacketBytes)
                            continue;
                        trial = Packet(packet, unit);
                    }
                    catch (ArgumentException) { continue; }
                    var fits = Fits(trial, out var code);
                    if (!IsActive)
                        return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.Retired);
                    if (!fits)
                    {
                        if (code == RuntimeTickInputOutboxCode.TransportUnavailable)
                            return new RuntimeTickInputPacketBuild(code);
                        continue;
                    }
                    packet = trial;
                    selected.Add(unit);
                    selectedIds.Add(sequence);
                    if (candidate.Repair)
                        repaired.Add(unit);
                }
                if (packet == null)
                    return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.PayloadTooLarge);
                foreach (var unit in selected)
                {
                    unit.Sent = true;
                }
                foreach (var unit in repaired)
                {
                    _repairOrder.Remove(unit.RepairNode);
                    _repairOrder.AddLast(unit.RepairNode);
                }
                _lastPacket = packet.Identity.Sequence;
                _preferFresh = !_preferFresh;
                return new RuntimeTickInputPacketBuild(RuntimeTickInputOutboxCode.Success, packet);
            }
            finally { _busy = false; }
        }

        public bool ReceiveOwnershipAck(RuntimeTickInputOwnershipAck ack)
        {
            if (!IsActive || _busy || ack == null || !ack.Binding.Equals(Binding) || ack.RetainedThrough > _lastUnit || ack.SparseRetainedSequences.Count > _limits.MaxRetainedUnits)
                return false;
            // Every unowned unit remains in the repair list. ACK, receipt and applied-proof admission establish Sent before removing it.
            if (_repairOrder.Any(value => ack.Retains(value.Wire.Descriptor.Unit) && !value.Sent) || ack.SparseRetainedSequences.Any(sequence => sequence > _lastUnit || sequence > _retiredThrough && !_units.ContainsKey(sequence)))
                return false;
            var node = _repairOrder.First;
            while (node != null)
            {
                var next = node.Next;
                var unit = node.Value;
                if (ack.Retains(unit.Wire.Descriptor.Unit))
                {
                    unit.Owned = true;
                    StopRepair(unit);
                }
                node = next;
            }
            return true;
        }

        public bool ReceiveReceipt(RuntimeTickInputReceiptEnvelope envelope)
        {
            if (!IsActive || _busy || envelope == null || !envelope.Unit.Binding.Equals(Binding) || !_units.TryGetValue(envelope.Unit.Sequence, out var unit) || !unit.Sent || unit.Receipt != null)
                return false;
            var receipt = envelope.Receipt;
            if (receipt.CommittedThrough > _lastUnit || _repairOrder.Any(value => value.Wire.Descriptor.Unit.Sequence <= receipt.CommittedThrough && !value.Sent) || receipt.Stores.Length > RuntimeProtocol.MAX_INPUT_RECEIPT_STORES || !receipt.Accepted && (receipt.CommittedThrough != 0 || receipt.Stores.Length != 0) || receipt.Stores.Any(value => !value.Store.IsValid) || receipt.Stores.Select(value => value.Store).Distinct().Count() != receipt.Stores.Length)
                return false;
            if (unit.AppliedStatus.HasValue && !ReceiptMatchesStatus(envelope, unit.AppliedStatus.Value))
                return false;
            unit.Receipt = envelope;
            unit.Owned = true;
            StopRepair(unit);
            TrimCompleted();
            try { ReceiptReceived?.Invoke(envelope); }
            catch (Exception error) { Debug.LogException(error); }
            return true;
        }

        /// <summary>The caller attests this proof's sample was applied. This hook performs no ingest, replay or prediction publication.</summary>
        public bool ReleaseApplied(RuntimeTickInputConsumptionProof proof)
        {
            if (TryPrepareApplied(proof, out var prepared) != RuntimeTemporalHistoryResult.Success)
                return false;
            prepared.Commit();
            return true;
        }

        /// <summary>Freezes this outbox until publication commits or cancels. Preparing does not remove prediction or release original values.</summary>
        public RuntimeTemporalHistoryResult TryPrepareApplied(RuntimeTickInputConsumptionProof proof, out RuntimeTickInputAppliedRelease prepared)
        {
            prepared = null;
            if (!IsActive)
                return RuntimeTemporalHistoryResult.StaleOwner;
            if (_busy)
                return RuntimeTemporalHistoryResult.Busy;
            if (!ValidProof(proof))
                return RuntimeTemporalHistoryResult.BaselineMismatch;
            // Submission appends exact sequences; trimming removes only the completed prefix.
            var prefixCount = proof.CoveredThrough > _retiredThrough ? checked((int)(proof.CoveredThrough - _retiredThrough)) : 0;
            var count = prefixCount;
            foreach (var status in proof.SparseStatuses)
            {
                if (status.Unit.Sequence > _retiredThrough)
                    count++;
            }
            var bytes = 256L + count * 16L;
            if (bytes > _limits.MaxRetainedBytes - _retainedBytes)
                return RuntimeTemporalHistoryResult.BudgetExceeded;
            var units = count == 0 ? Array.Empty<RuntimeTickInputOutboxUnit>() : new RuntimeTickInputOutboxUnit[count];
            var index = 0;
            if (prefixCount > 0)
            {
                foreach (var pair in _units)
                {
                    if (pair.Key > proof.CoveredThrough)
                        break;
                    units[index++] = pair.Value;
                }
            }
            foreach (var status in proof.SparseStatuses)
            {
                if (status.Unit.Sequence > _retiredThrough)
                    units[index++] = _units[status.Unit.Sequence];
            }
            _preparedUnits = units;
            _preparedRelease = new RuntimeTickInputAppliedRelease(this, proof);
            _preparedBytes = bytes;
            _retainedBytes += bytes;
            _busy = true;
            prepared = _preparedRelease;
            return RuntimeTemporalHistoryResult.Success;
        }

        public bool IsPreparedCurrent(RuntimeTickInputAppliedRelease prepared) => IsActive && _busy && ReferenceEquals(_preparedRelease, prepared);

        public void CommitPrepared(RuntimeTickInputAppliedRelease prepared)
        {
            if (!IsPreparedCurrent(prepared))
            {
                ReleasePrepared(prepared);
                return;
            }
            foreach (var unit in _preparedUnits)
            {
                unit.Applied = true;
                unit.Owned = true;
                StopRepair(unit);
                if (unit.Wire.Descriptor.Unit.Sequence > prepared.Proof.CoveredThrough && prepared.Proof.TryGetSparseStatus(unit.Wire.Descriptor.Unit, out var status))
                    unit.AppliedStatus = status;
            }
            ulong previousOrigin = 0;
            foreach (var unit in _preparedUnits)
            {
                var sequence = unit.Wire.Descriptor.Origin.Sequence;
                if (sequence == previousOrigin)
                    continue;
                previousOrigin = sequence;
                ReleaseAppliedPayload(_origins[sequence]);
            }
            TrimCompleted();
            ReleasePrepared(prepared);
        }

        public void ReleasePrepared(RuntimeTickInputAppliedRelease prepared)
        {
            if (!ReferenceEquals(_preparedRelease, prepared))
                return;
            _preparedRelease = null;
            _preparedUnits = null;
            _retainedBytes -= _preparedBytes;
            _preparedBytes = 0;
            _busy = false;
        }

        public bool TryReadReplay<T>(RuntimeTickInputOriginIdentity identity, RuntimePatchCodecContext historicalContext, out RuntimeTickInputReplayOrigin<T> replay, RuntimeTickInputConsumptionProof anchorProof = null) where T : GameRuntimeComponent, ICommandLogic
        {
            replay = null;
            if (_preparedRelease != null)
            {
                if (anchorProof != null && !string.Equals(anchorProof.ProofHash, _preparedRelease.Proof.ProofHash, StringComparison.Ordinal))
                    return false;
                anchorProof = _preparedRelease.Proof;
            }
            // The held proof was validated by TryPrepareApplied and its lifetime freezes every input mutation.
            if (!IsActive || historicalContext == null || typeof(T) != _componentType || !identity.Binding.Equals(Binding) || !_origins.TryGetValue(identity.Sequence, out var origin) || origin.Payload == null || anchorProof != null && _preparedRelease == null && !ValidProof(anchorProof) || _busy && _preparedRelease == null)
                return false;
            if (anchorProof != null && origin.Units[origin.Units.Length - 1].Descriptor.Unit.Sequence <= anchorProof.CoveredThrough)
                return false;
            var count = 0;
            var capturedAtSeconds = 0d;
            foreach (var wire in origin.Units)
            {
                if (!TryGetReplayUnit(wire, anchorProof, out var unit))
                    continue;
                if (count == 0)
                    capturedAtSeconds = unit.CapturedAtSeconds;
                count++;
            }
            if (count == 0)
                return false;
            var units = new RuntimeTickInputUnitDescriptor[count];
            var index = 0;
            foreach (var wire in origin.Units)
            {
                if (TryGetReplayUnit(wire, anchorProof, out _))
                    units[index++] = wire.Descriptor;
            }
            var held = _preparedRelease;
            _busy = true;
            try
            {
                var component = Schema.Decode(CommandTypeId, origin.Payload, historicalContext).Get<T>();
                if (!IsActive || !ReferenceEquals(held, _preparedRelease))
                    return false;
                replay = new RuntimeTickInputReplayOrigin<T>(identity, origin.ClientTick, capturedAtSeconds, component, units);
                return true;
            }
            finally
            {
                if (held == null)
                    _busy = false;
            }
        }

        public bool TryReadOrigin(RuntimeTickInputOriginIdentity identity, out RuntimeTickInputOriginBundle origin)
        {
            origin = null;
            if (!identity.Binding.Equals(Binding) || !_origins.TryGetValue(identity.Sequence, out var retained) || retained.Payload == null)
                return false;
            origin = new RuntimeTickInputOriginBundle(identity, retained.ClientTick, retained.Payload, retained.Units, retained.Units[0].Descriptor.Unit.Sequence, retained.Units[retained.Units.Length - 1].Descriptor.Unit.Sequence);
            return true;
        }

        public bool TryGetCaptureTime(RuntimeTickInputUnitIdentity identity, out double capturedAtSeconds)
        {
            capturedAtSeconds = 0;
            if (!identity.Binding.Equals(Binding) || !_units.TryGetValue(identity.Sequence, out var unit))
                return false;
            capturedAtSeconds = unit.CapturedAtSeconds;
            return true;
        }

        /// <summary>Closes this producer and releases its trace before its priority owner hook. Cohort owners prepare every sibling before public notifications.</summary>
        public void PrepareRetirement()
        {
            if (IsRetired)
                return;
            State = RuntimeTickInputOutboxState.Retired;
            _preparedRelease?.Dispose();
            _units.Clear();
            _origins.Clear();
            _latestContinuous.Clear();
            _repairOrder.Clear();
            _sessionFitsTransport = null;
            _retainedBytes = 0;
            ReceiptReceived = null;
            var owner = _retirementOwner;
            _retirementOwner = null;
            try { owner?.Invoke(); }
            catch (Exception error) { Debug.LogException(error); }
        }

        /// <summary>Publishes an already prepared retirement once. One observer cannot hide closure from another owner.</summary>
        public void PublishRetirement()
        {
            if (!IsRetired || _retirementPublished)
                return;
            _retirementPublished = true;
            var retired = Retired;
            Retired = null;
            if (retired == null)
                return;
            try
            {
                foreach (Action callback in retired.GetInvocationList())
                {
                    try { callback(); }
                    catch (Exception error) { Debug.LogException(error); }
                }
            }
            finally { Retired = null; }
        }

        public void Dispose() { PrepareRetirement(); PublishRetirement(); }

        private RuntimeTickInputPacket Packet(RuntimeTickInputPacket previous, RuntimeTickInputOutboxUnit unit)
        {
            var sequence = unit.Wire.Descriptor.Origin.Sequence;
            var previousCount = previous?.Origins.Count ?? 0;
            var index = 0;
            while (index < previousCount && previous.Origins[index].Origin.Sequence < sequence)
            {
                index++;
            }
            var existing = index < previousCount && previous.Origins[index].Origin.Sequence == sequence;
            var bundles = new RuntimeTickInputOriginBundle[previousCount + (existing ? 0 : 1)];
            for (var i = 0; i < index; i++)
            {
                bundles[i] = previous.Origins[i];
            }
            if (existing)
            {
                var original = previous.Origins[index];
                var wires = new RuntimeTickInputWireUnit[original.Units.Count + 1];
                for (var i = 0; i < original.Units.Count; i++)
                {
                    wires[i] = original.Units[i];
                }
                wires[wires.Length - 1] = unit.Wire;
                bundles[index] = original.WithUnits(wires);
            }
            else
            {
                var origin = _origins[sequence];
                bundles[index] = new RuntimeTickInputOriginBundle(origin.Identity, origin.ClientTick, origin.Payload, new[] { unit.Wire }, origin.Units[0].Descriptor.Unit.Sequence, origin.Units[origin.Units.Length - 1].Descriptor.Unit.Sequence);
            }
            for (var i = index + 1; i < bundles.Length; i++)
            {
                bundles[i] = previous.Origins[i - (existing ? 0 : 1)];
            }
            return new RuntimeTickInputPacket(new RuntimeTickInputPacketIdentity(Binding, _lastPacket + 1), CommandTypeId, _lastUnit, _lastRequired, bundles);
        }

        private bool Fits(RuntimeTickInputPacket packet, out RuntimeTickInputOutboxCode failure)
        {
            failure = RuntimeTickInputOutboxCode.PayloadTooLarge;
            if (packet.EncodedBytes > _limits.MaxPacketBytes)
                return false;
            try { return _fitsTransport?.Invoke(packet) != false && _sessionFitsTransport?.Invoke(packet) != false; }
            catch (Exception) { failure = RuntimeTickInputOutboxCode.TransportUnavailable; return false; }
        }

        private void TrimCompleted()
        {
            while (_retiredThrough != ulong.MaxValue && _units.TryGetValue(_retiredThrough + 1, out var unit) && unit.Applied && unit.Receipt != null)
            {
                var sequence = ++_retiredThrough;
                _units.Remove(sequence);
                _retainedBytes -= UNIT_METADATA_BYTES;
                if (_latestContinuous.TryGetValue(unit.Wire.Descriptor.GroupId, out var latest) && latest == sequence)
                    _latestContinuous.Remove(unit.Wire.Descriptor.GroupId);
                var origin = _origins[unit.Wire.Descriptor.Origin.Sequence];
                if (--origin.RemainingUnits == 0)
                {
                    _origins.Remove(origin.Identity.Sequence);
                    _retainedBytes -= origin.MetadataBytes + (origin.Payload?.Length ?? 0);
                }
            }
        }

        private void StopRepair(RuntimeTickInputOutboxUnit unit)
        {
            if (unit.RepairNode == null)
                return;
            _repairOrder.Remove(unit.RepairNode);
            unit.RepairNode = null;
        }

        private bool TryGetReplayUnit(RuntimeTickInputWireUnit wire, RuntimeTickInputConsumptionProof proof, out RuntimeTickInputOutboxUnit unit)
        {
            unit = null;
            if (proof != null && (wire.Descriptor.Unit.Sequence <= proof.CoveredThrough || proof.TryGetSparseStatus(wire.Descriptor.Unit, out _)))
                return false;
            return _units.TryGetValue(wire.Descriptor.Unit.Sequence, out unit) && !unit.Applied && (unit.Receipt == null || unit.Receipt.Accepted);
        }

        private void ReleaseAppliedPayload(RuntimeTickInputOutboxOrigin origin)
        {
            if (origin.Payload == null)
                return;
            foreach (var wire in origin.Units)
            {
                if (_units.TryGetValue(wire.Descriptor.Unit.Sequence, out var unit) && !unit.Applied)
                    return;
            }
            _retainedBytes -= origin.Payload.Length;
            origin.Payload = null;
        }

        private static bool ValidTime(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0;
        private bool ValidProof(RuntimeTickInputConsumptionProof proof)
        {
            if (proof == null || !proof.Binding.Equals(Binding) || proof.CoveredThrough > _lastUnit || proof.SparseStatuses.Count > _limits.MaxRetainedUnits || proof.SparseStatuses.Any(value => value.Unit.Sequence > _lastUnit))
                return false;
            // An owned unit is already sent. Only repair entries can invalidate the covered prefix.
            if (_repairOrder.Any(value => value.Wire.Descriptor.Unit.Sequence <= proof.CoveredThrough && !value.Sent))
                return false;
            foreach (var status in proof.SparseStatuses)
            {
                if (status.Unit.Sequence <= _retiredThrough)
                    continue;
                var unit = _units[status.Unit.Sequence];
                if (!unit.Sent || unit.Receipt != null && !ReceiptMatchesStatus(unit.Receipt, status) || unit.AppliedStatus.HasValue && !SameStatus(unit.AppliedStatus.Value, status))
                    return false;
            }
            return true;
        }
        private static bool ReceiptMatchesStatus(RuntimeTickInputReceiptEnvelope receipt, RuntimeTickInputUnitConsumption status) => receipt.Accepted ? status.Disposition == RuntimeTickInputUnitDisposition.Consumed : status.Disposition == RuntimeTickInputUnitDisposition.Rejected && receipt.RejectCode == status.RejectCode;
        private static bool SameStatus(RuntimeTickInputUnitConsumption first, RuntimeTickInputUnitConsumption second) => first.Disposition == second.Disposition && first.RejectCode == second.RejectCode && first.Assignment.Unit.Equals(second.Assignment.Unit) && first.Assignment.ClockId == second.Assignment.ClockId && first.Assignment.ClockIncarnation == second.Assignment.ClockIncarnation && first.Assignment.ConfigurationVersion == second.Assignment.ConfigurationVersion && first.Assignment.ServerTick == second.Assignment.ServerTick;
    }
}
