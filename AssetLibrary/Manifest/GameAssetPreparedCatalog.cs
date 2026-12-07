using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DingoGameObjectsCMS.AssetLibrary
{
    // A prepared catalog retains only immutable resolution metadata. Resource reads belong to the environment.
    public class GameAssetPreparedCatalog
    {
        private readonly IReadOnlyDictionary<string, GameAssetContentGroupPlan> _groups;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<GameAssetVariantDecision>> _variants;

        public GameAssetContentRequest Request { get; }
        public GameAssetTextCatalog Texts { get; }
        public string RequiredContentHash { get; }
        public IReadOnlyDictionary<string, GameAssetContentGroupPlan> Groups => _groups;

        internal GameAssetPreparedCatalog(GameAssetLibraryLock library, IReadOnlyList<ModPackage> modules, GameAssetContentRules rules, GameAssetContentRequest request, IDictionary<string, IReadOnlyList<GameAssetVariantDecision>> variants, GameAssetTextCatalog texts)
        {
            Request = request;
            Texts = texts;
            var groups = new Dictionary<string, GameAssetContentGroupPlan>(StringComparer.Ordinal);
            foreach (var group in rules.GroupNames.Concat(request.Groups).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
            {
                groups.Add(group, rules.SelectGroup(group, library));
            }
            _groups = new ReadOnlyDictionary<string, GameAssetContentGroupPlan>(groups);
            var variantsByRequest = new Dictionary<string, IReadOnlyList<GameAssetVariantDecision>>(StringComparer.Ordinal);
            foreach (var entry in library.Entries)
            {
                if (variants.TryGetValue(GameAssetRequestKey.Normalize(entry.Value.ResolvedKey), out var resolved))
                    variantsByRequest.Add(entry.Key, resolved);
            }
            _variants = new ReadOnlyDictionary<string, IReadOnlyList<GameAssetVariantDecision>>(variantsByRequest);
            RequiredContentHash = CalculateRequiredHash(library, modules);
        }

        public GameAssetContentGroupPlan GetGroup(string group)
        {
            if (_groups.TryGetValue(group ?? string.Empty, out var plan))
                return plan;
            throw new KeyNotFoundException($"Content group '{group}' is absent from profile '{Request.Profile}'.");
        }

        public IReadOnlyList<GameAssetVariantDecision> DescribeVariants(GameAssetKey key) =>
            _variants.TryGetValue(GameAssetRequestKey.Normalize(key), out var decisions) ? decisions : Array.Empty<GameAssetVariantDecision>();

        internal void WriteRequest(CanonicalPatchBinaryWriter writer)
        {
            writer.WriteString(Request.Profile);
            writer.WriteInt32(Request.Groups.Count);
            foreach (var group in Request.Groups.OrderBy(group => group, StringComparer.Ordinal))
            {
                writer.WriteString(group);
            }
            writer.WriteInt32(Request.Axes.Count);
            foreach (var axis in Request.Axes)
            {
                writer.WriteString(axis.Name);
                writer.WriteInt32(axis.Values.Count);
                foreach (var value in axis.Values)
                {
                    writer.WriteString(value);
                }
            }
        }

        private string CalculateRequiredHash(GameAssetLibraryLock library, IReadOnlyList<ModPackage> modules)
        {
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteUInt32(1);
            WriteRequest(writer);
            var plans = Request.Groups.Select(GetGroup).ToArray();
            var definitions = plans.SelectMany(plan => plan.Definitions).Select(GameAssetRequestKey.Normalize).ToHashSet(StringComparer.Ordinal);
            writer.WriteInt32(definitions.Count);
            var nativeDocument = new NativePrefabValueDocument();
            if (library.TryGetMod(PrefabGameAssetDefinitions.MOD, out var nativeModule))
                writer.WriteString(nativeModule.ContentHash);
            else
                writer.WriteString(string.Empty);
            foreach (var key in definitions.OrderBy(value => value, StringComparer.Ordinal))
            {
                var definition = (GameAsset)library.Entries[key].ResolvedAsset;
                var document = definition.Key.Mod == PrefabGameAssetDefinitions.MOD
                    ? nativeDocument.Capture(definition.Components)
                    : JObject.Parse(definition.ToJson(false));
                writer.WriteString(key);
                writer.WriteString(GameAssetDocumentComposer.CanonicalizeToken(document).ToString(Formatting.None));
            }
            var requiredEntries = library.Entries.Where(entry => definitions.Contains(GameAssetRequestKey.Normalize(entry.Value.ResolvedKey))).OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray();
            writer.WriteInt32(requiredEntries.Length);
            foreach (var (request, entry) in requiredEntries)
            {
                writer.WriteString(request);
                writer.WriteString(GameAssetRequestKey.Normalize(entry.ResolvedKey));
                writer.WriteHash128(entry.ResolvedGuid);
                writer.WriteString(entry.MaterializedContentHash);
            }

            var modulesById = modules.ToDictionary(module => module.ModuleId, StringComparer.Ordinal);
            var resources = plans.SelectMany(plan => plan.RequiredResources).Distinct().OrderBy(resource => resource.ModuleId, StringComparer.Ordinal).ThenBy(resource => resource.RelativePath, StringComparer.Ordinal).ToArray();
            writer.WriteInt32(resources.Length);
            foreach (var resource in resources)
            {
                writer.WriteString(resource.ModuleId);
                writer.WriteString(resource.RelativePath);
                if (!modulesById.TryGetValue(resource.ModuleId, out var module))
                    throw new InvalidDataException($"Required resource '{resource}' names an unmounted module.");
                writer.WriteString(module.RequireFile(resource).Sha256);
            }

            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(writer.ToArray())).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
