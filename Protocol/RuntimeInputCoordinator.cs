using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public class RuntimeInputRegistration : IDisposable
    {
        private Action _dispose;
        public readonly uint TypeId;
        public readonly Func<GameRuntimeCommand, RuntimeCommandAuthority, RuntimeCommandRejectCode> Validate;
        public readonly Action<GameRuntimeCommand, RuntimeInputExecutionContext, RuntimeInputCompletion> Bind;
        public bool IsActive => _dispose != null;

        public RuntimeInputRegistration(uint typeId, Func<GameRuntimeCommand, RuntimeCommandAuthority, RuntimeCommandRejectCode> validate, Action<GameRuntimeCommand, RuntimeInputExecutionContext, RuntimeInputCompletion> bind, Action dispose)
        {
            TypeId = typeId;
            Validate = validate;
            Bind = bind;
            _dispose = dispose;
        }

        public void Dispose() { var dispose = _dispose; _dispose = null; dispose?.Invoke(); }
    }

    public class RuntimeInputRegistrationSlot
    {
        public readonly uint TypeId;
        public readonly int PayloadLimit;
        public readonly RuntimeCommandRatePolicy RatePolicy;
        public RuntimeInputRegistration Current;

        public RuntimeInputRegistrationSlot(uint typeId, int payloadLimit, RuntimeCommandRatePolicy ratePolicy) { TypeId = typeId; PayloadLimit = payloadLimit; RatePolicy = ratePolicy; }
    }

    public class RuntimeInputTerminal
    {
        public ulong LastSequence;
        public readonly RuntimeInputStoreRevision[] Stores;

        public RuntimeInputTerminal(ulong sequence, RuntimeInputStoreRevision[] stores) { LastSequence = sequence; Stores = stores; }
    }

    public class RuntimeInputStream
    {
        public readonly int Key;
        public readonly int SenderConnectionId;
        public readonly RuntimeCommandRegistry Admission = new();
        public readonly Dictionary<ulong, RuntimeInputCompletion> Pending = new();
        public readonly SortedDictionary<ulong, RuntimeInputTerminal> Terminal = new();
        public readonly Dictionary<NetStoreRef, ulong> CommittedStores = new();
        public ulong LastReceivedSequence;
        public ulong CommittedThrough;

        public RuntimeInputStream(int key, int senderConnectionId) { Key = key; SenderConnectionId = senderConnectionId; }

        public void RecordTerminal(ulong sequence, RuntimeInputStoreRevision[] stores)
        {
            if (stores.Length == 0 && Terminal.Count > 0)
            {
                var last = Terminal.Last();
                if (last.Value.Stores.Length == 0 && last.Value.LastSequence + 1 == sequence)
                {
                    last.Value.LastSequence = sequence;
                    return;
                }
            }
            Terminal[sequence] = new RuntimeInputTerminal(sequence, stores);
        }

        public void AdvanceCommitted()
        {
            while (CommittedThrough != ulong.MaxValue && Terminal.TryGetValue(CommittedThrough + 1, out var next))
            {
                Terminal.Remove(CommittedThrough + 1);
                foreach (var dependency in next.Stores)
                {
                    if (!CommittedStores.TryGetValue(dependency.Store, out var revision) || revision < dependency.StoreRevision)
                        CommittedStores[dependency.Store] = dependency.StoreRevision;
                }
                CommittedThrough = next.LastSequence;
            }
        }
    }

    public class RuntimeInputCommandCodec : IRuntimeCommandCodec<GameRuntimeCommand>
    {
        private readonly RuntimeCommandSchemaRegistry _schema;
        private readonly uint _typeId;

        private readonly RuntimeNetworkPatchCodecContext _codec;

        public RuntimeInputCommandCodec(RuntimeCommandSchemaRegistry schema, uint typeId, RuntimeNetworkPatchCodecContext codec = null)
        {
            _schema = schema;
            _typeId = typeId;
            _codec = codec ?? RuntimeNetworkPatchCodecContext.PayloadOnly;
        }
        public bool TryRead(byte[] payload, out GameRuntimeCommand command) { command = _schema.Decode(_typeId, payload, _codec); return command != null; }
        public byte[] Write(in GameRuntimeCommand command) => _schema.Encode(command, _codec, out _);
    }

    /// <summary>Owns input admission and final publication, while the domain owns its simulation clock.</summary>
    public class RuntimeInputCoordinator : IDisposable
    {
        private const int LOCAL_STREAM = int.MinValue;
        private const int MAX_COMPLETION_FLUSH_PASSES = 64;
        private readonly Dictionary<uint, RuntimeInputRegistrationSlot> _slots = new();
        private readonly Dictionary<int, RuntimeInputStream> _streams = new();
        private RuntimeInputCompletion _dispatching;
        private bool _scheduled, _flushing, _rescheduleRequested, _disposed;
        public RuntimeCommandSchemaRegistry Schema { get; }

        public RuntimeSessionLife Life { get; }
        private readonly RuntimeNetworkPatchCodecContext _codec;
        private RuntimeStoreRegistry Stores => Life.Context.Stores;
        private bool HasCurrentLife => !_disposed && Life.IsCurrent;

        public RuntimeInputCoordinator(RuntimeCommandSchemaRegistry schema, RuntimeSessionLife life)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            if (!schema.IsSealed)
                throw new ArgumentException("Input command schema must be sealed before use.", nameof(schema));
            Life = life ?? throw new ArgumentNullException(nameof(life));
            _codec = RuntimeNetworkPatchCodecContext.ForLife(life, StoreRealm.Server);
        }

        public IDisposable Register<T>(Action<T, RuntimeInputExecutionContext, RuntimeInputCompletion> binder, RuntimeCommandValidator<T> validator, RuntimeCommandRatePolicy ratePolicy) where T : GameRuntimeComponent, ICommandLogic
        {
            return Register(binder, validator, Schema.GetPayloadLimit(typeof(T)), ratePolicy);
        }

        public IDisposable Register<T>(Action<T, RuntimeInputExecutionContext, RuntimeInputCompletion> binder, RuntimeCommandValidator<T> validator, int payloadLimit, RuntimeCommandRatePolicy ratePolicy) where T : GameRuntimeComponent, ICommandLogic
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RuntimeInputCoordinator));
            if (binder == null || validator == null)
                throw new ArgumentNullException(binder == null ? nameof(binder) : nameof(validator));
            if (payloadLimit <= 0)
                throw new ArgumentOutOfRangeException(nameof(payloadLimit));
            var typeId = Schema.GetTypeId(typeof(T));
            if (!_slots.TryGetValue(typeId, out var slot))
            {
                slot = new RuntimeInputRegistrationSlot(typeId, payloadLimit, ratePolicy);
                _slots.Add(typeId, slot);
                foreach (var stream in _streams.Values.ToArray())
                {
                    Install(stream, slot);
                }
            }
            else if (slot.PayloadLimit != payloadLimit || slot.RatePolicy.MessagesPerSecond != ratePolicy.MessagesPerSecond || slot.RatePolicy.Burst != ratePolicy.Burst)
                throw new InvalidOperationException("An input registration cannot change its admission limits within a coordinator lifetime.");
            slot.Current?.Dispose();
            RuntimeInputRegistration registration = null;
            registration = new RuntimeInputRegistration(typeId, (command, authority) => command.TryGet<T>(out var component) ? validator(component, authority) : RuntimeCommandRejectCode.MalformedPayload, (command, context, completion) => binder(command.Get<T>(), context, completion), () => Retire(registration));
            slot.Current = registration;
            return registration;
        }

        public void Receive(int connectionId, in RuntimeCommandEnvelope envelope, in RuntimeCommandAuthority authority, double nowSeconds, Action<RuntimeInputReceipt> receipt, Func<bool> isCurrent)
        {
            if (_disposed)
                return;
            ReceiveCore(connectionId, envelope, authority, nowSeconds, receipt, isCurrent);
        }

        public ulong DispatchLocal(GameRuntimeCommand command, in RuntimeCommandAuthority authority, Action<RuntimeInputReceipt> receipt, Func<bool> isCurrent)
        {
            if (!HasCurrentLife || !Current(isCurrent) || !HasCurrentLife)
                return 0;
            var payload = Schema.Encode(command, _codec, out var typeId);
            var stream = GetStream(LOCAL_STREAM, authority.SenderConnectionId);
            if (stream.LastReceivedSequence == ulong.MaxValue)
                return 0;
            var sequence = stream.LastReceivedSequence + 1;
            var envelope = new RuntimeCommandEnvelope { CommandTypeId = typeId, ClientSequence = sequence, ExpectedStoreGeneration = authority.ExpectedStoreGeneration, Payload = payload };
            ReceiveCore(LOCAL_STREAM, envelope, authority, Time.realtimeSinceStartupAsDouble, receipt, isCurrent);
            return sequence;
        }

        public bool ForgetLocalInput(ulong sequence)
        {
            if (!_streams.TryGetValue(LOCAL_STREAM, out var stream) || !stream.Pending.TryGetValue(sequence, out var completion))
                return false;
            RetireCompletion(completion);
            return true;
        }

        public void RemoveConnection(int connectionId)
        {
            foreach (var stream in _streams.Values.Where(value => value.Key == connectionId || value.Key == LOCAL_STREAM && value.SenderConnectionId == connectionId).ToArray())
            {
                _streams.Remove(stream.Key);
                foreach (var completion in stream.Pending.Values)
                {
                    completion.Finish(RuntimeInputCompletionState.Retired);
                }
                stream.Pending.Clear();
            }
        }

        public bool IsCurrent(RuntimeInputCompletion completion) => Owns(completion) && Current(completion.Current) && Owns(completion);

        public void Reject(RuntimeInputCompletion completion, RuntimeCommandRejectCode code)
        {
            if (code == RuntimeCommandRejectCode.None)
                throw new ArgumentException("An input rejection requires a failure code.", nameof(code));
            if ((completion.State is RuntimeInputCompletionState.Pending or RuntimeInputCompletionState.Processed) && IsCurrent(completion))
                FinishFailure(completion, code);
        }

        public void ScheduleCompletion()
        {
            if (_disposed)
                return;
            if (_flushing)
            {
                _rescheduleRequested = true;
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
                _rescheduleRequested = true;
                return;
            }
            CoroutineParent.RemoveLateUpdater(this);
            _scheduled = false;
            _flushing = true;
            try
            {
                var pending = _streams.Values.SelectMany(stream => stream.Pending.Values).ToArray();
                foreach (var completion in pending)
                {
                    if (!IsCurrent(completion))
                        RetireCompletion(completion);
                }
                var processed = pending.Where(value => value.State == RuntimeInputCompletionState.Processed && IsCurrent(value)).ToArray();
                var stores = new HashSet<RuntimeStore>();
                var failures = new HashSet<RuntimeStore>();
                foreach (var completion in processed)
                {
                    foreach (var store in completion.Stores)
                    {
                        if (store != null)
                            stores.Add(store);
                    }
                }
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
                    Debug.LogException(new InvalidOperationException("Input completion stores did not reach shared quiescence after 64 flush passes."));
                }
                foreach (var completion in processed)
                {
                    if (!IsCurrent(completion))
                    {
                        RetireCompletion(completion);
                        continue;
                    }
                    if (completion.Stores.Any(store => !Active(store) || failures.Contains(store)))
                    {
                        FinishFailure(completion, RuntimeCommandRejectCode.HandlerFailed);
                        continue;
                    }
                    var dependencies = completion.Stores.Distinct().Select(store => new RuntimeInputStoreRevision(new NetStoreRef(store.Id, store.StoreGeneration), store.StoreRevision)).ToArray();
                    var stream = completion.Stream;
                    completion.Finish(RuntimeInputCompletionState.Committed);
                    stream.RecordTerminal(completion.Sequence, dependencies);
                }
                foreach (var stream in _streams.Values.ToArray())
                {
                    stream.AdvanceCommitted();
                    var ready = stream.Pending.Values.Where(value => value.State == RuntimeInputCompletionState.Committed && value.Sequence <= stream.CommittedThrough).OrderBy(value => value.Sequence).ToArray();
                    foreach (var completion in ready)
                    {
                        if (!IsCurrent(completion))
                        {
                            RetireCompletion(completion);
                            continue;
                        }
                        if (completion.Stores.Any(store => !Active(store)) || stream.CommittedStores.Keys.Any(reference => !Stores.TryGetRuntimeStore(reference.StoreId, reference.StoreGeneration, StoreRealm.Server, out var store) || store.Retired))
                        {
                            FinishFailure(completion, RuntimeCommandRejectCode.HandlerFailed);
                            continue;
                        }
                        stream.Pending.Remove(completion.Sequence);
                        completion.Finish(RuntimeInputCompletionState.Finalized);
                        var committed = stream.CommittedStores.Select(pair => new RuntimeInputStoreRevision(pair.Key, pair.Value)).ToArray();
                        Publish(completion, new RuntimeInputReceipt(completion.Sequence, stream.CommittedThrough, RuntimeCommandRejectCode.None, committed));
                    }
                }
            }
            finally
            {
                _flushing = false;
                var reschedule = _rescheduleRequested || _streams.Values.Any(stream => stream.Pending.Values.Any(value => value.State == RuntimeInputCompletionState.Processed));
                _rescheduleRequested = false;
                if (!_disposed && reschedule)
                    ScheduleCompletion();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CoroutineParent.RemoveLateUpdater(this);
            _scheduled = false;
            _rescheduleRequested = false;
            foreach (var stream in _streams.Values)
            {
                foreach (var completion in stream.Pending.Values)
                {
                    completion.Finish(RuntimeInputCompletionState.Retired);
                }
            }
            _streams.Clear();
            foreach (var slot in _slots.Values)
            {
                slot.Current?.Dispose();
            }
            _slots.Clear();
        }

        private void ReceiveCore(int streamKey, in RuntimeCommandEnvelope envelope, in RuntimeCommandAuthority authority, double nowSeconds, Action<RuntimeInputReceipt> receipt, Func<bool> isCurrent)
        {
            if (!HasCurrentLife || !Current(isCurrent) || !HasCurrentLife)
                return;
            if (!authority.SessionReady)
            {
                receipt(new RuntimeInputReceipt(envelope.ClientSequence, 0, RuntimeCommandRejectCode.SessionNotReady, null));
                return;
            }
            var stream = GetStream(streamKey, authority.SenderConnectionId);
            if (envelope.ClientSequence == 0 || envelope.ClientSequence <= stream.LastReceivedSequence)
                return;
            if (stream.LastReceivedSequence == ulong.MaxValue || envelope.ClientSequence != stream.LastReceivedSequence + 1)
            {
                receipt(new RuntimeInputReceipt(envelope.ClientSequence, 0, RuntimeCommandRejectCode.InvalidSequence, null));
                return;
            }
            stream.LastReceivedSequence = envelope.ClientSequence;
            _slots.TryGetValue(envelope.CommandTypeId, out var slot);
            var registration = slot?.Current?.IsActive == true ? slot.Current : null;
            var completion = new RuntimeInputCompletion(this, stream, registration, envelope.ClientSequence, receipt, isCurrent);
            stream.Pending.Add(envelope.ClientSequence, completion);
            var previous = _dispatching;
            _dispatching = completion;
            try
            {
                var result = stream.Admission.Dispatch(envelope, authority, nowSeconds);
                if (!result.Accepted && completion.State is RuntimeInputCompletionState.Pending or RuntimeInputCompletionState.Processed)
                    FinishFailure(completion, result.RejectCode);
            }
            finally { _dispatching = previous; }
        }

        private RuntimeInputStream GetStream(int key, int sender)
        {
            if (_streams.TryGetValue(key, out var stream))
                return stream;
            stream = new RuntimeInputStream(key, sender);
            foreach (var slot in _slots.Values)
            {
                Install(stream, slot);
            }
            _streams.Add(key, stream);
            return stream;
        }

        private void Install(RuntimeInputStream stream, RuntimeInputRegistrationSlot slot)
        {
            stream.Admission.Register(slot.TypeId, new RuntimeInputCommandCodec(Schema, slot.TypeId, _codec), (in GameRuntimeCommand command, in RuntimeCommandAuthority authority) => _dispatching != null && IsCurrent(_dispatching) && ReferenceEquals(slot.Current, _dispatching.Registration) ? slot.Current.Validate(command, authority) : RuntimeCommandRejectCode.ValidationFailed, (in GameRuntimeCommand command, in RuntimeCommandAuthority authority) =>
            {
                var completion = _dispatching;
                if (completion == null || !IsCurrent(completion) || !ReferenceEquals(slot.Current, completion.Registration))
                    return RuntimeCommandRejectCode.ValidationFailed;
                completion.Registration.Bind(command, new RuntimeInputExecutionContext(authority, completion.Sequence), completion);
                if (IsCurrent(completion))
                    RuntimeCommandExecutionUtils.Execute(command);
                return RuntimeCommandRejectCode.None;
            }, slot.PayloadLimit, slot.RatePolicy);
        }

        private void FinishFailure(RuntimeInputCompletion completion, RuntimeCommandRejectCode code)
        {
            if (!completion.Stream.Pending.Remove(completion.Sequence))
                return;
            var committed = completion.State == RuntimeInputCompletionState.Committed;
            completion.Finish(RuntimeInputCompletionState.Finalized);
            if (!committed)
                completion.Stream.RecordTerminal(completion.Sequence, Array.Empty<RuntimeInputStoreRevision>());
            if (completion.Stream.Pending.Values.Any(value => value.State == RuntimeInputCompletionState.Committed))
                ScheduleCompletion();
            Publish(completion, new RuntimeInputReceipt(completion.Sequence, 0, code, null));
        }

        private void Retire(RuntimeInputRegistration registration)
        {
            foreach (var completion in _streams.Values.SelectMany(stream => stream.Pending.Values).Where(value => ReferenceEquals(value.Registration, registration)).ToArray())
            {
                RetireCompletion(completion);
            }
        }

        private void RetireCompletion(RuntimeInputCompletion completion)
        {
            if (completion.Stream.Pending.Remove(completion.Sequence))
            {
                var committed = completion.State == RuntimeInputCompletionState.Committed;
                completion.Finish(RuntimeInputCompletionState.Retired);
                if (!committed)
                    completion.Stream.RecordTerminal(completion.Sequence, Array.Empty<RuntimeInputStoreRevision>());
                if (completion.Stream.Pending.Values.Any(value => value.State == RuntimeInputCompletionState.Committed))
                    ScheduleCompletion();
            }
        }

        private bool Active(RuntimeStore store) => store != null && Stores.TryGetRuntimeStore(store.Id, store.StoreGeneration, StoreRealm.Server, out var active) && ReferenceEquals(active, store) && !store.Retired;
        private bool Owns(RuntimeInputCompletion completion) => PublicationCurrent(completion) && (completion.State is RuntimeInputCompletionState.Pending or RuntimeInputCompletionState.Processed or RuntimeInputCompletionState.Committed) && completion.Registration?.IsActive == true && completion.Stream.Pending.TryGetValue(completion.Sequence, out var pending) && ReferenceEquals(pending, completion);

        private bool PublicationCurrent(RuntimeInputCompletion completion) => HasCurrentLife && completion.Registration?.IsActive != false && _streams.TryGetValue(completion.Stream.Key, out var stream) && ReferenceEquals(stream, completion.Stream);

        private void Publish(RuntimeInputCompletion completion, RuntimeInputReceipt receipt)
        {
            if (!PublicationCurrent(completion) || !Current(completion.Current) || !PublicationCurrent(completion))
                return;
            try { completion.Receipt(receipt); }
            catch (Exception error) { Debug.LogException(error); }
        }

        private static bool Current(Func<bool> current)
        {
            try { return current == null || current(); }
            catch (Exception error) { Debug.LogException(error); return false; }
        }
    }
}
