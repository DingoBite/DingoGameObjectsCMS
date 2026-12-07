using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.StateSchema;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using Unity.Entities;
using Object = UnityEngine.Object;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeStatePolicyOverride
    {
        public RuntimeStateComponentAttribute Component { get; }
        public IReadOnlyDictionary<string, RuntimeStateFieldAttribute> Fields { get; }

        public RuntimeStatePolicyOverride(RuntimeStateComponentAttribute component, IReadOnlyDictionary<string, RuntimeStateFieldAttribute> fields)
        {
            Component = component;
            Fields = fields;
        }
    }

    public class RuntimeStatePolicyRow
    {
        public readonly Type Component;
        public readonly int WireId;
        public readonly RuntimeReplicationPolicy Delivery;
        public readonly string Observation;
        public readonly RuntimeStateComponentAttribute Schema;
        public readonly FieldInfo Field;
        public readonly RuntimeStateFieldAttribute Policy;
        public readonly string Exclusion;

        public RuntimeStatePolicyRow(Type component, int wireId, RuntimeReplicationPolicy delivery, string observation, RuntimeStateComponentAttribute schema, FieldInfo field, RuntimeStateFieldAttribute policy, string exclusion)
        {
            Component = component;
            WireId = wireId;
            Delivery = delivery;
            Observation = observation;
            Schema = schema;
            Field = field;
            Policy = policy;
            Exclusion = exclusion;
        }
    }

    public static class RuntimeStatePolicyCoverage
    {
        private const string STABLE_KEY = "^[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)*$";

        public static IReadOnlyList<RuntimeStatePolicyRow> Collect(IEnumerable<Type> required, Manifest manifest, IReadOnlyList<RuntimeReplicationPolicyEntry> replication, IReadOnlyDictionary<Type, string> observation, IReadOnlyDictionary<Type, string> exclusions, IReadOnlyDictionary<Type, RuntimeStatePolicyOverride> imported)
        {
            var ids = manifest.Types.ToDictionary(entry => entry.RuntimeType, entry => entry.Id);
            var delivery = replication.ToDictionary(entry => entry.ComponentType, entry => entry.Policy);
            var schemas = new Dictionary<string, Type>(StringComparer.Ordinal);
            var fieldsByKey = new Dictionary<string, RuntimeStatePolicyRow>(StringComparer.Ordinal);
            var rows = new List<RuntimeStatePolicyRow>();
            foreach (var component in required.Distinct().OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                if (!typeof(GameRuntimeComponent).IsAssignableFrom(component) || component.IsAbstract || !ids.TryGetValue(component, out var wireId) || manifest.ReservedIds?.Contains(wireId) == true || !delivery.TryGetValue(component, out var policy))
                    throw Diagnose("DCS0401", component, null, "Required component has no active manifest identity and replication policy.");

                observation.TryGetValue(component, out var observedBy);
                exclusions.TryGetValue(component, out var exclusion);
                imported.TryGetValue(component, out var external);
                var declared = component.GetCustomAttribute<RuntimeStateComponentAttribute>(inherit: false);
                var schema = declared ?? external?.Component;
                var fields = GetFields(component, external?.Fields);
                if (exclusion != null)
                {
                    if (string.IsNullOrWhiteSpace(exclusion) || schema != null)
                        throw Diagnose("DCS0402", component, null, "An exclusion needs a reason and cannot coexist with a component policy.");
                    foreach (var field in fields.Count == 0 ? new FieldInfo[] { null } : fields)
                    {
                        rows.Add(new RuntimeStatePolicyRow(component, wireId, policy, observedBy, null, field, null, exclusion));
                    }

                    continue;
                }

                if (schema == null)
                    throw Diagnose("DCS0403", component, null, "Required component has no state policy or scoped exclusion.");
                if (declared != null && external != null || schema.WriteOwner == null || !RuntimeCheckpointRole.FitsWire(schema.Address))
                    throw Diagnose("DCS0404", component, null, "Declare one write owner and one valid stable address.");
                if (!IsStableKey(schema.SchemaKey) || !schemas.TryAdd(schema.SchemaKey, component))
                    throw Diagnose("DCS0405", component, null, $"Invalid or duplicate schema key '{schema.SchemaKey}'.");

                if (fields.Count == 0)
                    rows.Add(new RuntimeStatePolicyRow(component, wireId, policy, observedBy, schema, null, null, null));
                foreach (var field in fields)
                {
                    var fieldPolicy = field.GetCustomAttribute<RuntimeStateFieldAttribute>(inherit: false);
                    if (external != null && external.Fields.TryGetValue(field.Name, out var supplied))
                    {
                        if (fieldPolicy != null)
                            throw Diagnose("DCS0404", component, field, "Field policy is declared twice.");
                        fieldPolicy = supplied;
                    }

                    ValidateField(component, schema, field, fieldPolicy);
                    var row = new RuntimeStatePolicyRow(component, wireId, policy, observedBy, schema, field, fieldPolicy, null);
                    if (!fieldsByKey.TryAdd($"{schema.SchemaKey}/{fieldPolicy.Key}", row))
                        throw Diagnose("DCS0405", component, field, $"Duplicate field key '{fieldPolicy.Key}'.");
                    rows.Add(row);
                }
            }

            var validating = new HashSet<string>(StringComparer.Ordinal);
            var validated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in fieldsByKey.Keys)
            {
                ValidateDependencies(key, fieldsByKey, validating, validated);
            }

            return rows.AsReadOnly();
        }

        private static IReadOnlyList<FieldInfo> GetFields(Type component, IReadOnlyDictionary<string, RuntimeStateFieldAttribute> overrides)
        {
            var fields = new HashSet<FieldInfo>(RuntimePatchSerializableFieldDiscovery.Collect(component));
            for (var current = component; current != null && current != typeof(GameRuntimeComponent); current = current.BaseType)
            {
                foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.IsPublic || field.IsDefined(typeof(RuntimeStateFieldAttribute), inherit: false) || overrides?.ContainsKey(field.Name) == true)
                        fields.Add(field);
                }
            }

            if (overrides != null && overrides.Keys.Any(name => !fields.Any(field => field.Name == name)))
                throw Diagnose("DCS0406", component, null, "Imported field policy refers to a field absent from the component.");

            return fields.OrderBy(field => field.Name, StringComparer.Ordinal).ThenBy(field => field.DeclaringType?.FullName, StringComparer.Ordinal).ToArray();
        }

        private static void ValidateField(Type component, RuntimeStateComponentAttribute schema, FieldInfo field, RuntimeStateFieldAttribute policy)
        {
            if (policy == null || !IsStableKey(policy.Key))
                throw Diagnose("DCS0406", component, field, "Authoritative field needs a stable field policy key.");
            if (!Enum.IsDefined(typeof(RuntimeStateStorage), policy.Storage) || !Enum.IsDefined(typeof(RuntimeStateInitialization), policy.Initialization))
                throw Diagnose("DCS0407", component, field, "Select exactly one storage policy and a valid initializer.");
            if (policy.Storage == RuntimeStateStorage.Lifetime && string.IsNullOrWhiteSpace(policy.Reason))
                throw Diagnose("DCS0407", component, field, "Lifetime field needs the reason its previous value is discarded.");
            if (policy.Storage == RuntimeStateStorage.Derived && (policy.Dependencies?.Length is not > 0 || string.IsNullOrWhiteSpace(policy.RestoreHandler)))
                throw Diagnose("DCS0408", component, field, "Derived field needs its dependencies and a restore handler from its owner.");
            if (!string.IsNullOrWhiteSpace(policy.RestoreHandler))
            {
                var handlers = schema.WriteOwner.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                if (handlers.Count(method => method.Name == policy.RestoreHandler) != 1)
                    throw Diagnose("DCS0408", component, field, $"Restore handler '{policy.RestoreHandler}' is missing or ambiguous on '{schema.WriteOwner.FullName}'.");
            }

            if (policy.Storage == RuntimeStateStorage.Fact && ContainsProcessReference(field.FieldType) && string.IsNullOrWhiteSpace(policy.RestoreHandler))
                throw Diagnose("DCS0409", component, field, "Process references need a portable conversion owned by the schema.");

            var needsReference = policy.Storage == RuntimeStateStorage.Fact && ContainsRuntimeReference(field.FieldType);
            var specifiesReference = policy.ReferenceTarget != null || policy.ReferenceScope != RuntimeStateReferenceScope.None || policy.AllowEmptyReference;
            if (needsReference)
            {
                if (policy.ReferenceTarget == null || policy.ReferenceTarget.IsAbstract || !typeof(GameRuntimeComponent).IsAssignableFrom(policy.ReferenceTarget) || policy.ReferenceScope is not (RuntimeStateReferenceScope.SameStore or RuntimeStateReferenceScope.SameOwner))
                    throw Diagnose("DCS0409", component, field, "Persisted RuntimeInstance needs a typed target and a portable scope.");
            }
            else if (specifiesReference)
            {
                throw Diagnose("DCS0409", component, field, "Reference options need a persisted RuntimeInstance field or collection.");
            }
        }

        private static void ValidateDependencies(string key, IReadOnlyDictionary<string, RuntimeStatePolicyRow> rows, HashSet<string> validating, HashSet<string> validated)
        {
            if (validated.Contains(key))
                return;
            var row = rows[key];
            if (!validating.Add(key))
                throw Diagnose("DCS0410", row.Component, row.Field, $"Circular dependency '{key}'.");

            foreach (var dependency in row.Policy.Dependencies ?? Array.Empty<string>())
            {
                var target = dependency?.Contains("/") == true ? dependency : $"{row.Schema.SchemaKey}/{dependency}";
                if (!rows.ContainsKey(target))
                    throw Diagnose("DCS0410", row.Component, row.Field, $"Unknown dependency '{dependency}'.");
                ValidateDependencies(target, rows, validating, validated);
            }

            validating.Remove(key);
            validated.Add(key);
        }

        private static bool ContainsRuntimeReference(Type type) => type == typeof(RuntimeInstance)
            || (type.IsArray && ContainsRuntimeReference(type.GetElementType()))
            || (type.IsGenericType && type.GetGenericArguments().Any(ContainsRuntimeReference));

        private static bool ContainsProcessReference(Type type) => type == typeof(Entity)
            || typeof(GameRuntimeObject).IsAssignableFrom(type) || typeof(Object).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type)
            || (type.IsArray && ContainsProcessReference(type.GetElementType()))
            || (type.IsGenericType && type.GetGenericArguments().Any(ContainsProcessReference));

        private static bool IsStableKey(string value) => value != null && Regex.IsMatch(value, STABLE_KEY, RegexOptions.CultureInvariant);

        private static InvalidOperationException Diagnose(string code, Type component, FieldInfo field, string reason) =>
            new($"{code} {component.FullName}{(field == null ? string.Empty : "." + field.Name)}. {reason}");
    }
}
