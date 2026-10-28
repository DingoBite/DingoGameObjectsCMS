using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    public enum RuntimePreparedComponentValueState : byte
    {
        Ready,
        Applied,
        Released,
        Failed,
    }

    /// <summary>
    /// A single-use, target-bound installation. For generated codecs all copying happens during
    /// preparation; Apply transfers private values without replacing the target or invoking lifecycle.
    /// The Store owner must validate its generations and admit writes before applying a prepared value.
    /// </summary>
    public class RuntimePreparedComponentValue : IDisposable
    {
        private readonly RuntimeComponentPatchCodec _codec;
        private GameRuntimeComponent _target;
        private GameRuntimeComponent _prepared;

        public RuntimePreparedComponentValueState State { get; private set; }
        public long EstimatedBytes => State == RuntimePreparedComponentValueState.Ready ? _codec.EstimateSchemaValueBytes(_prepared) : throw new InvalidOperationException("Only a ready preparation owns staged values.");

        public RuntimePreparedComponentValue(RuntimeComponentPatchCodec codec, GameRuntimeComponent target, GameRuntimeComponent source)
        {
            _codec = codec ?? throw new ArgumentNullException(nameof(codec));
            if (!codec.SupportsPreparedSchemaRestore)
                throw new NotSupportedException($"Codec {codec.ComponentTypeId} does not support prepared schema restore.");
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (target.GetType() != codec.ComponentRuntimeType)
                throw new InvalidOperationException($"Schema restore expected {codec.ComponentRuntimeType.FullName}, received {target.GetType().FullName}.");
            _prepared = codec.CloneOwnedSchemaValues(source);
            if (ReferenceEquals(_prepared, target))
                throw new InvalidOperationException("Prepared schema values must be independent of their target.");
            _target = target;
            State = RuntimePreparedComponentValueState.Ready;
        }

        public void Apply()
        {
            if (State != RuntimePreparedComponentValueState.Ready)
                throw new InvalidOperationException($"Prepared component value is {State}, not Ready.");
            var target = _target;
            var prepared = _prepared;
            _target = null;
            _prepared = null;
            // Consume before entering codec code: even a faulty custom codec must never be retried.
            State = RuntimePreparedComponentValueState.Failed;
            _codec.InstallPreparedSchemaValues(target, prepared);
            State = RuntimePreparedComponentValueState.Applied;
        }

        public void Dispose()
        {
            if (State != RuntimePreparedComponentValueState.Ready)
                return;
            _target = null;
            _prepared = null;
            State = RuntimePreparedComponentValueState.Released;
        }
    }
}
