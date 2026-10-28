using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Temporal
{
    /// <summary>Fixed schema selection for one exact Store slot. Objects enter explicitly through enrolment.</summary>
    public class RuntimeTemporalStoreSelection
    {
        private readonly Type[] _types;
        public readonly RuntimeStore Store;
        public readonly RuntimeStoreTemporalOwnership Ownership;
        public readonly uint Epoch;
        public readonly uint StoreGeneration;

        public int Count => _types.Length;
        public bool IsCurrent => !Ownership.Retired && !Store.Retired && Store.Epoch == Epoch && Store.StoreGeneration == StoreGeneration;

        public RuntimeTemporalStoreSelection(RuntimeStore store, params Type[] componentTypes)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
            if (store.Retired || store.Epoch == 0 || store.StoreGeneration == 0)
                throw new ArgumentException("Temporal selection requires an adopted live Store slot.", nameof(store));
            if (componentTypes == null || componentTypes.Length == 0)
                throw new ArgumentException("Temporal selection requires component schemas.", nameof(componentTypes));
            var unique = new HashSet<Type>();
            _types = new Type[componentTypes.Length];
            for (var i = 0; i < componentTypes.Length; i++)
            {
                var type = componentTypes[i];
                if (type == null || type.IsAbstract || !typeof(GameRuntimeComponent).IsAssignableFrom(type) || !unique.Add(type))
                    throw new ArgumentException("Temporal selection requires unique concrete component types.", nameof(componentTypes));
                _types[i] = type;
            }
            Ownership = store.TemporalOwnership;
            Epoch = store.Epoch;
            StoreGeneration = store.StoreGeneration;
        }

        public Type TakeType(int index) => _types[index];

        public bool Contains(Type type)
        {
            foreach (var candidate in _types)
            {
                if (candidate == type)
                    return true;
            }
            return false;
        }
    }
}
