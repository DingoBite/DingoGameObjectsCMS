using System;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    public partial class RuntimeStore
    {
        /// <summary>Projects selected temporal values from confirmed storage without changing the live object or its topology.</summary>
        public GameRuntimeObject TakeAuthoritativeReadObject(GameRuntimeObject current)
        {
            if (current == null)
                throw new ArgumentNullException(nameof(current));
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            var ownership = _temporalOwnership;
            if (ownership == null || !ownership.HasAuthoritativeSource(current.InstanceId))
                return current;
            return current.CreateReadProjection((typeId, component) => ownership.ResolveAuthoritativeComponent(current.InstanceId, typeId, component));
        }

        public T TakeAuthoritativeRO<T>(long objectId) where T : GameRuntimeComponent
        {
            if (Retired)
                throw new InvalidOperationException($"Cannot read authoritative values from retired Store '{Id}'.");
            var current = TakeRO(objectId);
            var component = current?.TakeRO<T>();
            if (component == null || _temporalOwnership == null)
                return component;
            return (T)_temporalOwnership.ResolveAuthoritativeComponent(objectId, typeof(T).GetId(), component);
        }
    }
}
