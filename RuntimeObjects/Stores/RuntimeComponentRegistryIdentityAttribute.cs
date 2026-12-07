using System;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.RuntimeObjects.Stores
{
    /// <summary>Keeps a moved runtime component's existing registry fingerprint while its numeric ID resolves to the current compiled type.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false), Preserve]
    public sealed class RuntimeComponentRegistryIdentityAttribute : Attribute
    {
        public readonly string AssemblyName;
        public readonly string FullName;

        public RuntimeComponentRegistryIdentityAttribute(string assemblyName, string fullName)
        {
            AssemblyName = Validate(assemblyName, nameof(assemblyName));
            FullName = Validate(fullName, nameof(fullName));
        }

        private static string Validate(string value, string parameter)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains('|') || value.Contains('\r') || value.Contains('\n'))
                throw new ArgumentException("A registry identity must have a nonempty name without fingerprint delimiters.", parameter);
            return value;
        }
    }
}
