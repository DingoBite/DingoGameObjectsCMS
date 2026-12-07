using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    public class RuntimeServerCommandExecutionContext
    {
        private readonly Func<bool> _current;
        private bool _finished;
        public readonly ulong Sequence;
        public readonly uint ExpectedStoreGeneration;
        public readonly bool IsLocal;
        public bool IsCurrent => !_finished && (_current?.Invoke() ?? true) && !_finished;
        public RuntimeServerCommandExecutionContext(ulong sequence, uint generation, bool local, Func<bool> current) { Sequence = sequence; ExpectedStoreGeneration = generation; IsLocal = local; _current = current; }
        public void Finish() => _finished = true;
    }

    public class RuntimeServerCommandRegistration : IDisposable
    {
        public Action<GameRuntimeComponent, RuntimeServerCommandExecutionContext> Bind { get; private set; }
        public bool IsActive { get; private set; } = true;
        public RuntimeServerCommandRegistration(Action<GameRuntimeComponent, RuntimeServerCommandExecutionContext> bind) => Bind = bind;
        public void Dispose()
        {
            IsActive = false;
            Bind = null;
        }
    }

    public class RuntimeServerCommandCoordinator : IDisposable
    {
        private readonly Dictionary<uint, RuntimeServerCommandRegistration> _registrations = new();
        private ulong _localSequence;
        private bool _disposed;
        public readonly RuntimeCommandSchemaRegistry Schema;

        public RuntimeSessionLife Life { get; }
        private readonly RuntimeNetworkPatchCodecContext _codec;

        public RuntimeServerCommandCoordinator(RuntimeCommandSchemaRegistry schema, RuntimeSessionLife life = null)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            if (!schema.IsSealed)
                throw new InvalidOperationException("Server commands require a sealed schema.");
            Life = life;
            _codec = life == null ? RuntimeNetworkPatchCodecContext.PayloadOnly : RuntimeNetworkPatchCodecContext.ForLife(life, StoreRealm.Client);
        }

        public IDisposable Register<T>(Action<T, RuntimeServerCommandExecutionContext> binder) where T : GameRuntimeComponent, ICommandLogic
        {
            if (_disposed || Life?.IsCurrent == false)
                throw new ObjectDisposedException(nameof(RuntimeServerCommandCoordinator));
            if (binder == null)
                throw new ArgumentNullException(nameof(binder));
            var type = Schema.GetTypeId(typeof(T));
            if (_registrations.TryGetValue(type, out var previous))
                previous.Dispose();
            var registration = new RuntimeServerCommandRegistration((component, context) => binder((T)component, context));
            _registrations[type] = registration;
            return registration;
        }

        public bool Receive(in RuntimeCommandEnvelope envelope, Func<bool> isCurrent)
        {
            if (_disposed || Life?.IsCurrent == false || envelope.ClientSequence == 0 || envelope.ExpectedStoreGeneration == 0 || envelope.Payload == null || envelope.Payload.Length > RuntimeProtocol.MAX_SERVER_COMMAND_BYTES || !_registrations.TryGetValue(envelope.CommandTypeId, out var registration) || isCurrent?.Invoke() == false)
                return false;
            try
            {
                var command = Schema.Decode(envelope.CommandTypeId, envelope.Payload, _codec);
                return Execute(command, envelope.CommandTypeId, registration, envelope.ClientSequence, envelope.ExpectedStoreGeneration, false, isCurrent);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return false;
            }
        }

        public bool ExecuteLocal(GameRuntimeCommand command, uint expectedGeneration, Func<bool> isCurrent = null)
        {
            if (_disposed || Life?.IsCurrent == false || expectedGeneration == 0 || command == null || command.Components.Count != 1)
                return false;
            var type = Schema.GetTypeId(command.Components[0].GetType());
            if (!_registrations.TryGetValue(type, out var registration) || isCurrent?.Invoke() == false)
                return false;
            return Execute(command, type, registration, ++_localSequence, expectedGeneration, true, isCurrent);
        }

        private bool Execute(GameRuntimeCommand command, uint type, RuntimeServerCommandRegistration registration, ulong sequence, uint generation, bool local, Func<bool> current)
        {
            bool IsCurrent()
            {
                if (_disposed || Life?.IsCurrent == false || !registration.IsActive || !_registrations.TryGetValue(type, out var active) || !ReferenceEquals(active, registration) || current?.Invoke() == false)
                    return false;
                return !_disposed && Life?.IsCurrent != false && registration.IsActive && _registrations.TryGetValue(type, out active) && ReferenceEquals(active, registration);
            }
            var context = new RuntimeServerCommandExecutionContext(sequence, generation, local, IsCurrent);
            try
            {
                if (!context.IsCurrent)
                    return false;
                registration.Bind(command.Components[0], context);
                if (!context.IsCurrent)
                    return false;
                RuntimeCommandExecutionUtils.Execute(command);
                return true;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return false;
            }
            finally
            {
                context.Finish();
            }
        }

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
