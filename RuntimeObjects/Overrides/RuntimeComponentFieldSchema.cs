using System;
using System.Collections.Generic;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    /// <summary>Owned numeric shape of the exact serialized component. Collections and canonical atoms are leaves.</summary>
    public class RuntimeComponentFieldSchema
    {
        public readonly Type ComponentRuntimeType;
        public readonly IReadOnlyList<uint> RootFieldIds;
        public readonly IReadOnlyList<IReadOnlyList<uint>> LeafPaths;

        public RuntimeComponentFieldSchema(Type componentRuntimeType, params uint[][] leafPaths)
        {
            ComponentRuntimeType = componentRuntimeType ?? throw new ArgumentNullException(nameof(componentRuntimeType));
            if (leafPaths == null)
                throw new ArgumentNullException(nameof(leafPaths));
            var owned = new uint[leafPaths.Length][];
            for (var i = 0; i < leafPaths.Length; i++)
            {
                if (leafPaths[i] == null || leafPaths[i].Length == 0)
                    throw new ArgumentException("Serialized field leaves require non-empty numeric paths.", nameof(leafPaths));
                owned[i] = (uint[])leafPaths[i].Clone();
            }
            Array.Sort(owned, ComparePaths);
            var roots = new List<uint>();
            var leaves = new IReadOnlyList<uint>[owned.Length];
            for (var i = 0; i < owned.Length; i++)
            {
                if (i > 0 && IsPrefix(owned[i - 1], owned[i]))
                    throw new ArgumentException("Serialized field leaves cannot duplicate or contain one another.", nameof(leafPaths));
                if (i == 0 || owned[i - 1][0] != owned[i][0])
                    roots.Add(owned[i][0]);
                leaves[i] = Array.AsReadOnly(owned[i]);
            }
            RootFieldIds = Array.AsReadOnly(roots.ToArray());
            LeafPaths = Array.AsReadOnly(leaves);
        }

        private static int ComparePaths(uint[] first, uint[] second)
        {
            var count = Math.Min(first.Length, second.Length);
            for (var i = 0; i < count; i++)
            {
                var comparison = first[i].CompareTo(second[i]);
                if (comparison != 0)
                    return comparison;
            }
            return first.Length.CompareTo(second.Length);
        }

        private static bool IsPrefix(uint[] first, uint[] second)
        {
            if (first.Length > second.Length)
                return false;
            for (var i = 0; i < first.Length; i++)
            {
                if (first[i] != second[i])
                    return false;
            }
            return true;
        }
    }
}
