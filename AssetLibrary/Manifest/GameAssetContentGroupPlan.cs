using System;
using System.Collections.Generic;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.RuntimeObjects;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public enum GameAssetContentGroupOrigin
    {
        Base,
        Folder,
        AssetTag,
    }

    public readonly struct GameAssetContentGroupAssignment
    {
        public readonly GameAssetKey Key;
        public readonly string Group;
        public readonly GameAssetContentGroupOrigin Origin;
        public readonly string Source;

        public GameAssetContentGroupAssignment(GameAssetKey key, string group, GameAssetContentGroupOrigin origin, string source)
        {
            Key = key;
            Group = group;
            Origin = origin;
            Source = source;
        }
    }

    public class GameAssetContentDependencyIssue
    {
        public readonly string Group;
        public readonly GameAssetKey Root;
        public readonly IReadOnlyList<string> Path;
        public readonly bool IsRequired;
        public readonly string Reason;

        internal GameAssetContentDependencyIssue(string group, GameAssetKey root, IEnumerable<string> path, bool isRequired, string reason)
        {
            Group = group;
            Root = root;
            Path = Array.AsReadOnly(path.ToArray());
            IsRequired = isRequired;
            Reason = reason;
        }

        public override string ToString()
        {
            var path = Path.Count == 0 ? "" : $" via {string.Join(" -> ", Path)}";
            return $"GameAsset group '{Group}'{path}: {Reason}";
        }
    }

    public class GameAssetContentGroupPlan
    {
        public readonly string Group;
        public readonly IReadOnlyList<GameAssetContentGroupAssignment> Roots;
        public readonly IReadOnlyList<GameAssetKey> Definitions;
        public readonly IReadOnlyList<GameAssetKey> PresentationDefinitions;
        public readonly IReadOnlyList<GameAssetResourceRef> RequiredResources;
        public readonly IReadOnlyList<GameAssetResourceRef> PresentationResources;
        public readonly IReadOnlyList<GameAssetContentDependencyIssue> Issues;

        private readonly Dictionary<GameAssetResourceRef, GameAssetContentResourceOrigin[]> _resourceOrigins;

        public bool IsReady { get; }

        internal GameAssetContentGroupPlan(string group, GameAssetContentGroupAssignment[] roots, GameAssetContentGroupTraversal traversal)
        {
            Group = group;
            Roots = Array.AsReadOnly(roots);
            Definitions = Order(traversal.RequiredDefinitions.Values);
            PresentationDefinitions = Order(traversal.PresentationDefinitions.Where(pair => !traversal.RequiredDefinitions.ContainsKey(pair.Key)).Select(pair => pair.Value));
            RequiredResources = Order(traversal.RequiredResources);
            PresentationResources = Order(traversal.PresentationResources.Except(traversal.RequiredResources));
            Issues = Array.AsReadOnly(traversal.Issues.ToArray());
            _resourceOrigins = traversal.ResourceOrigins.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
            IsReady = !Issues.Any(issue => issue.IsRequired);
        }

        internal IReadOnlyList<GameAssetContentDependencyIssue> DescribeResourceFailure(GameAssetResourceRef resource, bool includePresentation, string reason)
        {
            var issues = _resourceOrigins[resource].Where(origin => origin.Required || includePresentation)
                .Select(origin => new GameAssetContentDependencyIssue(Group, origin.Root, GameAssetContentDependencyPath.To(origin.Path, resource.ToString()), origin.Required, reason));
            return Array.AsReadOnly(issues.ToArray());
        }

        internal static GameAssetContentGroupPlan Build(string group, GameAssetLibraryLock library, GameAssetContentRules rules)
        {
            GameAssetContentRequest.RequireName(group, "group");
            if (library == null)
                throw new ArgumentNullException(nameof(library));

            var declarations = rules.MatchAssetRules(library);
            var traversal = new GameAssetContentGroupTraversal(group, library, rules, declarations);
            if (!rules.HasGroup(group))
            {
                traversal.Issues.Add(new GameAssetContentDependencyIssue(group, default, Array.Empty<string>(), true, "No content group is declared with this name."));
                return new GameAssetContentGroupPlan(group, Array.Empty<GameAssetContentGroupAssignment>(), traversal);
            }

            var roots = library.Entries.Values.Select(entry => entry.ResolvedKey)
                .GroupBy(GameAssetRequestKey.Normalize, StringComparer.Ordinal).OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry =>
                {
                    declarations.TryGetValue(entry.Key, out var exactRules);
                    return rules.AssignGroup(entry.First(), exactRules);
                })
                .Where(assignment => assignment.Group == group)
                .ToArray();
            foreach (var root in roots)
            {
                traversal.AddRoot(root.Key);
            }
            foreach (var missing in rules.FindMissingTaggedRoots(group, library))
            {
                traversal.Issues.Add(new GameAssetContentDependencyIssue(group, missing, new[] { missing.ToString() }, true, "No mounted module resolves this tagged root."));
            }
            return new GameAssetContentGroupPlan(group, roots, traversal);
        }

        private static IReadOnlyList<GameAssetKey> Order(IEnumerable<GameAssetKey> keys)
            => Array.AsReadOnly(keys.OrderBy(GameAssetRequestKey.Normalize, StringComparer.Ordinal).ToArray());

        private static IReadOnlyList<GameAssetResourceRef> Order(IEnumerable<GameAssetResourceRef> resources)
            => Array.AsReadOnly(resources.OrderBy(resource => resource.ModuleId, StringComparer.Ordinal).ThenBy(resource => resource.RelativePath, StringComparer.Ordinal).ToArray());
    }

    internal class GameAssetContentGroupTraversal
    {
        private readonly string _group;
        private readonly GameAssetLibraryLock _library;
        private readonly GameAssetContentRules _rules;
        private readonly Dictionary<string, List<GameAssetContentRule>> _declarations;
        private readonly HashSet<(string Key, bool Required)> _visited = new();
        private readonly Queue<GameAssetContentDependencyStep> _pending = new();

        public readonly Dictionary<string, GameAssetKey> RequiredDefinitions = new(StringComparer.Ordinal);
        public readonly Dictionary<string, GameAssetKey> PresentationDefinitions = new(StringComparer.Ordinal);
        public readonly HashSet<GameAssetResourceRef> RequiredResources = new();
        public readonly HashSet<GameAssetResourceRef> PresentationResources = new();
        public readonly Dictionary<GameAssetResourceRef, List<GameAssetContentResourceOrigin>> ResourceOrigins = new();
        public readonly List<GameAssetContentDependencyIssue> Issues = new();

        public GameAssetContentGroupTraversal(string group, GameAssetLibraryLock library, GameAssetContentRules rules, Dictionary<string, List<GameAssetContentRule>> declarations)
        {
            _group = group;
            _library = library;
            _rules = rules;
            _declarations = declarations;
        }

        public void AddRoot(GameAssetKey root)
        {
            _visited.Clear();
            _pending.Enqueue(new GameAssetContentDependencyStep(root, true, null));
            while (_pending.TryDequeue(out var step))
            {
                Visit(root, step);
            }
        }

        private void Visit(GameAssetKey root, GameAssetContentDependencyStep step)
        {
            if (!_library.TryGet(step.Key, out var entry))
            {
                AddMissing(root, step.Key.ToString(), step.Required, step.Parent, "No mounted module resolves this definition.");
                return;
            }

            var exact = entry.ResolvedKey;
            var normalized = GameAssetRequestKey.Normalize(exact);
            if (!_visited.Add((normalized, step.Required)))
                return;

            var definitions = step.Required ? RequiredDefinitions : PresentationDefinitions;
            definitions[normalized] = exact;
            var path = new GameAssetContentDependencyPath(exact.ToString(), step.Parent);
            if (_rules.TryGetAuthoredBase(normalized, out var baseKey))
                _pending.Enqueue(new GameAssetContentDependencyStep(baseKey, step.Required, path));
            if (entry.ResolvedAsset is GameAsset asset)
            {
                if (GameAssetContentRules.HasKey(asset.SourceAssetKey) && _library.TryGet(asset.SourceAssetKey, out _))
                    _pending.Enqueue(new GameAssetContentDependencyStep(asset.SourceAssetKey, step.Required, path));
            }
            if (_declarations.TryGetValue(normalized, out var declarations))
            {
                EnqueueAssets(declarations.SelectMany(rule => rule.RequiredDefinitions ?? Array.Empty<GameAssetKey>()), step.Required, path);
                EnqueueAssets(declarations.SelectMany(rule => rule.PresentationDefinitions ?? Array.Empty<GameAssetKey>()), false, path);
                VisitResources(root, declarations.SelectMany(rule => rule.RequiredResources ?? Array.Empty<GameAssetResourceRef>()), step.Required, path);
                VisitResources(root, declarations.SelectMany(rule => rule.PresentationResources ?? Array.Empty<GameAssetResourceRef>()), false, path);
            }
        }

        private void EnqueueAssets(IEnumerable<GameAssetKey> requested, bool required, GameAssetContentDependencyPath parent)
        {
            foreach (var key in requested.GroupBy(GameAssetRequestKey.Normalize, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                _pending.Enqueue(new GameAssetContentDependencyStep(key.First(), required, parent));
            }
        }

        private void VisitResources(GameAssetKey root, IEnumerable<GameAssetResourceRef> resources, bool required, GameAssetContentDependencyPath parent)
        {
            var selected = required ? RequiredResources : PresentationResources;
            foreach (var resource in resources.Distinct().OrderBy(resource => resource.ModuleId, StringComparer.Ordinal).ThenBy(resource => resource.RelativePath, StringComparer.Ordinal))
            {
                if (!_rules.HasResource(resource))
                {
                    AddMissing(root, resource.ToString(), required, parent, "The selected module has no such resource.");
                    continue;
                }

                selected.Add(resource);
                if (!ResourceOrigins.TryGetValue(resource, out var origins))
                {
                    origins = new List<GameAssetContentResourceOrigin>();
                    ResourceOrigins.Add(resource, origins);
                }
                origins.Add(new GameAssetContentResourceOrigin(root, required, parent));
            }
        }

        private void AddMissing(GameAssetKey root, string terminal, bool required, GameAssetContentDependencyPath parent, string reason)
        {
            Issues.Add(new GameAssetContentDependencyIssue(_group, root, GameAssetContentDependencyPath.To(parent, terminal), required, reason));
        }
    }

    internal readonly struct GameAssetContentResourceOrigin
    {
        public readonly GameAssetKey Root;
        public readonly bool Required;
        public readonly GameAssetContentDependencyPath Path;

        public GameAssetContentResourceOrigin(GameAssetKey root, bool required, GameAssetContentDependencyPath path)
        {
            Root = root;
            Required = required;
            Path = path;
        }
    }

    internal readonly struct GameAssetContentDependencyStep
    {
        public readonly GameAssetKey Key;
        public readonly bool Required;
        public readonly GameAssetContentDependencyPath Parent;

        public GameAssetContentDependencyStep(GameAssetKey key, bool required, GameAssetContentDependencyPath parent)
        {
            Key = key;
            Required = required;
            Parent = parent;
        }
    }

    internal class GameAssetContentDependencyPath
    {
        public readonly string Key;
        public readonly GameAssetContentDependencyPath Parent;

        public GameAssetContentDependencyPath(string key, GameAssetContentDependencyPath parent)
        {
            Key = key;
            Parent = parent;
        }

        public static IEnumerable<string> To(GameAssetContentDependencyPath parent, string terminal)
        {
            var path = new Stack<string>();
            path.Push(terminal);
            for (var node = parent; node != null; node = node.Parent)
            {
                path.Push(node.Key);
            }
            return path;
        }
    }
}
