using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public class GameAssetContentRules
    {
        public const string FILE_NAME = "content-selection.json";

        private readonly Dictionary<string, GameAssetResourceRef> _assetPaths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GameAssetKey> _authoredBases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _folders = new(StringComparer.Ordinal);
        private readonly HashSet<string> _groups = new(StringComparer.Ordinal) { GameAssetContentRequest.BASE_GROUP };
        private readonly HashSet<GameAssetResourceRef> _resources = new();
        private readonly List<GameAssetContentRule> _assets = new();
        private readonly Dictionary<string, List<GameAssetVariantRule>> _variants = new(StringComparer.Ordinal);

        public IReadOnlyList<string> GroupNames { get; private set; }
        public IReadOnlyList<GameAssetKey> VariantTargets { get; private set; }

        private GameAssetContentRules() {}

        public static GameAssetContentRules Read(IReadOnlyList<ModPackage> modules)
        {
            if (modules == null)
                throw new ArgumentNullException(nameof(modules));

            var rules = new GameAssetContentRules();
            foreach (var module in modules.OrderBy(module => module.ModuleId, StringComparer.Ordinal))
            {
                foreach (var asset in module.Assets)
                {
                    var path = new GameAssetResourceRef(module.ModuleId, asset.RelativeJsonPath);
                    var key = GameAssetRequestKey.Normalize(asset.Key);
                    if (!rules._assetPaths.TryAdd(key, path))
                        throw new InvalidDataException($"GameAsset '{asset.Key}' has more than one declared source path.");
                    if (module.TryGetDocument(asset.Key, out var document) && GameAssetDocumentComposer.TryReadBaseKey(document, out var baseKey))
                        rules._authoredBases.Add(key, baseKey);
                }
                foreach (var file in module.ContentSnapshot.Files)
                {
                    rules._resources.Add(new GameAssetResourceRef(module.ModuleId, file.RelativePath));
                }
                if (module.Contains(FILE_NAME))
                    rules.ReadModule(module);
            }
            rules.GroupNames = Array.AsReadOnly(new[] { GameAssetContentRequest.BASE_GROUP }.Concat(rules._groups.Where(group => group != GameAssetContentRequest.BASE_GROUP).OrderBy(group => group, StringComparer.Ordinal)).ToArray());
            rules.VariantTargets = Array.AsReadOnly(rules._variants.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value[0].Key).ToArray());
            return rules;
        }

        public IReadOnlyList<GameAssetVariantDecision> SelectVariants(GameAssetKey exact, GameAssetContentRequest request, params GameAssetKey[] matchingAliases)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (request.Axes.Count == 0)
                return Array.Empty<GameAssetVariantDecision>();

            var keys = new HashSet<string>(StringComparer.Ordinal) { GameAssetRequestKey.Normalize(exact) };
            foreach (var alias in matchingAliases)
            {
                keys.Add(GameAssetRequestKey.Normalize(alias));
            }

            var candidates = new List<GameAssetVariantRule>();
            foreach (var key in keys)
            {
                if (_variants.TryGetValue(key, out var variants))
                    candidates.AddRange(variants);
            }
            var decisions = new GameAssetVariantDecision[request.Axes.Count];
            for (var index = 0; index < decisions.Length; index++)
            {
                decisions[index] = SelectAxis(exact, request, request.Axes[index], candidates);
            }
            return Array.AsReadOnly(decisions);
        }

        public GameAssetContentGroupAssignment GroupOf(GameAssetKey key, GameAssetLibraryLock library)
        {
            if (!library.TryGet(key, out var entry))
                throw new KeyNotFoundException($"The GameAsset catalog does not contain '{key}'.");
            var rules = MatchAssetRules(library);
            rules.TryGetValue(GameAssetRequestKey.Normalize(entry.ResolvedKey), out var assetRules);
            return AssignGroup(entry.ResolvedKey, assetRules);
        }

        public GameAssetContentGroupPlan SelectGroup(string group, GameAssetLibraryLock library)
            => GameAssetContentGroupPlan.Build(group, library, this);

        internal bool HasGroup(string group) => _groups.Contains(group);
        internal bool HasResource(GameAssetResourceRef resource) => _resources.Contains(resource);
        internal bool TryGetAuthoredBase(string exact, out GameAssetKey parent) => _authoredBases.TryGetValue(exact, out parent);

        internal IEnumerable<GameAssetKey> FindMissingTaggedRoots(string group, GameAssetLibraryLock library) => _assets
            .Where(rule => rule.Group == group && !library.TryGet(rule.Key, out _)).Select(rule => rule.Key)
            .OrderBy(GameAssetRequestKey.Normalize, StringComparer.Ordinal);

        internal Dictionary<string, List<GameAssetContentRule>> MatchAssetRules(GameAssetLibraryLock library)
        {
            var matched = new Dictionary<string, List<GameAssetContentRule>>(StringComparer.Ordinal);
            foreach (var rule in _assets)
            {
                if (!library.TryGet(rule.Key, out var entry))
                    continue;

                var normalized = GameAssetRequestKey.Normalize(entry.ResolvedKey);
                if (!matched.TryGetValue(normalized, out var declarations))
                {
                    declarations = new List<GameAssetContentRule>();
                    matched.Add(normalized, declarations);
                }
                declarations.Add(rule);
            }
            return matched;
        }

        internal GameAssetContentGroupAssignment AssignGroup(GameAssetKey exact, IReadOnlyList<GameAssetContentRule> rules)
        {
            var tags = rules?.Where(rule => rule.Group != null).ToArray();
            if (tags?.Length > 1)
            {
                var sources = tags.Select(rule => $"'{rule.Group}' from {rule.Source}").OrderBy(source => source, StringComparer.Ordinal);
                throw new InvalidDataException($"GameAsset '{exact}' has competing group tags {string.Join(", ", sources)}.");
            }
            if (tags?.Length == 1)
                return new GameAssetContentGroupAssignment(exact, tags[0].Group, GameAssetContentGroupOrigin.AssetTag, tags[0].Source);

            if (_assetPaths.TryGetValue(GameAssetRequestKey.Normalize(exact), out var path) && _folders.TryGetValue(path.ModuleId, out var folders))
            {
                var folder = path.RelativePath;
                for (var separator = folder.LastIndexOf('/'); separator >= 0; separator = folder.LastIndexOf('/'))
                {
                    folder = folder.Substring(0, separator);
                    if (folders.TryGetValue(folder, out var group))
                        return new GameAssetContentGroupAssignment(exact, group, GameAssetContentGroupOrigin.Folder, $"{path.ModuleId}:{folder}");
                }
            }

            return new GameAssetContentGroupAssignment(exact, GameAssetContentRequest.BASE_GROUP, GameAssetContentGroupOrigin.Base, null);
        }

        private static GameAssetVariantDecision SelectAxis(GameAssetKey exact, GameAssetContentRequest request, GameAssetVariantAxis axis, List<GameAssetVariantRule> candidates)
        {
            for (var index = 0; index < axis.Values.Count; index++)
            {
                var value = axis.Values[index];
                var matches = candidates.Where(candidate => candidate.Axis == axis.Name && candidate.Value == value).ToArray();
                if (matches.Length > 1)
                {
                    var sources = matches.Select(match => $"{match.Source} [{match.Key}]").OrderBy(source => source, StringComparer.Ordinal);
                    throw new InvalidDataException($"GameAsset '{exact}' in profile '{request.Profile}' has competing variants for '{axis.Name}={value}' in chain '{string.Join(" -> ", axis.Values)}' from {string.Join(", ", sources)}.");
                }
                if (matches.Length == 1)
                    return new GameAssetVariantDecision(exact, request.Profile, axis, index, matches[0].Source, matches[0].Overrides);
            }
            return new GameAssetVariantDecision(exact, request.Profile, axis, -1, null, null);
        }

        private void ReadModule(ModPackage module)
        {
            var file = new GameAssetResourceRef(module.ModuleId, FILE_NAME);
            GameAssetContentRulesDocument document;
            try
            {
                var json = JObject.Parse(module.ReadAllText(file), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                document = json.ToObject<GameAssetContentRulesDocument>(JsonSerializer.Create(GameAssetJson.DataSettings));
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"GameAsset content rules '{file}' contain invalid JSON.", exception);
            }

            var folders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var folder in document.Folders ?? Array.Empty<GameAssetContentFolderRule>())
            {
                if (folder == null)
                    throw new InvalidDataException($"GameAsset content rules '{file}' contain an empty folder rule.");
                var path = GameAssetModuleContentScanner.RequireCanonicalRelativePath(folder.Folder);
                var group = GameAssetContentRequest.RequireName(folder.Group, $"folder group in '{file}'");
                if (!folders.TryAdd(path, group))
                    throw new InvalidDataException($"GameAsset content rules '{file}' declare folder '{path}' twice.");
                _groups.Add(group);
            }
            _folders.Add(module.ModuleId, folders);

            foreach (var asset in document.Assets ?? Array.Empty<GameAssetContentRule>())
            {
                if (asset == null || !HasKey(asset.Key))
                    throw new InvalidDataException($"GameAsset content rules '{file}' contain an asset rule without a module, type or key.");
                asset.Source = file.ToString();
                if (asset.Group != null)
                    _groups.Add(GameAssetContentRequest.RequireName(asset.Group, $"asset group for '{asset.Key}' in '{file}'"));
                ValidateDependencies(asset.RequiredDefinitions, asset.Key, file);
                ValidateDependencies(asset.PresentationDefinitions, asset.Key, file);
                CompleteResources(asset.RequiredResources, file);
                CompleteResources(asset.PresentationResources, file);
                _assets.Add(asset);
            }

            foreach (var variant in document.Variants ?? Array.Empty<GameAssetVariantRule>())
            {
                if (variant == null || !HasKey(variant.Key) || variant.Overrides == null)
                    throw new InvalidDataException($"GameAsset content rules '{file}' contain a variant without a complete key or sparse overrides.");
                GameAssetContentRequest.RequireName(variant.Axis, $"variant axis for '{variant.Key}' in '{file}'");
                GameAssetContentRequest.RequireName(variant.Value, $"variant value for '{variant.Key}' in '{file}'");
                variant.Source = file.ToString();
                var normalized = GameAssetRequestKey.Normalize(variant.Key);
                if (!_variants.TryGetValue(normalized, out var variants))
                {
                    variants = new List<GameAssetVariantRule>();
                    _variants.Add(normalized, variants);
                }
                variants.Add(variant);
            }
        }

        private static void CompleteResources(GameAssetResourceRef[] resources, GameAssetResourceRef source)
        {
            if (resources == null)
                return;
            for (var index = 0; index < resources.Length; index++)
            {
                var resource = resources[index];
                var module = string.IsNullOrEmpty(resource.ModuleId) ? source.ModuleId : resource.ModuleId;
                resources[index] = new GameAssetResourceRef(GameAssetModuleContentScanner.RequireCanonicalModuleId(module), resource.RelativePath);
            }
        }

        private static void ValidateDependencies(GameAssetKey[] dependencies, GameAssetKey owner, GameAssetResourceRef source)
        {
            if (dependencies?.Any(key => !HasKey(key)) == true)
                throw new InvalidDataException($"GameAsset '{owner}' in '{source}' has a dependency without a complete module, type or key.");
        }

        internal static bool HasKey(GameAssetKey key) => !string.IsNullOrWhiteSpace(key.Mod) && !string.IsNullOrWhiteSpace(key.Type) && !string.IsNullOrWhiteSpace(key.Key);
    }

    [Serializable, Preserve]
    public class GameAssetContentRulesDocument
    {
        public GameAssetContentFolderRule[] Folders;
        public GameAssetContentRule[] Assets;
        public GameAssetVariantRule[] Variants;
    }

    [Serializable, Preserve]
    public class GameAssetContentFolderRule
    {
        public string Folder;
        public string Group;
    }

    [Serializable, Preserve]
    public class GameAssetContentRule
    {
        public GameAssetKey Key;
        public string Group;
        public GameAssetKey[] RequiredDefinitions;
        public GameAssetKey[] PresentationDefinitions;
        public GameAssetResourceRef[] RequiredResources;
        public GameAssetResourceRef[] PresentationResources;
        [JsonIgnore] public string Source;
    }

    [Serializable, Preserve]
    public class GameAssetVariantRule
    {
        public GameAssetKey Key;
        public string Axis;
        public string Value;
        public JObject Overrides;
        [JsonIgnore] public string Source;
    }
}
