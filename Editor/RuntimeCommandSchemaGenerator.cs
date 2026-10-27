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

        public RuntimeCommandSchemaDeclaration(uint typeId, Type componentType, int version = 1)
        {
            if (typeId == 0)
                throw new ArgumentOutOfRangeException(nameof(typeId));
            if (version <= 0)
                throw new ArgumentOutOfRangeException(nameof(version));
            ComponentType = componentType ?? throw new ArgumentNullException(nameof(componentType));
            if (!componentType.IsClass || componentType.IsAbstract || !componentType.IsVisible || componentType.ContainsGenericParameters || !typeof(GameRuntimeComponent).IsAssignableFrom(componentType) || !typeof(ICommandLogic).IsAssignableFrom(componentType) || componentType.GetConstructor(Type.EmptyTypes) == null)
                throw new ArgumentException("A command schema requires a visible concrete ICommandLogic component with a public parameterless constructor.", nameof(componentType));
            TypeId = typeId;
            Version = version;
        }
    }

    public class RuntimeCommandSchemaGenerationProfile
    {
        public readonly string GeneratedCodePath;
        public readonly string GeneratedNamespace;
        public readonly string RegistryClassName;
        public readonly IReadOnlyList<RuntimeCommandSchemaDeclaration> Commands;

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
            var commands = profile.Commands.OrderBy(value => value?.TypeId ?? 0).ToArray();
            var ids = new HashSet<uint>();
            var types = new HashSet<Type>();
            var descriptors = new List<RuntimePatchGeneratedComponentDescriptor>(commands.Length);
            var schemas = new List<RuntimeCommandSchemaDescriptor>(commands.Length);
            for (var i = 0; i < commands.Length; i++)
            {
                var command = commands[i] ?? throw new InvalidOperationException("A command schema profile contains a null declaration.");
                if (!ids.Add(command.TypeId))
                    throw new InvalidOperationException($"Command schema id '{command.TypeId}' is duplicated.");
                if (!types.Add(command.ComponentType))
                    throw new InvalidOperationException($"Command component '{command.ComponentType.FullName}' is duplicated.");
                // Layout discovery does not place commands in the Store component ledger.
                var descriptor = RuntimePatchSchemaDiscovery.DescribeComponent(command.ComponentType, 0);
                var layout = RuntimePatchSchemaReconciler.Reconcile(new[] { descriptor.Schema }, "command-component-layout", 1);
                descriptors.Add(descriptor);
                schemas.Add(new RuntimeCommandSchemaDescriptor(command.TypeId, command.Version, layout.SchemaHash));
            }
            var catalogHash = RuntimeCommandSchemaCatalog.CalculateHash(schemas);
            var builder = new RuntimePatchSourceBuilder();
            builder.Line("// <auto-generated />");
            builder.Line("// Generated by RuntimeCommandSchemaGenerator from an explicit command profile.");
            builder.Line("using System;");
            builder.Line("using System.Collections.Generic;");
            builder.Line("using System.Reflection;");
            builder.Line("using DingoGameObjectsCMS.RuntimeObjects.Commands;");
            builder.Line("using DingoGameObjectsCMS.RuntimeObjects.Overrides;");
            builder.Line();
            builder.Open($"namespace {profile.GeneratedNamespace}");
            builder.Open($"public static class {profile.RegistryClassName}");
            builder.Line($"public const string CATALOG_HASH = \"{catalogHash}\";");
            for (var i = 0; i < schemas.Count; i++)
            {
                builder.Line($"public const int COMMAND_{schemas[i].TypeId}_VERSION = {schemas[i].Version};");
                builder.Line($"public const string COMMAND_{schemas[i].TypeId}_LAYOUT_HASH = \"{schemas[i].LayoutHash}\";");
            }
            builder.Line();
            builder.Open("public static RuntimeCommandSchemaRegistry CreateRegistry()");
            builder.Line("var registry = new RuntimeCommandSchemaRegistry();");
            for (var i = 0; i < schemas.Count; i++)
            {
                var schema = schemas[i];
                builder.Line($"registry.Register(new {profile.RegistryClassName}_CommandCodec_{schema.TypeId}(), COMMAND_{schema.TypeId}_VERSION, COMMAND_{schema.TypeId}_LAYOUT_HASH);");
            }
            builder.Line("if (!string.Equals(registry.Seal(), CATALOG_HASH, StringComparison.Ordinal))");
            builder.Line("    throw new InvalidOperationException(\"Generated command catalog does not match its registered schemas.\");");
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
