using System;
using System.CodeDom;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Serialization;
using Microsoft.CSharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Editor
{
    public static class ContentTypeNamesGenerator
    {
        private const string LEDGER_HEADER = "// Content type CLR ledger v1, SHA-256: ";
        private const string LEDGER_ROW = "// CLR identity: ";
        private const string LEDGER_END = "// End content type CLR ledger";

        public static bool GenerateAndWrite(string generatedCodePath, string generatedNamespace, string generatedClassName, Func<Type, bool> isInScope, bool seedLedger = false)
        {
            var path = Path.GetFullPath(generatedCodePath);
            var previousSource = File.Exists(path) ? File.ReadAllText(path) : null;
            var source = GenerateSource(DiscoverTypes(isInScope), generatedNamespace, generatedClassName, previousSource, seedLedger);
            if (string.Equals(previousSource, source, StringComparison.Ordinal))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, source, new UTF8Encoding(false));
                if (previousSource == null)
                    File.Move(temporaryPath, path);
                else
                    File.Replace(temporaryPath, path, null);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
            return true;
        }

        public static bool AreOutputsCurrent(string generatedCodePath, string generatedNamespace, string generatedClassName, Func<Type, bool> isInScope)
        {
            var path = Path.GetFullPath(generatedCodePath);
            if (!File.Exists(path))
                return false;
            var previousSource = File.ReadAllText(path);
            var source = GenerateSource(DiscoverTypes(isInScope), generatedNamespace, generatedClassName, previousSource);
            return string.Equals(previousSource, source, StringComparison.Ordinal);
        }

        public static string GenerateSource(IEnumerable<Type> types, string generatedNamespace, string generatedClassName, string previousSource, bool seedLedger = false)
        {
            generatedNamespace = RuntimeGeneratedCodeNames.RequireNamespace(generatedNamespace, nameof(generatedNamespace));
            generatedClassName = RuntimeGeneratedCodeNames.RequireIdentifier(generatedClassName, nameof(generatedClassName));
            var ledger = ReadLedger(previousSource, seedLedger);
            var entries = types.Select(CreateEntry).OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
            if (entries.Length == 0)
                throw new InvalidOperationException("No concrete content types were found in the catalog scope.");
            ValidateEntries(entries);

            foreach (var entry in entries)
            {
                var current = (FullName: entry.Type.FullName, AssemblyName: entry.Type.Assembly.GetName().Name);
                if (ledger.TryGetValue(entry.Name, out var previous))
                    VerifyIdentity(entry, previous, current);
                else
                {
                    var missingFormerName = ledger.FirstOrDefault(row => row.Value == current && !entry.FormerNames.Contains(row.Key, StringComparer.Ordinal)).Key;
                    if (missingFormerName != null)
                        throw new InvalidOperationException($"Content type {Describe(entry.Type)} changed its stable name to '{entry.Name}'. Keep '{missingFormerName}' in [ContentTypeName] FormerNames.");
                    foreach (var formerName in entry.FormerNames)
                    {
                        if (ledger.TryGetValue(formerName, out previous))
                            VerifyIdentity(entry, previous, current);
                    }
                }
                ledger[entry.Name] = current;
            }

            return Emit(entries, generatedNamespace, generatedClassName, ledger);
        }

        private static IReadOnlyList<Type> DiscoverTypes(Func<Type, bool> isInScope)
        {
            if (isInScope == null)
                throw new ArgumentNullException(nameof(isInScope));
            var playerAssemblies = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies).Select(assembly => assembly.name), StringComparer.Ordinal);
            return TypeCache.GetTypesDerivedFrom<GameAssetScriptableObject>()
                .Concat(TypeCache.GetTypesDerivedFrom<GameAssetComponent>())
                .Concat(TypeCache.GetTypesDerivedFrom<GameAssetAuthoringConverter>())
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters && playerAssemblies.Contains(type.Assembly.GetName().Name))
                .Where(type => !type.Assembly.GetName().Name.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase))
                .Where(type => type.Namespace != null && !type.Namespace.Split('.').Any(IsExcludedNamespaceSegment))
                .Where(isInScope)
                .Distinct()
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ThenBy(type => type.Assembly.GetName().Name, StringComparer.Ordinal)
                .ToArray();
        }

        private static bool IsExcludedNamespaceSegment(string segment)
        {
            return string.Equals(segment, "Tests", StringComparison.OrdinalIgnoreCase) || string.Equals(segment, "Editor", StringComparison.OrdinalIgnoreCase) || string.Equals(segment, "Examples", StringComparison.OrdinalIgnoreCase) || string.Equals(segment, "Samples", StringComparison.OrdinalIgnoreCase);
        }

        private static ContentTypeCatalogEntry CreateEntry(Type type)
        {
            var attribute = type.GetCustomAttribute<ContentTypeNameAttribute>(inherit: false);
            if (attribute == null)
                throw new InvalidOperationException($"Content type {Describe(type)} requires [ContentTypeName].");
            return new ContentTypeCatalogEntry(attribute.Name, ContentTypeCatalog.GetKind(type), type, attribute.FormerNames);
        }

        private static void ValidateEntries(IReadOnlyList<ContentTypeCatalogEntry> entries)
        {
            try
            {
                ContentTypeCatalog.ValidateEntries(entries);
            }
            catch (InvalidOperationException exception)
            {
                var sources = entries
                    .Where(entry => exception.Message.IndexOf(entry.Type.FullName, StringComparison.Ordinal) >= 0)
                    .Select(entry => Describe(entry.Type))
                    .Distinct()
                    .ToArray();
                if (sources.Length == 0)
                    throw;
                throw new InvalidOperationException(exception.Message + "\nSources: " + string.Join(", ", sources), exception);
            }
        }

        private static string Describe(Type type)
        {
            var assemblyName = type.Assembly.GetName().Name;
            var assembly = CompilationPipeline.GetAssemblies(AssembliesType.Editor).FirstOrDefault(candidate => candidate.name == assemblyName);
            if (assembly != null)
            {
                var pattern = new Regex(@"\b(?:class|struct|record)\s+@?" + Regex.Escape(type.Name) + @"\b");
                var namespacePattern = new Regex(@"\bnamespace\s+" + Regex.Escape(type.Namespace ?? string.Empty) + @"\s*[{;]");
                var sourceFiles = assembly.sourceFiles.OrderByDescending(path => Path.GetFileNameWithoutExtension(path) == type.Name).ThenBy(path => path, StringComparer.Ordinal);
                string firstMatch = null;
                foreach (var path in sourceFiles)
                {
                    if (!File.Exists(path))
                        continue;
                    var source = File.ReadAllText(path);
                    if (!pattern.IsMatch(source))
                        continue;
                    if (namespacePattern.IsMatch(source))
                        return $"'{type.FullName}' ({path})";
                    firstMatch ??= path;
                }
                if (firstMatch != null)
                    return $"'{type.FullName}' ({firstMatch})";
            }
            return $"'{type.FullName}' (assembly '{assemblyName}')";
        }

        private static void VerifyIdentity(ContentTypeCatalogEntry entry, (string FullName, string AssemblyName) previous, (string FullName, string AssemblyName) current)
        {
            if (previous == current || entry.Type.GetCustomAttributesData().Any(attribute => attribute.AttributeType == typeof(MovedFromAttribute) && MatchesMovedFrom(attribute, previous, current)))
                return;
            var (sourceNamespace, sourceClassName) = SplitClrName(previous.FullName);
            throw new InvalidOperationException($"Content type '{entry.Name}' changed CLR identity from '{previous.FullName}, {previous.AssemblyName}' to {Describe(entry.Type)}, assembly '{current.AssemblyName}'. Add [MovedFrom(true, sourceNamespace: {Quote(sourceNamespace)}, sourceAssembly: {Quote(previous.AssemblyName)}, sourceClassName: {Quote(sourceClassName)})].");
        }

        private static bool MatchesMovedFrom(CustomAttributeData attribute, (string FullName, string AssemblyName) previous, (string FullName, string AssemblyName) current)
        {
            var (currentNamespace, currentClassName) = SplitClrName(current.FullName);
            var (previousNamespace, previousClassName) = SplitClrName(previous.FullName);
            var arguments = attribute.ConstructorArguments;
            if (arguments.Count == 1 && arguments[0].ArgumentType == typeof(string))
                return (string)arguments[0].Value == previousNamespace && currentClassName == previousClassName && current.AssemblyName == previous.AssemblyName;
            return arguments.Count == 4
                && ((string)arguments[1].Value ?? currentNamespace) == previousNamespace
                && ((string)arguments[2].Value ?? current.AssemblyName) == previous.AssemblyName
                && ((string)arguments[3].Value ?? currentClassName) == previousClassName;
        }

        private static (string Namespace, string ClassName) SplitClrName(string fullName)
        {
            var index = fullName.LastIndexOf('.');
            return index < 0 ? (string.Empty, fullName) : (fullName.Substring(0, index), fullName.Substring(index + 1));
        }

        private static Dictionary<string, (string FullName, string AssemblyName)> ReadLedger(string previousSource, bool seedLedger)
        {
            var ledger = new Dictionary<string, (string FullName, string AssemblyName)>(StringComparer.Ordinal);
            if (previousSource == null)
            {
                if (seedLedger)
                    return ledger;
                throw new InvalidOperationException("The generated catalog is missing. Use the explicit first seed for a new catalog or restore the previous generated output.");
            }

            var lines = previousSource.Replace("\r\n", "\n").Split('\n');
            var start = Array.FindIndex(lines, line => line.StartsWith(LEDGER_HEADER, StringComparison.Ordinal));
            var end = Array.IndexOf(lines, LEDGER_END);
            if (start < 0 || end <= start + 1 || start != Array.FindLastIndex(lines, line => line.StartsWith(LEDGER_HEADER, StringComparison.Ordinal)) || end != Array.LastIndexOf(lines, LEDGER_END))
                throw InvalidLedger("missing, repeated or incomplete ledger section");

            var rows = lines.Skip(start + 1).Take(end - start - 1).ToArray();
            if (rows.Any(row => !row.StartsWith(LEDGER_ROW, StringComparison.Ordinal)) || lines.Count(row => row.StartsWith(LEDGER_ROW, StringComparison.Ordinal)) != rows.Length || lines[start].Substring(LEDGER_HEADER.Length) != HashRows(rows))
                throw InvalidLedger("row format or checksum mismatch");

            string previousName = null;
            foreach (var row in rows)
            {
                JArray values;
                try
                {
                    values = JArray.Parse(row.Substring(LEDGER_ROW.Length));
                }
                catch (JsonException exception)
                {
                    throw InvalidLedger("invalid CLR identity row", exception);
                }
                if (values.Count != 3 || values.Any(value => value.Type != JTokenType.String))
                    throw InvalidLedger("invalid CLR identity");
                var fields = values.Values<string>().ToArray();
                if (fields.Any(field => string.IsNullOrWhiteSpace(field) || field.Any(char.IsControl)))
                    throw InvalidLedger("invalid CLR identity");
                var identity = (FullName: fields[1], AssemblyName: fields[2]);
                if (string.CompareOrdinal(previousName, fields[0]) >= 0 || row != FormatLedgerRow(fields[0], identity))
                    throw InvalidLedger("noncanonical or duplicate CLR identity");
                ledger.Add(fields[0], identity);
                previousName = fields[0];
            }
            return ledger;
        }

        private static InvalidOperationException InvalidLedger(string reason, Exception innerException = null)
        {
            return new InvalidOperationException($"The generated content type CLR ledger is invalid ({reason}). Restore the last accepted generated output before regenerating.", innerException);
        }

        private static string Emit(IReadOnlyList<ContentTypeCatalogEntry> entries, string generatedNamespace, string generatedClassName, Dictionary<string, (string FullName, string AssemblyName)> ledger)
        {
            var rows = ledger.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => FormatLedgerRow(entry.Key, entry.Value))
                .ToArray();
            var builder = new StringBuilder().AppendLine("// <auto-generated />").Append(LEDGER_HEADER).AppendLine(HashRows(rows));
            foreach (var row in rows)
            {
                builder.AppendLine(row);
            }
            builder.AppendLine(LEDGER_END)
                .AppendLine("using DingoGameObjectsCMS.Serialization;")
                .AppendLine("using UnityEngine.Scripting;")
                .AppendLine()
                .Append("namespace ").AppendLine(generatedNamespace)
                .AppendLine("{")
                .AppendLine("    [Preserve]")
                .Append("    public static class ").AppendLine(generatedClassName)
                .AppendLine("    {")
                .Append("        public const string CATALOG_HASH = ").Append(Quote(ContentTypeCatalog.CalculateHash(entries))).AppendLine(";")
                .AppendLine()
                .AppendLine("        public static void Initialize()")
                .AppendLine("        {")
                .AppendLine("            ContentTypeCatalog.Install(new ContentTypeCatalogEntry[]")
                .AppendLine("            {");
            using var csharp = new CSharpCodeProvider();
            foreach (var entry in entries)
            {
                var typeName = csharp.GetTypeOutput(new CodeTypeReference(entry.Type, CodeTypeReferenceOptions.GlobalReference));
                builder.Append("                new ContentTypeCatalogEntry(").Append(Quote(entry.Name)).Append(", ContentTypeKind.").Append(entry.Kind).Append(", typeof(").Append(typeName).Append(')');
                foreach (var formerName in entry.FormerNames.OrderBy(name => name, StringComparer.Ordinal))
                {
                    builder.Append(", ").Append(Quote(formerName));
                }
                builder.AppendLine("),");
            }
            builder.AppendLine("            }, CATALOG_HASH);").AppendLine("        }").AppendLine("    }").AppendLine("}");
            return builder.ToString().Replace("\r\n", "\n");
        }

        private static string HashRows(IEnumerable<string> rows)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", rows)))).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string FormatLedgerRow(string name, (string FullName, string AssemblyName) identity) => $"{LEDGER_ROW}[{Quote(name)},{Quote(identity.FullName)},{Quote(identity.AssemblyName)}]";

        private static string Quote(string value) => JsonConvert.ToString(value);
    }
}
