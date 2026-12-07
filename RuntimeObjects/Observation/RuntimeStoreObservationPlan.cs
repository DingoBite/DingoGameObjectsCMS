using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Observation
{
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public class RuntimeStoreObservationAttribute : Attribute
    {
        public string Role { get; }
        public Type[] Components { get; }

        public RuntimeStoreObservationAttribute(string role, params Type[] components)
        {
            Role = role;
            Components = components;
        }
    }

    public class RuntimeStoreObservationRole
    {
        private readonly Type[] _components;

        public string Name { get; }

        public RuntimeStoreObservationRole(string name, params Type[] components)
        {
            Name = name;
            _components = (Type[])components.Clone();
        }

        public bool Includes(Type component) => Array.IndexOf(_components, component) >= 0;
    }

    public class RuntimeStoreObservationPlan
    {
        private readonly Dictionary<string, RuntimeStoreObservationRole> _roles = new(StringComparer.Ordinal);

        public RuntimeStoreObservationPlan(params RuntimeStoreObservationRole[] roles)
        {
            foreach (var role in roles)
            {
                _roles.Add(role.Name, role);
            }
        }

        public RuntimeStoreObservationRole GetRole(string name) => _roles[name];
    }

    public class RuntimeStoreObservationSelection
    {
        private readonly RuntimeStoreObservationPlan _plan;
        private readonly List<(long Id, RuntimeStoreObservationRole Role)> _targets = new();
        private RuntimeStore _store;

        public RuntimeStoreObservationSelection(RuntimeStoreObservationPlan plan)
        {
            _plan = plan;
        }

        public void Include(string role, RuntimeInstance address)
        {
            if (BelongsToStore(address))
                _targets.Add((address.Id, _plan.GetRole(role)));
        }

        internal bool BelongsToStore(RuntimeInstance address) => _store != null && address.Id >= RuntimeStore.STORE_ROOT_OBJECT_ID && address.Epoch != 0 && _store.IsRuntimeInstanceActive(address);

        internal void Reset(RuntimeStore store)
        {
            _store = store;
            _targets.Clear();
        }

        internal bool Includes(long id)
        {
            foreach (var target in _targets)
            {
                if (target.Id == id)
                    return true;
            }

            return false;
        }

        internal bool Includes(long id, Type component)
        {
            foreach (var target in _targets)
            {
                if (target.Id == id && target.Role.Includes(component))
                    return true;
            }

            return false;
        }
    }
}
