using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;

namespace DingoGameObjectsCMS.Serialization
{
    public enum ContentTypeKind
    {
        Root,
        Component,
        Converter
    }

    public class ContentTypeCatalogEntry
    {
        public string Name { get; }
        public ContentTypeKind Kind { get; }
        public Type Type { get; }
        public IReadOnlyList<string> FormerNames { get; }

        public ContentTypeCatalogEntry(string name, ContentTypeKind kind, Type type, params string[] formerNames)
        {
            Name = name;
            Kind = kind;
            Type = type;
            FormerNames = Array.AsReadOnly(formerNames?.ToArray() ?? Array.Empty<string>());
        }
    }

    public class ContentTypeCatalog
    {
        private const int MAX_NAME_LENGTH = 64;
        private const string SDK_ASSEMBLY = "DingoGameObjectsCMS";
        private static readonly Regex ActiveNamePattern = new(@"\A[a-z][a-z0-9-]*\.[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant);
        private static readonly char[] FormerNameSeparators = { ',', '|', '\r', '\n' };

        private static ContentTypeCatalog _installed;
#if UNITY_EDITOR
        private static readonly AsyncLocal<ContentTypeCatalog> TestCatalog = new();
#endif

        private readonly IReadOnlyList<ContentTypeCatalogEntry> _entries;
        private readonly string _hash;
        private readonly Dictionary<string, ContentTypeCatalogEntry> _entriesByName = new(StringComparer.Ordinal);
        private readonly Dictionary<Type, ContentTypeCatalogEntry> _entriesByType = new();

        public static bool IsInstalled => Current != null;
        public static string Hash => RequireInstalled()._hash;
        public static IReadOnlyList<ContentTypeCatalogEntry> Entries => RequireInstalled()._entries;

        internal static string InstalledHash => Current?._hash;

        private ContentTypeCatalog(ContentTypeCatalogEntry[] entries, string hash)
        {
            _entries = Array.AsReadOnly(entries);
            _hash = hash;
            foreach (var entry in entries)
            {
                _entriesByType.Add(entry.Type, entry);
                _entriesByName.Add(entry.Name, entry);
                foreach (var formerName in entry.FormerNames)
                {
                    _entriesByName.Add(formerName, entry);
                }
            }
        }

        public static void Install(IEnumerable<ContentTypeCatalogEntry> entries, string generatedHash)
        {
            var catalog = CreateValidated(entries);
            if (!string.Equals(catalog._hash, generatedHash, StringComparison.Ordinal))
                throw new InvalidOperationException($"Content type catalog hash mismatch. Generated '{generatedHash}', calculated '{catalog._hash}' from {catalog._entries.Count} validated entries.");

            StartupConfigurationLease.UpdateConfiguration(() => Volatile.Write(ref _installed, catalog));
        }

#if UNITY_EDITOR
        public static IDisposable PushForTests(IEnumerable<ContentTypeCatalogEntry> entries)
        {
            var catalog = CreateValidated(entries);
            var scope = new TestCatalogScope(catalog, TestCatalog.Value);
            TestCatalog.Value = catalog;
            return scope;
        }

        private readonly struct TestCatalogScope : IDisposable
        {
            private readonly ContentTypeCatalog _catalog;
            private readonly ContentTypeCatalog _previous;

            public TestCatalogScope(ContentTypeCatalog catalog, ContentTypeCatalog previous)
            {
                _catalog = catalog;
                _previous = previous;
            }

            public void Dispose()
            {
                if (!ReferenceEquals(TestCatalog.Value, _catalog))
                    throw new InvalidOperationException("Content type test catalog scopes must be disposed in reverse order.");

                TestCatalog.Value = _previous;
            }
        }
#endif

        public static bool TryResolve(string name, out ContentTypeCatalogEntry entry, out bool isFormerName)
        {
            var catalog = RequireInstalled();
            entry = null;
            isFormerName = false;
            if (name == null || !catalog._entriesByName.TryGetValue(name, out entry))
                return false;

            isFormerName = !string.Equals(name, entry.Name, StringComparison.Ordinal);
            return true;
        }

        public static bool TryGetEntry(Type type, out ContentTypeCatalogEntry entry)
        {
            var catalog = RequireInstalled();
            entry = null;
            return type != null && catalog._entriesByType.TryGetValue(type, out entry);
        }

        public static ContentTypeKind GetKind(Type type)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                throw new InvalidOperationException($"Content type '{type.FullName}' must be a concrete class.");
            if (type.IsSubclassOf(typeof(GameAssetComponent)))
                return ContentTypeKind.Component;
            if (type.IsSubclassOf(typeof(GameAssetScriptableObject)))
                return ContentTypeKind.Root;
            if (type.IsSubclassOf(typeof(GameAssetAuthoringConverter)))
                return ContentTypeKind.Converter;

            throw new InvalidOperationException($"Content type '{type.FullName}' does not derive from a supported content type.");
        }

        public static void ValidateEntries(IEnumerable<ContentTypeCatalogEntry> entries)
        {
            if (entries == null)
                throw new ArgumentNullException(nameof(entries));

            var names = new Dictionary<string, Type>(StringComparer.Ordinal);
            var types = new HashSet<Type>();
            foreach (var entry in entries)
            {
                if (entry?.Type == null)
                    throw new InvalidOperationException($"Content type catalog entry '{entry?.Name}' does not declare a CLR type.");

                var type = entry.Type;
                if (!types.Add(type))
                    throw new InvalidOperationException($"Content type '{type.FullName}' has more than one catalog entry.");

                ValidateEntry(entry);
                ReserveName(names, entry.Name, type);
                foreach (var formerName in entry.FormerNames)
                {
                    if (string.IsNullOrWhiteSpace(formerName) || formerName.IndexOfAny(FormerNameSeparators) >= 0)
                        throw new InvalidOperationException($"Content type '{type.FullName}' has an invalid former name '{formerName}'.");

                    ReserveName(names, formerName, type);
                }
            }

            if (types.Count == 0)
                throw new InvalidOperationException("Content type catalog has no entries.");
        }

        public static string CalculateHash(IEnumerable<ContentTypeCatalogEntry> entries)
        {
            if (entries == null)
                throw new ArgumentNullException(nameof(entries));

            var rows = entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).Select(entry =>
                $"{GetKindName(entry.Kind)}|{entry.Name}|{string.Join(",", entry.FormerNames.OrderBy(name => name, StringComparer.Ordinal))}");
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", rows)));
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static ContentTypeCatalog CreateValidated(IEnumerable<ContentTypeCatalogEntry> entries)
        {
            if (entries == null)
                throw new ArgumentNullException(nameof(entries));

            var snapshot = entries.ToArray();
            ValidateEntries(snapshot);
            Array.Sort(snapshot, (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            return new ContentTypeCatalog(snapshot, CalculateHash(snapshot));
        }

        private static ContentTypeCatalog Current
        {
            get
            {
#if UNITY_EDITOR
                if (TestCatalog.Value is { } testCatalog)
                    return testCatalog;
#endif
                return Volatile.Read(ref _installed);
            }
        }

        private static ContentTypeCatalog RequireInstalled()
        {
            return Current ?? throw new InvalidOperationException("The content type catalog has not been installed.");
        }

        private static void ValidateEntry(ContentTypeCatalogEntry entry)
        {
            var type = entry.Type;
            var attribute = type.GetCustomAttribute<ContentTypeNameAttribute>(inherit: false);
            if (attribute == null)
                throw new InvalidOperationException($"Content type '{type.FullName}' is missing {nameof(ContentTypeNameAttribute)}.");

            if (entry.Name == null || entry.Name.Length > MAX_NAME_LENGTH || !ActiveNamePattern.IsMatch(entry.Name))
                throw new InvalidOperationException($"Content type '{type.FullName}' has an invalid active name '{entry.Name}'.");

            if (entry.Name.StartsWith("cms.", StringComparison.Ordinal) && !IsSdkAssembly(type.Assembly.GetName().Name))
                throw new InvalidOperationException($"Content type '{type.FullName}' uses the SDK-reserved domain 'cms'.");

            if (entry.Kind != GetKind(type))
                throw new InvalidOperationException($"Content type '{type.FullName}' does not match its catalog kind '{entry.Kind}'.");

            var declaredFormerNames = attribute.FormerNames ?? Array.Empty<string>();
            if (!string.Equals(entry.Name, attribute.Name, StringComparison.Ordinal)
                || !entry.FormerNames.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(declaredFormerNames.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Content type catalog entry '{entry.Name}' for '{type.FullName}' does not match its {nameof(ContentTypeNameAttribute)}.");
            }
        }

        private static bool IsSdkAssembly(string assemblyName)
        {
            return string.Equals(assemblyName, SDK_ASSEMBLY, StringComparison.Ordinal)
                   || assemblyName.StartsWith(SDK_ASSEMBLY + ".", StringComparison.Ordinal);
        }

        private static void ReserveName(Dictionary<string, Type> names, string name, Type type)
        {
            if (names.TryGetValue(name, out var previous))
                throw new InvalidOperationException($"Content type '{type.FullName}' repeats name '{name}' already used by '{previous.FullName}'.");

            names.Add(name, type);
        }

        private static string GetKindName(ContentTypeKind kind) => kind switch
        {
            ContentTypeKind.Root => "root",
            ContentTypeKind.Component => "component",
            ContentTypeKind.Converter => "converter",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown content type kind.")
        };
    }
}
