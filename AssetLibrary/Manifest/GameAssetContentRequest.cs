using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DingoGameObjectsCMS.AssetLibrary
{
    public class GameAssetContentRequest
    {
        public const string BASE_GROUP = "Base";

        public string Profile { get; }
        public IReadOnlyList<string> Groups { get; }
        public IReadOnlyList<GameAssetVariantAxis> Axes { get; }

        public GameAssetContentRequest(string profile = "default", IEnumerable<string> requestedGroups = null, IEnumerable<GameAssetVariantAxis> axes = null)
        {
            Profile = RequireName(profile, "profile");
            Groups = Array.AsReadOnly(new[] { BASE_GROUP }.Concat(requestedGroups ?? Array.Empty<string>()).Select(group => RequireName(group, "group")).Distinct(StringComparer.Ordinal).ToArray());
            var orderedAxes = axes?.ToArray() ?? Array.Empty<GameAssetVariantAxis>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var axis in orderedAxes)
            {
                if (axis == null || !names.Add(axis.Name))
                    throw new InvalidDataException($"GameAsset profile '{Profile}' has a missing or duplicate variant axis '{axis?.Name}'.");
            }
            Axes = Array.AsReadOnly(orderedAxes);
        }

        internal static string RequireName(string value, string subject)
        {
            if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
                throw new InvalidDataException($"GameAsset content {subject} requires a non-empty name with no surrounding whitespace.");
            return value;
        }
    }

    public class GameAssetVariantAxis
    {
        public string Name { get; }
        public string ActiveValue => Values[0];
        public IReadOnlyList<string> Values { get; }

        public GameAssetVariantAxis(string name, string activeValue, IEnumerable<string> fallback = null)
        {
            Name = GameAssetContentRequest.RequireName(name, "variant axis");
            var values = new[] { activeValue }.Concat(fallback ?? Array.Empty<string>()).ToArray();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                GameAssetContentRequest.RequireName(value, $"value for variant axis '{Name}'");
                if (!visited.Add(value))
                    throw new InvalidDataException($"GameAsset variant axis '{Name}' repeats '{value}' in fallback chain '{string.Join(" -> ", values)}'.");
            }
            Values = Array.AsReadOnly(values);
        }
    }
}
