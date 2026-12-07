using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Observation;
using Newtonsoft.Json;
using UnityEditor.Compilation;

namespace DingoGameObjectsCMS.Editor
{
    public class RuntimeStoreObservationAssemblyProfile
    {
        public readonly string AssemblyName;
        public readonly string OutputDirectory;
        public readonly bool Enabled;

        public RuntimeStoreObservationAssemblyProfile(string assemblyName, string outputDirectory, bool enabled = true)
        {
            if (string.IsNullOrWhiteSpace(assemblyName))
                throw new ArgumentException("A player assembly name is required.", nameof(assemblyName));
            if (string.IsNullOrWhiteSpace(outputDirectory))
                throw new ArgumentException("An owned output directory is required.", nameof(outputDirectory));

            var fullPath = Path.GetFullPath(outputDirectory);
            if (fullPath == Path.GetPathRoot(fullPath))
                throw new ArgumentException("The owned output directory cannot be a filesystem root.", nameof(outputDirectory));

            AssemblyName = assemblyName;
            OutputDirectory = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Enabled = enabled;
        }
    }

    public class RuntimeStoreObservationGenerationReport
    {
        public readonly IReadOnlyList<string> Outputs;
        public readonly IReadOnlyList<string> Missing;
        public readonly IReadOnlyList<string> Stale;
        public readonly IReadOnlyList<string> Extra;

        public bool IsCurrent => Missing.Count == 0 && Stale.Count == 0 && Extra.Count == 0;

        public RuntimeStoreObservationGenerationReport(IReadOnlyList<string> outputs, IReadOnlyList<string> missing, IReadOnlyList<string> stale, IReadOnlyList<string> extra)
        {
            Outputs = outputs;
            Missing = missing;
            Stale = stale;
            Extra = extra;
        }
    }

    public static class RuntimeStoreObservationGenerator
    {
        public const string OUTPUT_SUFFIX = ".StoreObservation.Generated.cs";

        private static readonly Encoding OutputEncoding = new UTF8Encoding(false);

        public static RuntimeStoreObservationGenerationReport Check(params RuntimeStoreObservationAssemblyProfile[] profiles)
        {
            return Compare(profiles, CreateOutputs(profiles));
        }

        public static RuntimeStoreObservationGenerationReport Regenerate(params RuntimeStoreObservationAssemblyProfile[] profiles)
        {
            var outputs = CreateOutputs(profiles);
            var changes = Compare(profiles, outputs);

            foreach (var path in changes.Missing.Concat(changes.Stale))
            {
                ReplaceOutput(path, outputs[path]);
            }
            foreach (var path in changes.Extra)
            {
                File.Delete(path);
                File.Delete(path + ".meta");
            }

            return changes;
        }

        private static SortedDictionary<string, byte[]> CreateOutputs(RuntimeStoreObservationAssemblyProfile[] profiles)
        {
            if (profiles == null || profiles.Length == 0)
                throw new ArgumentException("At least one observation assembly profile is required.", nameof(profiles));

            var playerAssemblies = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies).Select(assembly => assembly.name), StringComparer.Ordinal);
            var assemblyNames = new HashSet<string>(StringComparer.Ordinal);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var outputs = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles)
            {
                if (profile == null || !assemblyNames.Add(profile.AssemblyName) || !directories.Add(profile.OutputDirectory))
                    throw new InvalidOperationException("Observation assembly profiles must have distinct assembly names and output directories.");
                if (!profile.Enabled)
                    continue;
                if (!playerAssemblies.Contains(profile.AssemblyName))
                    throw new InvalidOperationException($"Required observation assembly '{profile.AssemblyName}' is missing from the player assemblies.");

                var assembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(candidate => candidate.GetName().Name == profile.AssemblyName);
                if (assembly == null)
                    throw new InvalidOperationException($"Required observation assembly '{profile.AssemblyName}' is not loaded in the Editor.");

                foreach (var type in RuntimeGenerationTypeDiscovery.GetTypes(assembly))
                {
                    var roles = type.GetCustomAttributes<RuntimeStoreObservationAttribute>(false).ToArray();
                    if (roles.Length == 0)
                        continue;

                    var source = GenerateSource(type, roles);
                    outputs.Add(Path.Combine(profile.OutputDirectory, type.FullName + OUTPUT_SUFFIX), OutputEncoding.GetBytes(source));
                }
            }
            return outputs;
        }

        private static string GenerateSource(Type type, RuntimeStoreObservationAttribute[] roles)
        {
            var sourceType = type.FullName;
            if (!type.IsClass || !type.IsPublic || type.IsNested || type.IsGenericType || string.IsNullOrWhiteSpace(type.Namespace))
                throw new InvalidOperationException($"Observation source '{sourceType}' must be a public, top-level non-generic partial class in a namespace.");

            var typeNamespace = RuntimeGeneratedCodeNames.RequireNamespace(type.Namespace, nameof(type));
            var typeName = RuntimeGeneratedCodeNames.RequireIdentifier(type.Name, nameof(type));
            var roleNames = new HashSet<string>(StringComparer.Ordinal);
            var source = new StringBuilder();
            source.Append("// <auto-generated />\n").Append($"// Source: {sourceType}\n").Append("using DingoGameObjectsCMS.RuntimeObjects.Observation;\n\n")
                .Append($"namespace {typeNamespace}\n").Append("{\n").Append($"    public partial class {typeName}\n").Append("    {\n")
                .Append("        static partial void BuildObservationPlan(ref RuntimeStoreObservationPlan plan)\n")
                .Append("        {\n").Append("            plan = new RuntimeStoreObservationPlan(\n");

            var separator = string.Empty;
            foreach (var role in roles.OrderBy(value => value.Role, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(role.Role) || !roleNames.Add(role.Role))
                    throw new InvalidOperationException($"Observation source '{sourceType}' declares a blank or repeated role '{role.Role}'.");

                var components = role.Components?.ToArray();
                if (components == null || components.Length == 0 || components.Distinct().Count() != components.Length)
                    throw new InvalidOperationException($"Observation source '{sourceType}', role '{role.Role}' must list distinct component types.");

                foreach (var component in components)
                {
                    if (component == null || !component.IsVisible || component.IsAbstract || component.IsGenericType || !typeof(GameRuntimeComponent).IsAssignableFrom(component))
                        throw new InvalidOperationException($"Observation source '{sourceType}', role '{role.Role}' requires a concrete public runtime component, found '{component}'.");
                    RuntimeGeneratedCodeNames.RequireNamespace(component.FullName.Replace('+', '.'), nameof(component));
                }

                source.Append(separator).Append($"                new RuntimeStoreObservationRole({JsonConvert.ToString(role.Role)}");
                foreach (var component in components.OrderBy(value => value.FullName, StringComparer.Ordinal))
                {
                    source.Append($", typeof(global::{component.FullName.Replace('+', '.')})");
                }
                source.Append(')');
                separator = ",\n";
            }

            return source.Append(");\n").Append("        }\n").Append("    }\n").Append("}\n").ToString();
        }

        private static RuntimeStoreObservationGenerationReport Compare(RuntimeStoreObservationAssemblyProfile[] profiles, SortedDictionary<string, byte[]> outputs)
        {
            var missing = new List<string>();
            var stale = new List<string>();
            var extra = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var output in outputs)
            {
                if (!File.Exists(output.Key))
                    missing.Add(output.Key);
                else if (!File.ReadAllBytes(output.Key).SequenceEqual(output.Value))
                    stale.Add(output.Key);
            }
            foreach (var profile in profiles)
            {
                if (!Directory.Exists(profile.OutputDirectory))
                    continue;

                foreach (var path in Directory.EnumerateFiles(profile.OutputDirectory, "*" + OUTPUT_SUFFIX))
                {
                    if (!outputs.ContainsKey(path))
                        extra.Add(path);
                }
            }
            return new RuntimeStoreObservationGenerationReport(outputs.Keys.ToArray(), missing.AsReadOnly(), stale.AsReadOnly(), extra.ToArray());
        }

        private static void ReplaceOutput(string path, byte[] content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, content);
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
