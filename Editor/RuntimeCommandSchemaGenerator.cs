using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeCommandSchemaDeclaration
    {
        public readonly uint TypeId;
        public readonly Type ComponentType;
        public readonly int Version;
        public readonly RuntimeInputConsumptionDeclaration Consumption;

        public RuntimeCommandSchemaDeclaration(uint typeId, Type componentType, int version = 1) : this(typeId, componentType, version, null) { }

        public RuntimeCommandSchemaDeclaration(uint typeId, Type componentType, int version, RuntimeInputConsumptionDeclaration consumption) : this(componentType, version, consumption)
        {
            if (typeId == 0)
                throw new ArgumentOutOfRangeException(nameof(typeId));
            TypeId = typeId;
        }

        public RuntimeCommandSchemaDeclaration(Type componentType, int version = 1) : this(componentType, version, null) { }

        public RuntimeCommandSchemaDeclaration(Type componentType, int version, RuntimeInputConsumptionDeclaration consumption)
        {
            if (version <= 0)
                throw new ArgumentOutOfRangeException(nameof(version));
            ComponentType = componentType ?? throw new ArgumentNullException(nameof(componentType));
            if (!componentType.IsClass || componentType.IsAbstract || !componentType.IsVisible || componentType.ContainsGenericParameters || !typeof(GameRuntimeComponent).IsAssignableFrom(componentType) || !typeof(ICommandLogic).IsAssignableFrom(componentType) || componentType.GetConstructor(Type.EmptyTypes) == null)
                throw new ArgumentException("A command schema requires a visible concrete ICommandLogic component with a public parameterless constructor.", nameof(componentType));
            if (consumption != null && consumption.ComponentType != componentType)
                throw new ArgumentException("Input consumption must belong to the exact declared command component.", nameof(consumption));
            Version = version;
            Consumption = consumption;
        }

        public static RuntimeCommandSchemaDeclaration For<T>(RuntimeInputConsumptionDeclaration<T> consumption, int version = 1) where T : GameRuntimeComponent, ICommandLogic => new(typeof(T), version, consumption?.Freeze() ?? throw new ArgumentNullException(nameof(consumption)));
    }

    public class RuntimeCommandSchemaGenerationProfile
    {
        public readonly string GeneratedCodePath;
        public readonly string GeneratedNamespace;
        public readonly string RegistryClassName;
        public readonly IReadOnlyList<RuntimeCommandSchemaDeclaration> Commands;
        public readonly Func<RuntimeCommandSchemaRegistry> PreviousRegistryFactory;

        public RuntimeCommandSchemaGenerationProfile(string generatedCodePath, string generatedNamespace, string registryClassName, Func<RuntimeCommandSchemaRegistry> previousRegistryFactory, params RuntimeCommandSchemaDeclaration[] commands) : this(generatedCodePath, generatedNamespace, registryClassName, commands)
        {
            PreviousRegistryFactory = previousRegistryFactory ?? throw new ArgumentNullException(nameof(previousRegistryFactory));
        }

        public RuntimeCommandSchemaGenerationProfile(string generatedCodePath, string generatedNamespace, string registryClassName, params RuntimeCommandSchemaDeclaration[] commands)
        {
            if (string.IsNullOrWhiteSpace(generatedCodePath))
                throw new ArgumentException("A command schema output path is required.", nameof(generatedCodePath));
            if (commands == null)
                throw new ArgumentNullException(nameof(commands));
            GeneratedCodePath = Path.GetFullPath(generatedCodePath);
            GeneratedNamespace = RuntimeGeneratedCodeNames.RequireNamespace(generatedNamespace, nameof(generatedNamespace));
            RegistryClassName = RuntimeGeneratedCodeNames.RequireIdentifier(registryClassName, nameof(registryClassName));
            Commands = Array.AsReadOnly((RuntimeCommandSchemaDeclaration[])commands.Clone());
        }
    }

    public static class RuntimeCommandSchemaGenerator
    {
        public static bool GenerateAndWrite(params RuntimeCommandSchemaGenerationProfile[] profiles)
        {
            var sources = GenerateAll(profiles);
            var changed = false;
            for (var i = 0; i < profiles.Length; i++)
            {
                changed |= RuntimePatchSchemaGenerationCore.WriteIfChanged(profiles[i].GeneratedCodePath, sources[i]);
            }
            return changed;
        }

        public static bool AreOutputsCurrent(params RuntimeCommandSchemaGenerationProfile[] profiles)
        {
            var sources = GenerateAll(profiles);
            for (var i = 0; i < profiles.Length; i++)
            {
                if (!File.Exists(profiles[i].GeneratedCodePath) || !string.Equals(File.ReadAllText(profiles[i].GeneratedCodePath), sources[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        public static string Generate(RuntimeCommandSchemaGenerationProfile profile)
        {
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            var commands = ResolveCommands(profile, out var reservedIds).OrderBy(value => value.TypeId).ToArray();
            var ids = new HashSet<uint>();
            var types = new HashSet<Type>();
            var descriptors = new List<RuntimePatchGeneratedComponentDescriptor>(commands.Length);
            var schemas = new List<RuntimeCommandSchemaDescriptor>(commands.Length);
            var consumptions = new List<RuntimeInputConsumptionSchema>();
            for (var i = 0; i < commands.Length; i++)
            {
                var command = commands[i] ?? throw new InvalidOperationException("A command schema profile contains a null declaration.");
                if (!ids.Add(command.TypeId))
                    throw new InvalidOperationException($"Command schema id '{command.TypeId}' is duplicated.");
                if (!types.Add(command.ComponentType))
                    throw new InvalidOperationException($"Command component '{command.ComponentType.FullName}' is duplicated.");
                // Layout discovery does not place commands in the Store component ledger.
                var descriptor = RuntimePatchSchemaDiscovery.DescribeComponent(command.ComponentType, 0, allowReadonlyValueFields: true);
                var layout = RuntimePatchSchemaReconciler.Reconcile(new[] { descriptor.Schema }, "command-component-layout", 1, allowReadonlyValueFields: true);
                descriptors.Add(descriptor);
                schemas.Add(new RuntimeCommandSchemaDescriptor(command.TypeId, command.Version, layout.SchemaHash, MaximumCanonicalBytes(descriptor)));
                if (command.Consumption != null)
                    consumptions.Add(command.Consumption.Resolve(descriptor, command.TypeId, command.Version, layout.SchemaHash));
            }
            var catalogHash = RuntimeCommandSchemaCatalog.CalculateHash(schemas);
            var builder = new RuntimePatchSourceBuilder();
            builder.Line("// <auto-generated />");
            builder.Line("// Generated by RuntimeCommandSchemaGenerator from a command schema profile.");
            builder.Line("using System;");
            builder.Line("using System.Collections.Generic;");
            builder.Line("using System.Reflection;");
            builder.Line("using DingoGameObjectsCMS.RuntimeObjects.Commands;");
            builder.Line("using DingoGameObjectsCMS.RuntimeObjects.Overrides;");
            builder.Line();
            builder.Open($"namespace {profile.GeneratedNamespace}");
            builder.Open($"public static class {profile.RegistryClassName}");
            builder.Line($"public const string CATALOG_HASH = \"{catalogHash}\";");
            if (consumptions.Count > 0)
                builder.Line($"public const string CONSUMPTION_CATALOG_HASH = \"{RuntimeInputConsumptionCatalog.CalculateHash(consumptions)}\";");
            for (var i = 0; i < schemas.Count; i++)
            {
                builder.Line($"public const int COMMAND_{schemas[i].TypeId}_VERSION = {schemas[i].Version};");
                builder.Line($"public const string COMMAND_{schemas[i].TypeId}_LAYOUT_HASH = \"{schemas[i].LayoutHash}\";");
            }
            builder.Line();
            builder.Open("public static RuntimeCommandSchemaRegistry CreateRegistry()");
            builder.Line("var registry = new RuntimeCommandSchemaRegistry();");
            foreach (var id in reservedIds.OrderBy(value => value))
            {
                builder.Line($"registry.Reserve({id}u);");
            }
            for (var i = 0; i < schemas.Count; i++)
            {
                var schema = schemas[i];
                builder.Line($"registry.Register(new {profile.RegistryClassName}_CommandCodec_{schema.TypeId}(), COMMAND_{schema.TypeId}_VERSION, COMMAND_{schema.TypeId}_LAYOUT_HASH, {schema.MaximumCanonicalBytes});");
            }
            foreach (var consumption in consumptions)
            {
                var shared = EmitFields(consumption.SharedFields);
                var units = string.Join(", ", consumption.Units.Select(unit => $"new RuntimeInputUnitSchema({unit.UnitId}u, RuntimeInputConsumptionKind.{unit.Kind}, {EmitFields(unit.Fields)})"));
                builder.Line($"registry.RegisterConsumption(new RuntimeInputConsumptionSchema({consumption.TypeId}u, COMMAND_{consumption.TypeId}_VERSION, COMMAND_{consumption.TypeId}_LAYOUT_HASH, {shared}, {units}));");
            }
            builder.Line("if (!string.Equals(registry.Seal(), CATALOG_HASH, StringComparison.Ordinal))");
            builder.Line("    throw new InvalidOperationException(\"Generated command catalog does not match its registered schemas.\");");
            if (consumptions.Count > 0)
            {
                builder.Line("if (!string.Equals(registry.ConsumptionCatalogHash, CONSUMPTION_CATALOG_HASH, StringComparison.Ordinal))");
                builder.Line("    throw new InvalidOperationException(\"Generated input consumption catalog does not match its registered schemas.\");");
            }
            builder.Line("return registry;");
            builder.Close();
            builder.Close();
            var emission = new RuntimePatchCodeEmissionProfile(profile.GeneratedNamespace, profile.RegistryClassName);
            for (var i = 0; i < commands.Length; i++)
            {
                builder.Line();
                RuntimePatchCodeEmitter.EmitComponentCodec(builder, descriptors[i], emission, profile.RegistryClassName + "_CommandCodec_" + commands[i].TypeId, commands[i].TypeId);
            }
            builder.Close();
            return builder.ToString();
        }

        private static RuntimeCommandSchemaDeclaration[] ResolveCommands(RuntimeCommandSchemaGenerationProfile profile, out HashSet<uint> reservedIds)
        {
            reservedIds = new HashSet<uint>();
            var commands = profile.Commands.ToArray();
            if (commands.Any(value => value == null))
                throw new InvalidOperationException("A command schema profile contains a null declaration.");
            if (profile.PreviousRegistryFactory == null)
            {
                if (commands.Any(value => value.TypeId == 0))
                    throw new InvalidOperationException("Automatic command identities require a compiled previous-registry factory.");
                return commands;
            }
            if (commands.Any(value => value.TypeId != 0))
                throw new InvalidOperationException("An automatic command profile declares types and versions, without numeric identities.");
            if (commands.Select(value => value.ComponentType).Distinct().Count() != commands.Length)
                throw new InvalidOperationException("A command schema profile contains a duplicate component type.");
            var previous = profile.PreviousRegistryFactory();
            if (previous?.IsSealed != true)
                throw new InvalidOperationException("A command identity ledger requires a sealed compiled registry.");
            var active = new HashSet<Type>(commands.Select(value => value.ComponentType));
            var previousIds = previous.Entries.ToDictionary(value => value.ComponentType, value => value.Descriptor.TypeId);
            reservedIds = new HashSet<uint>(previous.ReservedTypeIds);
            var used = new HashSet<uint>(reservedIds);
            foreach (var entry in previous.Entries)
            {
                used.Add(entry.Descriptor.TypeId);
                if (!active.Contains(entry.ComponentType))
                    reservedIds.Add(entry.Descriptor.TypeId);
            }
            var next = used.Count == 0 ? 0UL : used.Max();
            var resolved = new List<RuntimeCommandSchemaDeclaration>(commands.Length);
            foreach (var command in commands.OrderBy(value => value.ComponentType.AssemblyQualifiedName, StringComparer.Ordinal))
            {
                if (!previousIds.TryGetValue(command.ComponentType, out var id))
                {
                    if (next >= uint.MaxValue)
                        throw new InvalidOperationException("The generated command identity ledger is exhausted.");
                    id = (uint)++next;
                    used.Add(id);
                }
                resolved.Add(new RuntimeCommandSchemaDeclaration(id, command.ComponentType, command.Version, command.Consumption));
            }
            return resolved.ToArray();
        }

        private static string EmitFields(IReadOnlyList<RuntimeInputFieldPath> fields) => fields.Count == 0 ? "Array.Empty<RuntimeInputFieldPath>()" : "new RuntimeInputFieldPath[] { " + string.Join(", ", fields.Select(field => "new RuntimeInputFieldPath(" + string.Join(", ", field.Segments.Select(segment => segment + "u")) + ")")) + " }";

        private static int MaximumCanonicalBytes(RuntimePatchGeneratedComponentDescriptor descriptor)
        {
            var size = 0L;
            foreach (var field in descriptor.Fields)
            {
                var fieldSize = MaximumCanonicalBytes(field.ValueType);
                if (fieldSize < 0)
                    return -1;
                size += fieldSize;
            }
            return (int)Math.Min(int.MaxValue, size);
        }

        private static int MaximumCanonicalBytes(RuntimePatchGeneratedTypeDescriptor descriptor)
        {
            switch (descriptor.Kind)
            {
                case RuntimePatchGeneratedValueKind.Boolean:
                case RuntimePatchGeneratedValueKind.Byte:
                case RuntimePatchGeneratedValueKind.SByte:
                    return 1;
                case RuntimePatchGeneratedValueKind.Int16:
                case RuntimePatchGeneratedValueKind.UInt16:
                case RuntimePatchGeneratedValueKind.Int32:
                case RuntimePatchGeneratedValueKind.UInt32:
                case RuntimePatchGeneratedValueKind.Single:
                    return 4;
                case RuntimePatchGeneratedValueKind.Int64:
                case RuntimePatchGeneratedValueKind.UInt64:
                case RuntimePatchGeneratedValueKind.Double:
                case RuntimePatchGeneratedValueKind.Int2:
                case RuntimePatchGeneratedValueKind.Float2:
                case RuntimePatchGeneratedValueKind.Vector2Int:
                    return 8;
                case RuntimePatchGeneratedValueKind.Hash128:
                    return 36;
                case RuntimePatchGeneratedValueKind.Enum:
                    return MaximumCanonicalBytes(RuntimePatchSchemaDiscovery.DescribeValueType(descriptor.EnumUnderlyingType));
                case RuntimePatchGeneratedValueKind.Struct:
                    var size = 0L;
                    foreach (var member in descriptor.Members)
                    {
                        var memberSize = MaximumCanonicalBytes(member.ValueType);
                        if (memberSize < 0)
                            return -1;
                        size += memberSize;
                    }
                    return (int)Math.Min(int.MaxValue, size);
                default:
                    return -1;
            }
        }

        private static string[] GenerateAll(RuntimeCommandSchemaGenerationProfile[] profiles)
        {
            if (profiles == null || profiles.Length == 0)
                throw new ArgumentException("Explicit command schema profiles are required.", nameof(profiles));
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var registries = new HashSet<string>(StringComparer.Ordinal);
            var outputs = new string[profiles.Length];
            for (var i = 0; i < profiles.Length; i++)
            {
                var profile = profiles[i] ?? throw new ArgumentException("A command schema profile is null.", nameof(profiles));
                if (!paths.Add(profile.GeneratedCodePath) || !registries.Add(profile.GeneratedNamespace + "." + profile.RegistryClassName))
                    throw new InvalidOperationException("Command schema profiles contain duplicate output paths or generated registries.");
                outputs[i] = Generate(profile);
            }
            return outputs;
        }
    }
}
