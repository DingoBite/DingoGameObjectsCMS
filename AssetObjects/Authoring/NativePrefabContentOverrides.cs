using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.AssetObjects.Authoring
{
    public enum NativePrefabOverridePolicy
    {
        InstanceWins,
        ModWins
    }

    public enum NativePrefabFieldOrigin
    {
        Instance,
        Mod
    }

    public class NativePrefabFieldDecision
    {
        public readonly string Path;
        public readonly NativePrefabFieldOrigin Origin;
        public readonly GameAssetKey ModDocument;
        public readonly string AuthoredValueJson;
        public readonly bool Applied;
        public readonly IReadOnlyList<string> ConflictingPaths;

        public NativePrefabFieldDecision(string path, NativePrefabFieldOrigin origin, GameAssetKey modDocument, string authoredValueJson, bool applied, string[] conflictingPaths)
        {
            Path = path;
            Origin = origin;
            ModDocument = modDocument;
            AuthoredValueJson = authoredValueJson;
            Applied = applied;
            ConflictingPaths = Array.AsReadOnly(conflictingPaths);
        }
    }

    public class NativePrefabContentResolution
    {
        public readonly GameAssetKey SourceKey;
        public readonly NativePrefabOverridePolicy Policy;
        public readonly IReadOnlyList<NativePrefabFieldDecision> Fields;

        public NativePrefabContentResolution(GameAssetKey sourceKey, NativePrefabOverridePolicy policy, NativePrefabFieldDecision[] fields)
        {
            SourceKey = sourceKey;
            Policy = policy;
            Fields = Array.AsReadOnly(fields);
        }
    }

    public class PreparedNativePrefabContent
    {
        public readonly GameAssetKey SourceKey;
        public readonly string PlacementId;
        public readonly string OverrideId;
        public readonly GameAsset Source;
        public readonly GameAsset Effective;
        public readonly NativePrefabContentResolution Provenance;
        public readonly string FallbackReason;
        public readonly string ProfileFingerprint;
        public readonly GameAssetKey? ReadableKey;

        public bool HasIndexedOverride => !string.IsNullOrEmpty(OverrideId) && Effective != null;

        public PreparedNativePrefabContent(GameAssetKey sourceKey, string placementId, string overrideId, GameAsset source, GameAsset effective, NativePrefabContentResolution provenance, string fallbackReason, string profileFingerprint, GameAssetKey? readableKey = null)
        {
            SourceKey = sourceKey;
            PlacementId = placementId;
            OverrideId = overrideId;
            Source = source;
            Effective = effective;
            Provenance = provenance;
            FallbackReason = fallbackReason;
            ProfileFingerprint = profileFingerprint;
            ReadableKey = readableKey;
        }
    }

    public class NativePrefabModField
    {
        public readonly string Path;
        public readonly JToken Value;
        public readonly GameAssetKey Document;

        public NativePrefabModField(string path, JToken value, GameAssetKey document)
        {
            Path = path;
            Value = value;
            Document = document;
        }
    }

    public class NativePrefabContentOverrides
    {
        public const string MODE = GameAssetPrefab.NATIVE_OVERRIDE_MODE;
        private readonly Dictionary<GameAssetKey, List<NativePrefabModField>> _modFields = new();

        public NativePrefabOverridePolicy Policy { get; }
        public bool HasChanges => _modFields.Count != 0;

        public NativePrefabContentOverrides(NativePrefabOverridePolicy policy)
        {
            if (!Enum.IsDefined(typeof(NativePrefabOverridePolicy), policy))
                throw new ArgumentOutOfRangeException(nameof(policy));
            Policy = policy;
        }

        public void WriteFingerprint(CanonicalPatchBinaryWriter writer)
        {
            writer.WriteString(Policy.ToString());
            writer.WriteInt32(_modFields.Count);
            foreach (var root in _modFields.OrderBy(pair => pair.Key.Key, StringComparer.Ordinal))
            {
                writer.WriteString(root.Key.Key);
                writer.WriteInt32(root.Value.Count);
                foreach (var edit in root.Value.OrderBy(field => field.Path, StringComparer.Ordinal))
                {
                    writer.WriteString(edit.Path);
                    writer.WriteString(edit.Document.ToString());
                    writer.WriteString(edit.Value?.ToString(Formatting.None));
                }
            }
        }

        public IReadOnlyList<NativePrefabModField> For(GameAssetKey key) => _modFields.TryGetValue(key, out var fields) ? fields : Array.Empty<NativePrefabModField>();

        public bool TryRead(ModPackage module, GameAssetKey documentKey, PrefabGameAssetDefinitions definitions)
        {
            if (!module.TryGetDocument(documentKey, out var document) || document[GameAssetDocumentComposer.PREFAB_PROPERTY] is not JObject prefab || prefab["Mode"] == null)
                return false;

            if (prefab["Mode"]?.Type != JTokenType.String || prefab.Value<string>("Mode") != MODE)
                throw new InvalidDataException($"GameAsset '{documentKey}' declares an unsupported prefab mode '{prefab["Mode"]}'.");
            if (!module.TryGetTypedDocument(documentKey, out var typed))
                throw new InvalidDataException($"Native override document '{documentKey}' could not be read.");

            var normalized = typed[GameAssetDocumentComposer.PREFAB_PROPERTY].ToObject<GameAssetPrefab>(JsonSerializer.Create(GameAssetJson.DataSettings));
            if (!normalized.HasBase || definitions == null || !definitions.TryResolveRootKey(normalized.Base, out var target))
                throw new InvalidDataException($"Native override document '{documentKey}' targets '{normalized.Base}', which does not resolve to a native prefab root.");
            if (normalized.RemovedComponents is { Count: > 0 } || normalized.OverrideComponents is { Count: > 0 } || document[GameAssetDocumentComposer.COMPONENTS_PROPERTY] is { HasValues: true })
                throw new InvalidDataException($"Native override document '{documentKey}' may change fields only.");

            var canonical = JObject.Parse(GameAssetDocumentComposer.CanonicalizeOverrides(normalized)).ToObject<GameAssetOverrides>(JsonSerializer.Create(GameAssetJson.DataSettings));
            if (!canonical.HasAny)
                throw new InvalidDataException($"Native override document '{documentKey}' declares no field operations.");
            if (!_modFields.TryGetValue(target, out var targetFields))
            {
                targetFields = new List<NativePrefabModField>();
                _modFields.Add(target, targetFields);
            }

            foreach (var path in canonical.RemovedFields ?? Enumerable.Empty<string>())
            {
                Add(path, null);
            }
            foreach (var pair in canonical.OverrideFields ?? Enumerable.Empty<KeyValuePair<string, JToken>>())
            {
                Add(pair.Key, pair.Value);
            }
            return true;

            void Add(string path, JToken value)
            {
                var collision = targetFields.FirstOrDefault(field => Overlaps(field.Path, path));
                if (collision != null)
                    throw new InvalidDataException($"Ambiguous native override of '{target}': '{documentKey}' writes '{path}', overlapping '{collision.Document}' at '{collision.Path}'.");
                targetFields.Add(new NativePrefabModField(path, value, documentKey));
            }
        }

        public GameAssetComponent[] Resolve(GameAsset source, GameAsset localSnapshot, GameAssetOverrides localOverrides, out GameAssetOverrides appliedLocal, out NativePrefabContentResolution resolution)
        {
            var document = new NativePrefabValueDocument();
            var original = document.Capture(source.Components);
            var local = localSnapshot == null ? null : document.Capture(localSnapshot.Components);
            var localFields = GetLocalFields(source, localSnapshot, localOverrides).Select(pair =>
                (Path: pair.Key, Address: Address(pair.Value == null ? original : local, pair.Key), Value: pair.Value)).ToArray();
            var mods = new List<(NativePrefabModField Field, string Address)>();
            foreach (var edit in For(source.Key))
            {
                var address = Address(original, edit.Path);
                var collision = mods.FirstOrDefault(field => Overlaps(field.Address, address));
                if (collision.Field != null)
                    throw new InvalidDataException($"Ambiguous native override of '{source.Key}': '{edit.Document}' writes '{edit.Path}', overlapping '{collision.Field.Document}' at '{collision.Field.Path}'.");
                mods.Add((edit, address));
            }

            var decisions = new List<NativePrefabFieldDecision>(mods.Count + localFields.Length);
            var applied = new GameAssetOverrides { RemovedFields = new List<string>(), OverrideFields = new Dictionary<string, JToken>(StringComparer.Ordinal) };
            appliedLocal = new GameAssetOverrides { RemovedFields = new List<string>(), OverrideFields = new Dictionary<string, JToken>(StringComparer.Ordinal) };

            foreach (var (mod, address) in mods)
            {
                var conflicts = localFields.Where(field => Overlaps(field.Address, address)).Select(field => field.Address).ToArray();
                var accepted = conflicts.Length == 0 || Policy == NativePrefabOverridePolicy.ModWins;
                decisions.Add(new NativePrefabFieldDecision(address, NativePrefabFieldOrigin.Mod, mod.Document, mod.Value?.ToString(Formatting.None), accepted, conflicts));
                if (accepted)
                    Apply(mod.Path, mod.Value, applied);
            }

            foreach (var (path, address, value) in localFields)
            {
                var conflicts = mods.Where(mod => Overlaps(mod.Address, address)).Select(mod => mod.Address).ToArray();
                var accepted = conflicts.Length == 0 || Policy == NativePrefabOverridePolicy.InstanceWins;
                decisions.Add(new NativePrefabFieldDecision(address, NativePrefabFieldOrigin.Instance, default, value?.ToString(Formatting.None), accepted, conflicts));
                if (!accepted)
                    continue;
                Apply(path, value == null ? null : GameAssetDocumentComposer.ReadOverrideField(source.Key, local, path), applied);
                Apply(address, value, appliedLocal);
            }

            string Address(JObject input, string path) => GameAssetDocumentComposer.ResolveOverrideFieldAddress(source.Key, input, path, NativePrefabValueDocument.IsResourceToken);

            static void Apply(string path, JToken value, GameAssetOverrides target)
            {
                if (value == null)
                    target.RemovedFields.Add(path);
                else
                    target.OverrideFields.Add(path, value);
            }

            resolution = new NativePrefabContentResolution(source.Key, Policy, decisions.ToArray());
            var effective = GameAssetDocumentComposer.ApplyOverrides(source.Key, original, applied);
            var components = document.Read(effective);
            if (!source.Components.Select(component => component.GetType()).SequenceEqual(components.Select(component => component.GetType())))
                throw new InvalidDataException($"A native override of '{source.Key}' changes its GAC composition.");
            return components;
        }

        private static Dictionary<string, JToken> GetLocalFields(GameAsset source, GameAsset snapshot, GameAssetOverrides overrides)
        {
            var fields = new Dictionary<string, JToken>(StringComparer.Ordinal);
            if (snapshot == null || overrides == null)
                return fields;
            if (overrides.OverrideComponents is { Count: > 0 })
                AddLegacyDifferences(source, snapshot, overrides.OverrideComponents, fields);
            foreach (var path in overrides.RemovedFields ?? Enumerable.Empty<string>())
            {
                fields[path] = null;
            }
            foreach (var pair in overrides.OverrideFields ?? Enumerable.Empty<KeyValuePair<string, JToken>>())
            {
                fields[pair.Key] = pair.Value;
            }
            return fields;
        }

        public NativePrefabContentResolution DescribeLocal(GameAsset source, GameAsset snapshot, GameAssetOverrides overrides)
        {
            var fields = GetLocalFields(source, snapshot, overrides);
            return new NativePrefabContentResolution(source.Key, Policy, fields.Select(pair => new NativePrefabFieldDecision(pair.Key, NativePrefabFieldOrigin.Instance, default, pair.Value?.ToString(Formatting.None), true, Array.Empty<string>())).ToArray());
        }

        private static void AddLegacyDifferences(GameAsset source, GameAsset snapshot, IReadOnlyList<JObject> storedComponents, Dictionary<string, JToken> fields)
        {
            // These indices predate persisted field intent. Compare only components their recorded override actually addressed.
            var codec = new NativePrefabValueDocument();
            var originals = codec.Capture(source.Components)[GameAssetDocumentComposer.COMPONENTS_PROPERTY].OfType<JObject>().ToDictionary(ComponentType);
            var effective = codec.Capture(snapshot.Components)[GameAssetDocumentComposer.COMPONENTS_PROPERTY].OfType<JObject>().ToDictionary(ComponentType);
            foreach (var stored in storedComponents)
            {
                var type = ComponentType(stored);
                if (originals.TryGetValue(type, out var original) && effective.TryGetValue(type, out var current))
                    Compare("/" + Escape(type), original, current, stored);
            }

            void Compare(string path, JToken before, JToken after, JToken stable)
            {
                if (JToken.DeepEquals(before, after))
                    return;
                if (before is JObject oldObject && after is JObject newObject && !NativePrefabValueDocument.IsResourceToken(before) && !NativePrefabValueDocument.IsResourceToken(after))
                {
                    foreach (var property in newObject.Properties().Where(property => property.Name != GameAssetDocumentComposer.TYPE_PROPERTY))
                    {
                        Compare(path + "/" + Escape(property.Name), oldObject[property.Name], property.Value, (stable as JObject)?[property.Name]);
                    }
                    return;
                }
                // The stored legacy value supplies stable resource identity; transient lookup tokens never become content identity.
                if (stable != null)
                    fields.Add(path, stable);
            }

            static string ComponentType(JObject component) => GameAssetDocumentComposer.CanonicalTypeName(component.Value<string>(GameAssetDocumentComposer.TYPE_PROPERTY));
            static string Escape(string segment) => segment.Replace("~", "~0").Replace("/", "~1");
        }

        private static bool Overlaps(string first, string second) => first == second || first.StartsWith(second + "/", StringComparison.Ordinal) || second.StartsWith(first + "/", StringComparison.Ordinal);
    }
}
