using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public delegate RuntimeCommandRejectCode RuntimeTypedCommandValidator<T>(T component, RuntimeTypedCommandExecutionContext context);

    public class RuntimeTypedCommandExecutionContext
    {
        private readonly Func<bool> _current;
        private readonly Func<bool> _ownerCurrent;
        private bool _finished;
        public readonly RuntimeCommandAuthority Authority;
        public readonly ulong Sequence;
        public readonly bool IsLocal;
        public int SenderConnectionId => Authority.SenderConnectionId;
        public uint ExpectedStoreGeneration => Authority.ExpectedStoreGeneration;
        public bool IsCurrent
        {
            get
            {
                if (_finished || !Authority.SessionReady || !Authority.AllowsStoreGeneration(Authority.ExpectedStoreGeneration) || _current?.Invoke() == false)
                    return false;
                return Authority.AllowsStoreGeneration(Authority.ExpectedStoreGeneration) && (_ownerCurrent?.Invoke() ?? true) && !_finished;
            }
        }
        public RuntimeCommandRejectCode RejectCode { get; private set; }

        public RuntimeTypedCommandExecutionContext(in RuntimeCommandAuthority authority, ulong sequence, bool isLocal, Func<bool> current, Func<bool> ownerIsCurrent = null) { Authority = authority; Sequence = sequence; IsLocal = isLocal; _current = current; _ownerCurrent = ownerIsCurrent; }
        public void Reject(RuntimeCommandRejectCode code)
        {
            if (!_finished && code != RuntimeCommandRejectCode.None && RejectCode == RuntimeCommandRejectCode.None)
                RejectCode = code;
        }
        public void Finish() => _finished = true;
    }

    public class RuntimeTypedCommandRegistration : IDisposable
    {
        public readonly Type ComponentType;
        public Func<GameRuntimeComponent, RuntimeTypedCommandExecutionContext, RuntimeCommandRejectCode> Validate { get; private set; }
        public Action<GameRuntimeComponent, RuntimeTypedCommandExecutionContext> Bind { get; private set; }
        public bool IsActive { get; private set; } = true;
        public object Metadata { get; private set; }
        public RuntimeTypedCommandRegistration(Type componentType, Func<GameRuntimeComponent, RuntimeTypedCommandExecutionContext, RuntimeCommandRejectCode> validate, Action<GameRuntimeComponent, RuntimeTypedCommandExecutionContext> bind, object metadata = null) { ComponentType = componentType; Validate = validate; Bind = bind; Metadata = metadata; }
        public void Dispose()
        {
            IsActive = false;
            Validate = null;
            Bind = null;
            Metadata = null;
        }
    }

    public class RuntimeGeneratedCommandCodec : IRuntimeCommandCodec<GameRuntimeComponent>
    {
        private readonly RuntimeCommandSchemaRegistry _schema;
        private readonly uint _type;
        private readonly RuntimeNetworkPatchCodecContext _codec;

        public RuntimeGeneratedCommandCodec(RuntimeCommandSchemaRegistry schema, uint type, StoreRealm realm, RuntimeSessionLife life = null)
        {
            _schema = schema;
            _type = type;
            _codec = life == null ? RuntimeNetworkPatchCodecContext.PayloadOnly : RuntimeNetworkPatchCodecContext.ForLife(life, realm);
        }
        public bool TryRead(byte[] payload, out GameRuntimeComponent component)
        {
            component = _schema.Decode(_type, payload, _codec).Components[0];
            return true;
        }
        public byte[] Write(in GameRuntimeComponent component)
        {
            var command = new GameRuntimeCommand();
            command.AddOrReplace(component);
            var payload = _schema.Encode(command, _codec, out var type);
            if (type != _type)
                throw new InvalidOperationException("Typed command codec cannot encode another command type.");
            return payload;
        }
    }

    public class RuntimeTypedCommandCoordinator : IDisposable
    {
        private readonly RuntimeCommandRegistry _registry = new();
        private readonly Dictionary<uint, RuntimeTypedCommandRegistration> _registrations = new();
        private readonly Dictionary<uint, (int Payload, RuntimeCommandRatePolicy Rate)> _limits = new();
        private RuntimeTypedCommandExecutionContext _execution;
        private RuntimeTypedCommandRegistration _executingRegistration;
        private ulong _localSequence;
        private bool _disposed;
        public readonly RuntimeCommandSchemaRegistry Schema;

        public RuntimeSessionLife Life { get; }

        public RuntimeTypedCommandCoordinator(RuntimeCommandSchemaRegistry schema, RuntimeSessionLife life = null)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            if (!schema.IsSealed)
                throw new InvalidOperationException("Typed commands require a sealed schema.");
            Life = life;
        }

        public IDisposable Register<T>(RuntimeTypedCommandValidator<T> validator, Action<T, RuntimeTypedCommandExecutionContext> binder, RuntimeCommandRatePolicy ratePolicy, object metadata = null) where T : GameRuntimeComponent, ICommandLogic
        {
            return Register(validator, binder, Schema.GetPayloadLimit(typeof(T)), ratePolicy, metadata);
        }

        public IDisposable Register<T>(RuntimeTypedCommandValidator<T> validator, Action<T, RuntimeTypedCommandExecutionContext> binder, int payloadLimit, RuntimeCommandRatePolicy ratePolicy, object metadata = null) where T : GameRuntimeComponent, ICommandLogic
        {
            if (_disposed || Life?.IsCurrent == false)
                throw new ObjectDisposedException(nameof(RuntimeTypedCommandCoordinator));
            if (validator == null || binder == null)
                throw new ArgumentNullException(validator == null ? nameof(validator) : nameof(binder));
            var type = Schema.GetTypeId(typeof(T));
            if (_limits.TryGetValue(type, out var limits))
            {
                if (limits.Payload != payloadLimit || limits.Rate.MessagesPerSecond != ratePolicy.MessagesPerSecond || limits.Rate.Burst != ratePolicy.Burst)
                    throw new InvalidOperationException("Typed command limits cannot change within an owner lifetime.");
            }
            else
                RegisterRoute(type, payloadLimit, ratePolicy);
            if (_registrations.TryGetValue(type, out var previous))
                previous.Dispose();
            var registration = new RuntimeTypedCommandRegistration(typeof(T), (component, context) => validator((T)component, context), (component, context) => binder((T)component, context), metadata);
            _registrations[type] = registration;
            return registration;
        }

        public T GetMetadata<T>(uint type) where T : class => _registrations.TryGetValue(type, out var registration) && registration.IsActive ? registration.Metadata as T : null;

        private void RegisterRoute(uint type, int payloadLimit, RuntimeCommandRatePolicy ratePolicy)
        {
            RuntimeCommandValidator<GameRuntimeComponent> validate = (in GameRuntimeComponent component, in RuntimeCommandAuthority authority) => Validate(component, type);
            RuntimeCommandResultHandler<GameRuntimeComponent> handle = (in GameRuntimeComponent component, in RuntimeCommandAuthority authority) => Execute(component, type);
            _registry.Register(type, new RuntimeGeneratedCommandCodec(Schema, type, StoreRealm.Server, Life), validate, handle, payloadLimit, ratePolicy);
            _limits.Add(type, (payloadLimit, ratePolicy));
        }

        public RuntimeCommandEnvelope Encode(GameRuntimeCommand command, uint expectedGeneration, ulong sequence, StoreRealm realm)
        {
            if (_disposed || Life?.IsCurrent == false)
                throw new ObjectDisposedException(nameof(RuntimeTypedCommandCoordinator));
            var codec = Life == null ? RuntimeNetworkPatchCodecContext.PayloadOnly : RuntimeNetworkPatchCodecContext.ForLife(Life, realm);
            var payload = Schema.Encode(command, codec, out var type);
            return new RuntimeCommandEnvelope { CommandTypeId = type, ClientSequence = sequence, ExpectedStoreGeneration = expectedGeneration, Payload = payload };
        }

        public RuntimeCommandResult Receive(in RuntimeCommandEnvelope envelope, in RuntimeCommandAuthority authority, double nowSeconds, Func<bool> isCurrent = null)
        {
            _registrations.TryGetValue(envelope.CommandTypeId, out var registration);
            if (_disposed || Life?.IsCurrent == false || isCurrent?.Invoke() == false)
                return new RuntimeCommandResult(envelope.ClientSequence, RuntimeCommandRejectCode.SessionNotReady);
            var value = envelope;
            var trusted = authority;
            var frame = new RuntimeTypedCommandExecutionContext(trusted.WithExpectedStoreGeneration(value.ExpectedStoreGeneration), value.ClientSequence, false, () => Current(value.CommandTypeId, registration, isCurrent), () => Current(value.CommandTypeId, registration, null));
            return Run(frame, registration, () => _registry.Dispatch(value, trusted, nowSeconds));
        }

        public RuntimeCommandResult DispatchLocal(GameRuntimeCommand command, in RuntimeCommandAuthority authority, Func<bool> isCurrent = null)
        {
            var sequence = ++_localSequence;
            var component = command != null && command.Components.Count == 1 && command.Components[0] is ICommandLogic ? command.Components[0] : null;
            var type = component != null && Schema.Contains(component.GetType()) ? Schema.GetTypeId(component.GetType()) : 0;
            _registrations.TryGetValue(type, out var registration);
            if (_disposed || Life?.IsCurrent == false || !authority.SessionReady || !authority.AllowsStoreGeneration(authority.ExpectedStoreGeneration) || isCurrent?.Invoke() == false)
                return new RuntimeCommandResult(sequence, RuntimeCommandRejectCode.SessionNotReady);
            if (component == null)
                return new RuntimeCommandResult(sequence, RuntimeCommandRejectCode.UnknownCommand);
            if (type == 0)
                type = Schema.GetTypeId(component.GetType());
            var frame = new RuntimeTypedCommandExecutionContext(authority, sequence, true, () => Current(type, registration, isCurrent), () => Current(type, registration, null));
            return Run(frame, registration, () =>
            {
                var code = Validate(component, type);
                return new RuntimeCommandResult(sequence, code == RuntimeCommandRejectCode.None ? Execute(component, type) : code);
            });
        }

        private RuntimeCommandResult Run(RuntimeTypedCommandExecutionContext frame, RuntimeTypedCommandRegistration registration, Func<RuntimeCommandResult> execute)
        {
            var previous = _execution;
            var previousRegistration = _executingRegistration;
            _execution = frame;
            _executingRegistration = registration;
            try
            {
                return execute();
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return new RuntimeCommandResult(frame.Sequence, RuntimeCommandRejectCode.HandlerFailed);
            }
            finally
            {
                frame.Finish();
                _execution = previous;
                _executingRegistration = previousRegistration;
            }
        }

        private RuntimeCommandRejectCode Validate(GameRuntimeComponent component, uint type)
        {
            var context = _execution;
            var registration = _executingRegistration;
            if (registration == null || !context.IsCurrent || !Current(type, registration, null) || component.GetType() != registration.ComponentType)
                return RuntimeCommandRejectCode.ValidationFailed;
            try
            {
                var code = registration.Validate(component, context);
                return context.IsCurrent && Current(type, registration, null) && code == RuntimeCommandRejectCode.None ? RuntimeCommandRejectCode.None : RuntimeCommandRejectCode.ValidationFailed;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return RuntimeCommandRejectCode.ValidationFailed;
            }
        }

        private RuntimeCommandRejectCode Execute(GameRuntimeComponent component, uint type)
        {
            var context = _execution;
            var registration = _executingRegistration;
            if (registration == null || !context.IsCurrent || !Current(type, registration, null))
                return RuntimeCommandRejectCode.ValidationFailed;
            registration.Bind(component, context);
            if (!context.IsCurrent || !Current(type, registration, null))
                return RuntimeCommandRejectCode.ValidationFailed;
            var command = new GameRuntimeCommand();
            command.AddOrReplace(component);
            RuntimeCommandExecutionUtils.Execute(command);
            return context.RejectCode;
        }

        private bool Current(uint type, RuntimeTypedCommandRegistration registration, Func<bool> current)
        {
            if (_disposed || Life?.IsCurrent == false || registration?.IsActive != true || !_registrations.TryGetValue(type, out var active) || !ReferenceEquals(active, registration))
                return false;
            return current?.Invoke() != false && !_disposed && Life?.IsCurrent != false && registration.IsActive && _registrations.TryGetValue(type, out active) && ReferenceEquals(active, registration);
        }
        public void RemoveConnection(int connectionId) => _registry.RemoveConnection(connectionId);
        public void Dispose()
        {
            _disposed = true;
            foreach (var registration in _registrations.Values)
            {
                registration.Dispose();
            }
            _registrations.Clear();
        }
    }
}
