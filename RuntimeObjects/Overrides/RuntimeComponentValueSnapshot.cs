using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    /// <summary>
    /// Owns an immutable capture of one component's schema values. Reads and prepared restores receive
    /// independent copies. This is a value primitive, not a Store checkpoint or a write authorization.
    /// </summary>
    public class RuntimeComponentValueSnapshot
    {
        private readonly RuntimePatchCodecRegistry _registry;
        private readonly RuntimeComponentPatchCodec _codec;
        private readonly GameRuntimeComponent _values;

        public string SchemaHash => _registry.SchemaHash;
        public uint ComponentTypeId => _codec.ComponentTypeId;
        public Type ComponentRuntimeType => _codec.ComponentRuntimeType;
        public long EstimatedBytes => _codec.EstimateSchemaValueBytes(_values);

        public bool IsOwnedBy(RuntimePatchCodecRegistry registry) => ReferenceEquals(_registry, registry);

        public RuntimeComponentValueSnapshot(RuntimePatchCodecRegistry registry, GameRuntimeComponent source)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            _codec = registry.Get(source.GetType());
            _values = _codec.CloneOwnedSchemaValues(source);
        }

        public GameRuntimeComponent Copy()
        {
            return _codec.CloneOwnedSchemaValues(_values);
        }

        public T Copy<T>() where T : GameRuntimeComponent
        {
            if (typeof(T) != ComponentRuntimeType)
                throw new InvalidOperationException($"Snapshot contains {ComponentRuntimeType.FullName}, not {typeof(T).FullName}.");
            return (T)Copy();
        }

        public RuntimePreparedComponentValue PrepareRestore(RuntimePatchCodecRegistry registry, GameRuntimeComponent target)
        {
            if (!ReferenceEquals(registry, _registry))
                throw new InvalidOperationException("A schema value snapshot belongs to its capturing codec registry.");
            return new RuntimePreparedComponentValue(_codec, target, _values);
        }
    }
}
