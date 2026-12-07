#if NEWTONSOFT_EXISTS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.Serialization
{
    public static class GameAssetDocumentComposer
    {
        public const int MAX_BASE_DEPTH = 8;

        public const string TYPE_PROPERTY = "$type";
        public const string KEY_PROPERTY = "Key";
        public const string GUID_PROPERTY = "GUID";
        public const string PREFAB_PROPERTY = "Prefab";
        public const string COMPONENTS_PROPERTY = "Components";
        public const string SOURCE_ASSET_KEY_PROPERTY = "SourceAssetKey";
        public const string PARENT_SEGMENT = "..";

        private static readonly string[] NON_COMPONENT_SEGMENTS =
        {
            TYPE_PROPERTY, KEY_PROPERTY, GUID_PROPERTY, PREFAB_PROPERTY, SOURCE_ASSET_KEY_PROPERTY, COMPONENTS_PROPERTY,
        };

        public static JObject NormalizeTypeNames(JObject document, Action<string, string> onFormerName = null)
        {
            if (document == null)
                throw new ArgumentNullException(nameof(document));

            var result = (JObject)document.DeepClone();
            NormalizeTypeNamesIn(result, onFormerName);
            if (result[PREFAB_PROPERTY] is JObject prefab)
                NormalizeOverrideSelectors(prefab, onFormerName);

            return result;
        }

        private static void NormalizeTypeNamesIn(JContainer container, Action<string, string> onFormerName)
        {
            if (container is JObject owner)
            {
                if (owner.Property(TYPE_PROPERTY) is { } type)
                    type.Value = ResolveTypeName(type.Value, onFormerName);

                foreach (var property in owner.Properties())
                {
                    if (property.Value is JContainer child)
                        NormalizeTypeNamesIn(child, onFormerName);
                }

                if (owner[nameof(GameAssetInstance.Overrides)] is JObject overrides
                    && owner.Property(nameof(GameAssetInstance.InstanceGuid)) != null
                    && owner[nameof(GameAssetInstance.Asset)] is JObject asset
                    && asset.Property(nameof(GameAssetReference.RequestedKey)) != null)
                {
                    NormalizeOverrideSelectors(overrides, onFormerName);
                }
            }
            else if (container is JArray array)
            {
                foreach (var child in array.OfType<JContainer>())
                    NormalizeTypeNamesIn(child, onFormerName);
            }
        }

        private static void NormalizeOverrideSelectors(JObject overrides, Action<string, string> onFormerName)
        {
            if (overrides["RemovedComponents"] is JArray removedComponents)
            {
                for (var index = 0; index < removedComponents.Count; index++)
                    removedComponents[index] = ResolveTypeName(removedComponents[index], onFormerName);
            }

            if (overrides["RemovedFields"] is JArray removedFields)
            {
                for (var index = 0; index < removedFields.Count; index++)
                {
                    var token = removedFields[index];
                    if (token.Type == JTokenType.String)
                        removedFields[index] = NormalizeFieldPath(token.Value<string>(), token, onFormerName);
                }
            }

            if (overrides["OverrideFields"] is JObject overrideFields)
            {
                foreach (var property in overrideFields.Properties().ToArray())
                {
                    var path = NormalizeFieldPath(property.Name, property, onFormerName);
                    if (TargetsTypeName(path))
                        property.Value = ResolveTypeName(property.Value, onFormerName);
                    if (path == property.Name)
                        continue;
                    if (overrideFields.Property(path) != null)
                        throw new InvalidDataException($"Prefab field override '{property.Path}' resolves to the same path as another override, '{path}'.");

                    var replacement = new JProperty(path, property.Value);
                    replacement.AddAnnotation(SourceJsonPath(property));
                    property.Replace(replacement);
                }
            }
        }

        private static string ResolveTypeName(JToken token, Action<string, string> onFormerName)
        {
            if (token.Type != JTokenType.String || string.IsNullOrWhiteSpace(token.Value<string>()))
                throw new JsonSerializationException($"A non-empty content type name is required at JSON path '{token.Path}'.");

            return ResolveTypeName(token.Value<string>(), token, onFormerName);
        }

        private static string ResolveTypeName(string name, JToken address, Action<string, string> onFormerName)
        {
            // Direct composition can compare raw documents without an installed catalog.
            if (address == null && !ContentTypeCatalog.IsInstalled)
                return name;

            if (!ContentTypeCatalog.TryResolve(name, out var entry, out var isFormerName))
            {
                if (address != null)
                    throw new UnknownContentTypeNameException(name, SourceJsonPath(address));

                return name;
            }

            if (isFormerName && onFormerName != null)
                onFormerName(name, SourceJsonPath(address));

            return entry.Name;
        }

        private static string SourceJsonPath(JToken address) => address.Annotation<string>() ?? address.Path;

        internal static string CanonicalTypeName(string name) => ResolveTypeName(name, null, null);

        private static string NormalizeFieldPath(string path, JToken address = null, Action<string, string> onFormerName = null)
        {
            if (string.IsNullOrEmpty(path) || path[0] != '/')
                return path;

            var segments = path[1..].Split('/');
            var depth = 1;
            var inComponents = true;
            var changed = false;
            for (var index = 0; index < segments.Length; index++)
            {
                var segment = DecodePathSegment(segments[index]);
                if (segment == PARENT_SEGMENT)
                {
                    if (--depth < 0)
                        break;
                    continue;
                }

                // A prefab path starts at the root component array and can return
                // to it via '..' or the root's Components property.
                if (depth == 0)
                    inComponents = segment == COMPONENTS_PROPERTY;

                if (depth == 1 && inComponents && !int.TryParse(segment, out _)
                    && (index != 0 || Array.IndexOf(NON_COMPONENT_SEGMENTS, segment) < 0))
                {
                    var canonical = ResolveTypeName(segment, address, onFormerName);
                    if (canonical != segment)
                    {
                        segments[index] = canonical.Replace("~", "~0").Replace("/", "~1");
                        changed = true;
                    }
                }

                depth++;
            }

            return changed ? "/" + string.Join("/", segments) : path;
        }

        public static JObject Compose(GameAssetKey key, JObject document, Func<GameAssetKey, JObject> resolveBaseDocument)
        {
            return Compose(key, document, resolveBaseDocument, new List<GameAssetKey>(), null);
        }

        internal static JObject Compose(GameAssetKey key, JObject document, Func<GameAssetKey, JObject> resolveBaseDocument, Func<GameAssetKey, JObject, JObject> applyVariants)
        {
            return Compose(key, document, resolveBaseDocument, new List<GameAssetKey>(), applyVariants);
        }

        public static JObject ApplyOverrides(GameAssetKey context, JObject baseDocument, GameAssetOverrides overrides)
        {
            return ApplyOverrides(context, baseDocument, overrides, null);
        }

        public static JToken ReadOverrideField(GameAssetKey context, JObject document, string path)
        {
            var segments = RequireFieldPath(context, path);
            var parent = ResolveParent(context, document, segments, path, null, out var leaf);
            return ResolveSegment(context, parent, leaf, path, null).DeepClone();
        }

        public static string ResolveOverrideFieldAddress(GameAssetKey key, JObject document, string path, Func<JToken, bool> isAtomic = null)
        {
            var components = RequireComponents(key, document);
            var segments = RequireFieldPath(key, path);
            var parent = ResolveParent(key, document, segments, path, null, out var leaf, isAtomic);
            var address = new Stack<string>();
            var current = ResolveSegment(key, parent, leaf, path, null, isAtomic);
            while (!ReferenceEquals(current, components))
            {
                if (ReferenceEquals(current, document))
                    throw NotAComponentField(key, path);

                switch (current.Parent)
                {
                    case JProperty property when property.Name != TYPE_PROPERTY:
                        address.Push(EncodePathSegment(property.Name));
                        current = property.Parent;
                        break;

                    case JArray array:
                        var segment = ReferenceEquals(array, components)
                            ? CanonicalTypeName((current as JObject)?.Value<string>(TYPE_PROPERTY))
                            : array.IndexOf(current).ToString(CultureInfo.InvariantCulture);
                        if (string.IsNullOrEmpty(segment))
                            throw NotAComponentField(key, path);
                        address.Push(EncodePathSegment(segment));
                        current = array;
                        break;

                    default:
                        throw NotAComponentField(key, path);
                }
            }

            if (address.Count < 2)
                throw NotAComponentField(key, path);

            return "/" + string.Join("/", address);
        }

        private static InvalidDataException NotAComponentField(GameAssetKey key, string path) =>
            new($"GameAsset '{key}' field path '{path}' must address a value inside a native component.");

        private static JObject ApplyOverrides(
            GameAssetKey context, JObject baseDocument, GameAssetOverrides overrides, JObject sourcePrefab)
        {
            var result = (JObject)baseDocument.DeepClone();
            if (overrides == null)
                return result;

            RemoveComponents(context, result, overrides.RemovedComponents);
            OverrideComponents(context, result, overrides.OverrideComponents);
            RemoveFields(context, result, overrides.RemovedFields, sourcePrefab?["RemovedFields"] as JArray);
            OverrideFields(context, result, overrides.OverrideFields, sourcePrefab?["OverrideFields"] as JObject);
            return result;
        }

        public static string CanonicalizeOverrides(GameAssetOverrides overrides)
        {
            if (overrides == null || !overrides.HasAny)
                return "{}";

            var canonical = new JObject();
            if (overrides.RemovedComponents is { Count: > 0 })
            {
                canonical["RemovedComponents"] = new JArray(
                    overrides.RemovedComponents.Select(CanonicalTypeName).OrderBy(value => value, StringComparer.Ordinal));
            }
            if (overrides.OverrideComponents is { Count: > 0 })
            {
                canonical["OverrideComponents"] = new JArray(overrides.OverrideComponents
                    .Select(CanonicalizeToken)
                    .OrderBy(value => value[TYPE_PROPERTY]?.Value<string>(), StringComparer.Ordinal));
            }
            if (overrides.RemovedFields is { Count: > 0 })
            {
                canonical["RemovedFields"] = new JArray(
                    overrides.RemovedFields.Select(path => NormalizeFieldPath(path)).OrderBy(value => value, StringComparer.Ordinal));
            }
            if (overrides.OverrideFields is { Count: > 0 })
            {
                var fields = new JObject();
                foreach (var field in overrides.OverrideFields
                    .Select(pair => (Path: NormalizeFieldPath(pair.Key), pair.Value))
                    .OrderBy(pair => pair.Path, StringComparer.Ordinal))
                {
                    var value = TargetsTypeName(field.Path) && field.Value?.Type == JTokenType.String
                        ? new JValue(CanonicalTypeName(field.Value.Value<string>()))
                        : CanonicalizeToken(field.Value);
                    fields.Add(field.Path, value);
                }
                canonical["OverrideFields"] = fields;
            }

            return canonical.ToString(Formatting.None);
        }

        internal static JToken CanonicalizeToken(JToken token)
        {
            if (token is not JObject owner)
                return token is JArray array ? new JArray(array.Select(CanonicalizeToken)) : token;

            var result = new JObject();
            foreach (var property in owner.Properties().OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                result[property.Name] = property.Name == TYPE_PROPERTY && property.Value.Type == JTokenType.String
                    ? new JValue(CanonicalTypeName(property.Value.Value<string>()))
                    : CanonicalizeToken(property.Value);
            }

            return result;
        }

        public static bool HasBase(JObject document)
        {
            return TryReadPrefab(document, out var prefab) && prefab.HasBase;
        }

        public static bool TryReadBaseKey(JObject document, out GameAssetKey baseKey)
        {
            if (TryReadPrefab(document, out var prefab) && prefab.HasBase)
            {
                baseKey = prefab.Base;
                return true;
            }

            baseKey = default;
            return false;
        }

        private static JObject Compose(GameAssetKey key, JObject document, Func<GameAssetKey, JObject> resolveBaseDocument, List<GameAssetKey> chain, Func<GameAssetKey, JObject, JObject> applyVariants)
        {
            if (!TryReadPrefab(document, out var prefab))
                return applyVariants?.Invoke(key, document) ?? document;
            if (prefab.Mode == GameAssetPrefab.NATIVE_OVERRIDE_MODE)
                throw new InvalidDataException($"Native prefab override '{key}' is a module directive and cannot be loaded as a separate GameAsset.");

            if (!prefab.HasBase)
            {
                if (prefab.HasAny)
                    throw new InvalidDataException($"GameAsset '{key}' declares prefab overrides without a base to apply them to.");

                return applyVariants?.Invoke(key, document) ?? document;
            }

            var baseKey = RequireExactBaseKey(key, prefab.Base);
            for (var index = 0; index < chain.Count; index++)
            {
                if (chain[index] == baseKey)
                    throw new InvalidDataException($"GameAsset '{key}' forms a prefab cycle through '{baseKey}': {DescribeChain(chain, key, baseKey)}.");
            }
            if (chain.Count + 1 > MAX_BASE_DEPTH)
                throw new InvalidDataException($"GameAsset '{key}' exceeds the maximum prefab depth of {MAX_BASE_DEPTH}: {DescribeChain(chain, key, baseKey)}.");

            var rawBaseDocument = resolveBaseDocument(baseKey)
                ?? throw new InvalidDataException($"GameAsset '{key}' declares base '{baseKey}', which no mounted module provides.");

            chain.Add(key);
            JObject baseDocument;
            try
            {
                baseDocument = Compose(baseKey, rawBaseDocument, resolveBaseDocument, chain, applyVariants);
            }
            finally
            {
                chain.RemoveAt(chain.Count - 1);
            }

            var diagnostics = document.Annotation<MountedTypeDiagnostics>();
            var sourcePrefab = diagnostics == null ? null : (JObject)document[PREFAB_PROPERTY];
            JObject result;
            try
            {
                result = ApplyOverrides(key, baseDocument, prefab, sourcePrefab);
            }
            catch (UnknownContentTypeNameException exception) when (diagnostics != null)
            {
                diagnostics.OnUnknownName(exception);
                throw;
            }

            ApplyRootType(key, result, document);
            ApplyIdentity(result, document);

            result.Remove(PREFAB_PROPERTY);
            return applyVariants?.Invoke(key, result) ?? result;
        }

        internal sealed class MountedTypeDiagnostics
        {
            public readonly Action<string, string> OnFormerName;
            public readonly Action<UnknownContentTypeNameException> OnUnknownName;

            public MountedTypeDiagnostics(Action<string, string> onFormerName, Action<UnknownContentTypeNameException> onUnknownName)
            {
                OnFormerName = onFormerName;
                OnUnknownName = onUnknownName;
            }
        }

        private static readonly string[] PREFAB_MEMBERS =
        {
            "Base", "Mode", "RemovedComponents", "OverrideComponents", "RemovedFields", "OverrideFields",
        };

        private static bool TryReadPrefab(JObject document, out GameAssetPrefab prefab)
        {
            prefab = null;
            if (document?[PREFAB_PROPERTY] is not JObject node)
                return false;

            foreach (var member in node.Properties())
            {
                if (Array.IndexOf(PREFAB_MEMBERS, member.Name) < 0)
                {
                    throw new InvalidDataException(
                        $"GameAsset prefab declaration has unknown member '{member.Name}'. Expected one of {string.Join(", ", PREFAB_MEMBERS)}.");
                }
            }

            try
            {
                prefab = node.ToObject<GameAssetPrefab>(GameAssetJson.JsonSerializer);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("GameAsset prefab declaration is not valid JSON.", exception);
            }

            return prefab != null;
        }

        private static GameAssetKey RequireExactBaseKey(GameAssetKey key, GameAssetKey baseKey)
        {
            if (string.IsNullOrWhiteSpace(baseKey.Mod) || string.IsNullOrWhiteSpace(baseKey.Type) || string.IsNullOrWhiteSpace(baseKey.Key)
                || baseKey.Mod == GameAssetKey.UNDEFINED || baseKey.Type == GameAssetKey.NONE || baseKey.Key == GameAssetKey.NONE)
            {
                throw new InvalidDataException($"GameAsset '{key}' declares an incomplete prefab base '{baseKey}'.");
            }

            try
            {
                GameAssetVersionUtils.RequireCanonical(baseKey.Version, nameof(baseKey.Version));
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException(
                    $"GameAsset '{key}' declares base '{baseKey}' without an exact version. A prefab base must be pinned so the derived content cannot drift.",
                    exception);
            }

            if (baseKey == key)
                throw new InvalidDataException($"GameAsset '{key}' declares itself as its own prefab base.");

            return baseKey;
        }

        private static void ApplyRootType(GameAssetKey key, JObject result, JObject document)
        {
            var derivedType = CanonicalTypeName(document[TYPE_PROPERTY]?.Value<string>());
            if (string.IsNullOrWhiteSpace(derivedType))
                return;

            var baseType = CanonicalTypeName(result[TYPE_PROPERTY]?.Value<string>());
            if (string.IsNullOrWhiteSpace(baseType))
            {
                result[TYPE_PROPERTY] = derivedType;
                return;
            }
            if (derivedType != baseType)
                throw new InvalidDataException($"GameAsset '{key}' is '{derivedType}' but its prefab base is '{baseType}'. A derived asset must declare the same concrete type as its base.");

            result[TYPE_PROPERTY] = baseType;
        }

        private static void ApplyIdentity(JObject result, JObject document)
        {
            CopyOrRemove(result, document, KEY_PROPERTY);
            CopyOrRemove(result, document, GUID_PROPERTY);
            CopyOrRemove(result, document, SOURCE_ASSET_KEY_PROPERTY);
        }

        private static void CopyOrRemove(JObject result, JObject document, string property)
        {
            if (document[property] is { } value)
                result[property] = value.DeepClone();
            else
                result.Remove(property);
        }

        private static void RemoveComponents(GameAssetKey key, JObject result, IReadOnlyList<string> removed)
        {
            if (removed == null || removed.Count == 0)
                return;

            var components = RequireComponents(key, result);
            var byType = IndexComponents(key, components);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < removed.Count; index++)
            {
                var alias = CanonicalTypeName(removed[index]);
                if (string.IsNullOrWhiteSpace(alias))
                    throw new InvalidDataException($"GameAsset '{key}' removed component {index} has no type alias.");

                if (!seen.Add(alias))
                    throw new InvalidDataException($"GameAsset '{key}' removes component '{alias}' more than once.");

                if (!byType.TryGetValue(alias, out var existing))
                    throw new InvalidDataException($"GameAsset '{key}' removes component '{alias}', which its prefab base does not provide.");

                components.Remove(existing);
                byType.Remove(alias);
            }
        }

        private static void OverrideComponents(GameAssetKey key, JObject result, IReadOnlyList<JObject> overrides)
        {
            if (overrides == null || overrides.Count == 0)
                return;

            if (result[COMPONENTS_PROPERTY] is not JArray components)
            {
                components = new JArray();
                result[COMPONENTS_PROPERTY] = components;
            }

            var byType = IndexComponents(key, components);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < overrides.Count; index++)
            {
                var component = overrides[index]
                    ?? throw new InvalidDataException($"GameAsset '{key}' component override {index} is null.");
                var alias = CanonicalTypeName(component[TYPE_PROPERTY]?.Value<string>());
                if (string.IsNullOrWhiteSpace(alias))
                    throw new InvalidDataException($"GameAsset '{key}' component override {index} has no '{TYPE_PROPERTY}'.");

                if (!seen.Add(alias))
                    throw new InvalidDataException($"GameAsset '{key}' overrides component '{alias}' more than once.");

                var replacement = (JObject)component.DeepClone();
                replacement[TYPE_PROPERTY] = alias;
                if (byType.TryGetValue(alias, out var existing))
                {
                    components[components.IndexOf(existing)] = replacement;
                }
                else
                {
                    components.Add(replacement);
                }
                byType[alias] = replacement;
            }
        }

        private static void RemoveFields(GameAssetKey key, JObject result, IReadOnlyList<string> removed, JArray sourceFields)
        {
            if (removed == null || removed.Count == 0)
                return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < removed.Count; index++)
            {
                var path = removed[index];
                var segments = RequireFieldPath(key, path);
                if (!seen.Add(NormalizeFieldPath(path)))
                    throw new InvalidDataException($"GameAsset '{key}' removes field '{path}' more than once.");

                var source = sourceFields?[index];
                var parent = ResolveParent(key, result, segments, path, source, out var leaf);
                if (parent is JObject owner)
                {
                    if (!owner.Remove(leaf))
                        throw new InvalidDataException($"GameAsset '{key}' removes field '{path}', which its prefab base does not provide.");
                }
                else
                {
                    var array = (JArray)parent;
                    array.Remove(ResolveArrayElement(key, array, leaf, path, source));
                }
            }
        }

        private static void OverrideFields(GameAssetKey key, JObject result, Dictionary<string, JToken> overrides, JObject sourceFields)
        {
            if (overrides == null || overrides.Count == 0)
                return;

            var paths = overrides.Keys.OrderBy(path => NormalizeFieldPath(path), StringComparer.Ordinal).ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < paths.Length; index++)
            {
                var path = paths[index];
                var segments = RequireFieldPath(key, path);
                if (!seen.Add(NormalizeFieldPath(path)))
                    throw new InvalidDataException($"GameAsset '{key}' overrides field '{path}' more than once.");

                var value = overrides[path]
                    ?? throw new InvalidDataException(
                        $"GameAsset '{key}' sets field '{path}' to null. Use RemovedFields to fall back to the declared default.");

                var source = sourceFields?.Property(path);
                var parent = ResolveParent(key, result, segments, path, source, out var leaf);
                if (parent is JObject owner)
                {
                    owner[leaf] = value.DeepClone();
                }
                else
                {
                    var array = (JArray)parent;
                    array[array.IndexOf(ResolveArrayElement(key, array, leaf, path, source))] = value.DeepClone();
                }
            }
        }

        private static string[] RequireFieldPath(GameAssetKey key, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path[0] != '/')
                throw new InvalidDataException($"GameAsset '{key}' field path '{path}' must start with '/'.");

            var segments = SplitPath(path);
            if (segments[0] != PARENT_SEGMENT && Array.IndexOf(NON_COMPONENT_SEGMENTS, segments[0]) >= 0)
            {
                throw new InvalidDataException(
                    $"GameAsset '{key}' field path '{path}' must start with a component type alias or '{PARENT_SEGMENT}', not '{segments[0]}'.");
            }
            if (segments.Length == 1)
            {
                throw new InvalidDataException(
                    $"GameAsset '{key}' field path '{path}' targets a whole component. Use RemovedComponents and OverrideComponents.");
            }
            if (segments[^1] == PARENT_SEGMENT)
                throw new InvalidDataException($"GameAsset '{key}' field path '{path}' ends with '{PARENT_SEGMENT}' and targets nothing.");

            return segments;
        }

        private static JContainer ResolveParent(GameAssetKey key, JObject root, string[] segments, string path, JToken source, out string leaf, Func<JToken, bool> isAtomic = null)
        {
            leaf = segments[^1];
            JToken current = RequireComponents(key, root);
            for (var index = 0; index < segments.Length - 1; index++)
            {
                current = segments[index] == PARENT_SEGMENT
                    ? MoveUp(key, current, path)
                    : ResolveSegment(key, current, segments[index], path, source, isAtomic);
            }

            var parent = current as JContainer
                         ?? throw new InvalidDataException($"GameAsset '{key}' field path '{path}' passes through a value that has no members.");
            if (ReferenceEquals(parent, root) && Array.IndexOf(NON_COMPONENT_SEGMENTS, leaf) >= 0)
                throw new InvalidDataException($"GameAsset '{key}' field path '{path}' targets reserved property '{leaf}'.");

            return parent;
        }

        private static JToken MoveUp(GameAssetKey key, JToken current, string path)
        {
            var parent = current.Parent is JProperty property ? property.Parent : current.Parent;
            return parent
                   ?? throw new InvalidDataException($"GameAsset '{key}' field path '{path}' walks above the document root.");
        }

        private static JToken ResolveSegment(GameAssetKey key, JToken current, string segment, string path, JToken source, Func<JToken, bool> isAtomic = null)
        {
            if (isAtomic?.Invoke(current) == true)
                throw new InvalidDataException($"GameAsset '{key}' field path '{path}' passes through an atomic value at '{segment}'.");

            switch (current)
            {
                case JObject owner:
                    return owner[segment]
                           ?? throw new InvalidDataException($"GameAsset '{key}' field path '{path}' does not exist in its prefab base at '{segment}'.");

                case JArray array:
                    return ResolveArrayElement(key, array, segment, path, source);

                default:
                    throw new InvalidDataException($"GameAsset '{key}' field path '{path}' passes through a value that has no members at '{segment}'.");
            }
        }

        private static JToken ResolveArrayElement(GameAssetKey key, JArray array, string segment, string path, JToken source)
        {
            if (int.TryParse(segment, out var arrayIndex))
            {
                if (arrayIndex < 0 || arrayIndex >= array.Count)
                    throw new InvalidDataException($"GameAsset '{key}' field path '{path}' index {arrayIndex} is outside its prefab base array.");

                return array[arrayIndex];
            }

            var alias = source != null && !string.IsNullOrWhiteSpace(segment)
                ? ResolveTypeName(segment, source, source.Root.Annotation<MountedTypeDiagnostics>()?.OnFormerName)
                : CanonicalTypeName(segment);
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is JObject element
                    && CanonicalTypeName(element[TYPE_PROPERTY]?.Value<string>()) == alias)
                {
                    return element;
                }
            }

            throw new InvalidDataException($"GameAsset '{key}' field path '{path}' does not match any '{segment}' element in its prefab base.");
        }

        private static string[] SplitPath(string path)
        {
            var segments = path.Substring(1).Split('/');
            for (var index = 0; index < segments.Length; index++)
            {
                segments[index] = DecodePathSegment(segments[index]);
            }

            return segments;
        }

        private static bool TargetsTypeName(string path)
        {
            return path.EndsWith("/" + TYPE_PROPERTY, StringComparison.Ordinal);
        }

        private static string EncodePathSegment(string segment) => segment.Replace("~", "~0").Replace("/", "~1");
        private static string DecodePathSegment(string segment) => segment.Replace("~1", "/").Replace("~0", "~");

        private static JArray RequireComponents(GameAssetKey key, JObject result)
        {
            return result[COMPONENTS_PROPERTY] as JArray
                   ?? throw new InvalidDataException($"GameAsset '{key}' prefab base has no component list.");
        }

        private static Dictionary<string, JObject> IndexComponents(GameAssetKey key, JArray components)
        {
            var result = new Dictionary<string, JObject>(components.Count, StringComparer.Ordinal);
            for (var index = 0; index < components.Count; index++)
            {
                if (components[index] is not JObject component)
                    throw new InvalidDataException($"GameAsset '{key}' prefab base contains a non-object component at index {index}.");

                var alias = CanonicalTypeName(component[TYPE_PROPERTY]?.Value<string>());
                if (string.IsNullOrWhiteSpace(alias))
                    throw new InvalidDataException($"GameAsset '{key}' prefab base contains a component at index {index} without '{TYPE_PROPERTY}', so it cannot be overridden.");

                if (!result.TryAdd(alias, component))
                    throw new InvalidDataException($"GameAsset '{key}' prefab base contains component '{alias}' more than once, so an override would be ambiguous.");
            }

            return result;
        }

        private static string DescribeChain(IReadOnlyList<GameAssetKey> chain, GameAssetKey key, GameAssetKey baseKey)
        {
            var parts = new List<string>(chain.Count + 2);
            for (var index = 0; index < chain.Count; index++)
            {
                parts.Add(chain[index].ToString());
            }
            parts.Add(key.ToString());
            parts.Add(baseKey.ToString());
            return string.Join(" -> ", parts);
        }
    }
}
#endif
