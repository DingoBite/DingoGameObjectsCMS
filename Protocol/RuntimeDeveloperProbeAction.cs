#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Sessions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace DingoGameObjectsCMS.Protocol
{
    class RuntimeDeveloperProbeAction : IRuntimeInspectorAction, IDisposable
    {
        private const uint COMMAND_TYPE = 0x44505242;
        private readonly RuntimeSessionLife _life;
        private readonly RuntimeInspectionSession _inspection;
        private readonly RuntimeStoreHandle _handle;
        private readonly GameRuntimeObject _target;
        private readonly Func<int> _currentParticipant;
        private readonly Predicate<int> _hasPermission;
        private readonly RuntimeCommandRegistry _commands = new();
        private readonly RuntimeDeveloperProbeCodec _codec = new();
        private readonly Dictionary<int, ulong> _lastSequences = new();
        private bool _closed;
        private ulong _applications;
        public string Operation => RuntimeDeveloperProbeFixture.OPERATION;

        public RuntimeDeveloperProbeAction(RuntimeSessionLife life, RuntimeStoreHandle handle, GameRuntimeObject target, Func<int> currentParticipant, Predicate<int> hasPermission)
        {
            _life = life;
            _inspection = life.GetInspection();
            _handle = handle;
            _target = target;
            _currentParticipant = currentParticipant;
            _hasPermission = hasPermission;
            _commands.Register<long>(COMMAND_TYPE, _codec, Validate, Apply, sizeof(long), new RuntimeCommandRatePolicy(8, 8));
        }

        public JObject Describe(RuntimeStore store, GameRuntimeObject target)
        {
            if (!Matches(store, target))
                return null;
            var participant = _currentParticipant();
            var permitted = _hasPermission(participant);
            _lastSequences.TryGetValue(participant, out var previous);
            return new JObject { ["sequence"] = previous + 1, ["applications"] = _applications, ["permitted"] = permitted, ["unavailableReason"] = permitted ? null : "participant-lacks-developer-permission" };
        }

        public JObject Request(RuntimeStore store, GameRuntimeObject target, JObject request)
        {
            if (!Matches(store, target) || request == null)
                return RuntimeInspectionResult.Failure("probe-target-unavailable");
            var participant = _currentParticipant();
            var envelope = new RuntimeCommandEnvelope
            {
                CommandTypeId = COMMAND_TYPE,
                ExpectedStoreGeneration = _handle.StoreGeneration,
                ClientSequence = request.Value<ulong>("sequence"),
                Payload = _codec.Write(target.InstanceId)
            };
            var authority = new RuntimeCommandAuthority(participant, _life.IsCurrent, generation => generation == _handle.StoreGeneration);
            var result = _commands.Dispatch(envelope, authority, Time.realtimeSinceStartupAsDouble);
            if (result.RejectCode != RuntimeCommandRejectCode.InvalidSequence && result.RejectCode != RuntimeCommandRejectCode.SessionNotReady)
                _lastSequences[participant] = result.ClientSequence;
            return new JObject { ["ok"] = result.Accepted, ["reason"] = result.RejectCode.ToString(), ["sequence"] = result.ClientSequence, ["applications"] = _applications };
        }

        private RuntimeCommandRejectCode Validate(in long objectId, in RuntimeCommandAuthority authority)
        {
            if (_closed || objectId != _target.InstanceId || !_handle.TryResolve(_life.Context, out var store) || !store.TryTakeRO(objectId, out var current) || !ReferenceEquals(current, _target) || !_hasPermission(authority.SenderConnectionId))
                return RuntimeCommandRejectCode.ValidationFailed;
            return RuntimeCommandRejectCode.None;
        }

        private void Apply(in long objectId, in RuntimeCommandAuthority authority) => _applications++;

        private bool Matches(RuntimeStore store, GameRuntimeObject target) => !_closed && ReferenceEquals(target, _target) && _handle.TryResolve(_life.Context, out var bound) && ReferenceEquals(bound, store) && store.TryTakeRO(target.InstanceId, out var current) && ReferenceEquals(current, _target);

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            _inspection.Unregister(this);
            _lastSequences.Clear();
        }
    }

    class RuntimeDeveloperProbeCodec : IRuntimeCommandCodec<long>
    {
        public bool TryRead(byte[] payload, out long objectId)
        {
            objectId = 0;
            if (payload == null || payload.Length != sizeof(long))
                return false;
            objectId = BinaryPrimitives.ReadInt64LittleEndian(payload);
            return true;
        }

        public byte[] Write(in long objectId)
        {
            var result = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(result, objectId);
            return result;
        }
    }
}
#endif
