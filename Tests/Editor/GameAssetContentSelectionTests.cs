using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class GameAssetContentSelectionTests
    {
        [Test]
        public void GroupsUseNearestFolderExplicitTagAndOneTransitiveResourceIdentity()
        {
            var unmarked = Key("unmarked");
            var hall = Key("hall");
            var hallSide = Key("hall-side");
            var tagged = Key("tagged");
            var shared = Key("shared");
            var sharedResource = Resource("shared.bin");
            var workshopResource = Resource("workshop.bin");
            var rules = ReadRules(new GameAssetContentRulesDocument
            {
                Folders = new[]
                {
                    new GameAssetContentFolderRule { Folder = "rooms", Group = "Workshop" },
                    new GameAssetContentFolderRule { Folder = "rooms/hall", Group = "Hall" },
                },
                Assets = new[]
                {
                    new GameAssetContentRule { Key = hall, RequiredDefinitions = new[] { hallSide, shared } },
                    new GameAssetContentRule { Key = hallSide, RequiredDefinitions = new[] { shared } },
                    new GameAssetContentRule { Key = shared, RequiredDefinitions = new[] { shared }, RequiredResources = new[] { sharedResource } },
                    new GameAssetContentRule { Key = tagged, Group = "Workshop", RequiredResources = new[] { workshopResource } },
                },
            }, new[] { sharedResource, workshopResource }, (unmarked, "unmarked.json"), (hall, "rooms/hall/main.json"),
                (hallSide, "rooms/hall/recess/side.json"), (tagged, "rooms/hall/tagged.json"), (shared, "shared.json"));
            var library = MakeLibrary(unmarked, hall, hallSide, shared, tagged);

            Assert.That(rules.GroupNames, Is.EqualTo(new[] { "Base", "Hall", "Workshop" }));
            Assert.That(rules.GroupOf(unmarked, library).Origin, Is.EqualTo(GameAssetContentGroupOrigin.Base));
            Assert.That(rules.GroupOf(hallSide, library).Source, Is.EqualTo("base:rooms/hall"));
            Assert.That(rules.GroupOf(tagged, library).Origin, Is.EqualTo(GameAssetContentGroupOrigin.AssetTag));

            var plan = rules.SelectGroup("Hall", library);
            Assert.That(plan.IsReady, Is.True);
            Assert.That(plan.Roots.Select(root => root.Key), Is.EquivalentTo(new[] { hall, hallSide }));
            Assert.That(plan.Definitions, Is.EquivalentTo(new[] { hall, hallSide, shared }));
            Assert.That(plan.RequiredResources, Is.EqualTo(new[] { sharedResource }));
            Assert.That(rules.SelectGroup("Workshop", library).RequiredResources, Is.EqualTo(new[] { workshopResource }));
        }

        [Test]
        public void MissingRequiredDependencyReportsRootAndPathWithoutInvalidatingOtherGroups()
        {
            var root = Key("root");
            var link = Key("link");
            var missing = Key("unmounted");
            var healthy = Key("healthy");
            var art = Resource("not-installed.png");
            var rules = ReadRules(new GameAssetContentRulesDocument
            {
                Assets = new[]
                {
                    new GameAssetContentRule { Key = root, Group = "Hall", RequiredDefinitions = new[] { link } },
                    new GameAssetContentRule { Key = link, Group = "Hall", RequiredDefinitions = new[] { missing } },
                    new GameAssetContentRule { Key = healthy, PresentationResources = new[] { art } },
                },
            }, Array.Empty<GameAssetResourceRef>(), (root, "root.json"), (link, "link.json"), (healthy, "healthy.json"));
            var library = MakeLibrary(root, link, healthy);

            var hall = rules.SelectGroup("Hall", library);
            Assert.That(hall.IsReady, Is.False);
            var traced = hall.Issues.Single(issue => issue.Root == root);
            Assert.That(traced.Group, Is.EqualTo("Hall"));
            Assert.That(traced.IsRequired, Is.True);
            Assert.That(traced.Path, Is.EqualTo(new[] { root.ToString(), link.ToString(), missing.ToString() }));

            var basePlan = rules.SelectGroup("Base", library);
            Assert.That(basePlan.IsReady, Is.True);
            Assert.That(basePlan.Issues.Single().IsRequired, Is.False);
            Assert.That(basePlan.Issues.Single().Path, Is.EqualTo(new[] { healthy.ToString(), art.ToString() }));
        }

        [Test]
        public void AuthoredPrefabBaseRemainsInGroupAfterItsDirectiveIsComposedAway()
        {
            var derived = Key("derived");
            var parent = Key("parent");
            var inheritedResource = Resource("parent.bin");
            var rules = ReadRulesWithDocuments(new GameAssetContentRulesDocument
            {
                Assets = new[]
                {
                    new GameAssetContentRule { Key = derived, Group = "Hall" },
                    new GameAssetContentRule { Key = parent, Group = "Other", RequiredResources = new[] { inheritedResource } },
                },
            }, new[] { inheritedResource }, new Dictionary<GameAssetKey, JObject> { [derived] = new JObject { ["Prefab"] = new JObject { ["Base"] = JObject.FromObject(parent) } } },
                (derived, "derived.json"), (parent, "parent.json"));

            var plan = rules.SelectGroup("Hall", MakeLibrary(derived, parent));

            Assert.That(plan.Roots.Select(root => root.Key), Is.EqualTo(new[] { derived }));
            Assert.That(plan.Definitions, Is.EquivalentTo(new[] { derived, parent }));
            Assert.That(plan.RequiredResources, Is.EqualTo(new[] { inheritedResource }));
        }

        [Test]
        public void ExactFallbackAndBaseComposeIndependentlyAcrossAxes()
        {
            var item = Key("item");
            var variants = new[]
            {
                MakeVariant(item, "language", "en", "/0/Label", "fallback"),
                MakeVariant(item, "quality", "high", "/0/Quality", "enhanced"),
                MakeVariant(item, "language", "ru", "/0/Label", "exact"),
            };
            variants[1].Overrides["RemovedComponents"] = new JArray("test.decorative");
            var standard = ReadRules(new GameAssetContentRulesDocument { Variants = variants }, Array.Empty<GameAssetResourceRef>());
            var reordered = ReadRules(new GameAssetContentRulesDocument { Variants = variants.Reverse().ToArray() }, Array.Empty<GameAssetResourceRef>());
            var exact = new GameAssetContentRequest("exact", axes: new[] { new GameAssetVariantAxis("language", "ru", new[] { "en" }), new GameAssetVariantAxis("quality", "high") });
            var fallback = new GameAssetContentRequest("fallback", axes: new[] { new GameAssetVariantAxis("language", "es", new[] { "en" }) });
            var baseOnly = new GameAssetContentRequest("base", axes: new[] { new GameAssetVariantAxis("language", "es") });
            var source = JObject.Parse(@"{""Components"":[{""$type"":""test.primary"",""Label"":""base"",""Quality"":""standard"",""Dependency"":""shared""},{""$type"":""test.decorative""}]}");

            var decisions = standard.SelectVariants(item, exact);
            Assert.That(decisions.Select(decision => decision.Axis), Is.EqualTo(new[] { "language", "quality" }));
            Assert.That(decisions[0].Profile, Is.EqualTo("exact"));
            Assert.That(decisions[0].Chain, Is.EqualTo(new[] { "ru", "en" }));
            Assert.That(decisions[0].Source, Is.EqualTo("base:content-selection.json"));
            decisions[0].CopyOverrides().OverrideFields["/0/Label"] = "mutated copy";
            var exactResult = Apply(source, decisions);
            Assert.That(exactResult.SelectToken("Components[0].Label")?.Value<string>(), Is.EqualTo("exact"));
            Assert.That(exactResult.SelectToken("Components[0].Quality")?.Value<string>(), Is.EqualTo("enhanced"));
            Assert.That(exactResult.SelectToken("Components[0].Dependency")?.Value<string>(), Is.EqualTo("shared"));
            Assert.That(((JArray)exactResult["Components"]).Count, Is.EqualTo(1));
            Assert.That(((JArray)source["Components"]).Count, Is.EqualTo(2));
            Assert.That(JToken.DeepEquals(exactResult, Apply(source, reordered.SelectVariants(item, exact))), Is.True);

            var next = standard.SelectVariants(item, fallback);
            Assert.That(next.Single().FallbackIndex, Is.EqualTo(1));
            Assert.That(Apply(source, next).SelectToken("Components[0].Label")?.Value<string>(), Is.EqualTo("fallback"));
            Assert.That(standard.SelectVariants(item, baseOnly).Single().FallbackIndex, Is.EqualTo(-1));
            Assert.That(JToken.DeepEquals(source, Apply(source, standard.SelectVariants(item, baseOnly))), Is.True);
        }

        [Test]
        public void CyclicFallbackAndCompetingVariantAreDiagnosable()
        {
            var item = Key("item");
            var failure = Assert.Throws<InvalidDataException>(() => new GameAssetVariantAxis("language", "ru", new[] { "en", "ru" }));
            Assert.That(failure.Message, Does.Contain("ru -> en -> ru"));

            var rules = ReadRules(new GameAssetContentRulesDocument
            {
                Variants = new[]
                {
                    MakeVariant(item, "language", "ru", "/0/Label", "one"),
                    MakeVariant(item, "language", "ru", "/0/Label", "two"),
                },
            }, Array.Empty<GameAssetResourceRef>());
            var request = new GameAssetContentRequest("technical", axes: new[] { new GameAssetVariantAxis("language", "ru") });
            failure = Assert.Throws<InvalidDataException>(() => rules.SelectVariants(item, request));
            Assert.That(failure.Message, Does.Contain(item.ToString()).And.Contain("technical").And.Contain("language=ru"));
        }

        private static JObject Apply(JObject source, IEnumerable<GameAssetVariantDecision> decisions)
        {
            foreach (var decision in decisions)
            {
                source = GameAssetDocumentComposer.ApplyOverrides(decision.Key, source, decision.CopyOverrides());
            }
            return source;
        }

        private static GameAssetVariantRule MakeVariant(GameAssetKey key, string axis, string value, string path, string replacement)
            => new() { Key = key, Axis = axis, Value = value, Overrides = new JObject { ["OverrideFields"] = new JObject { [path] = replacement } } };

        private static GameAssetContentRules ReadRules(GameAssetContentRulesDocument rules, IEnumerable<GameAssetResourceRef> resources, params (GameAssetKey Key, string Path)[] assets)
            => ReadRulesWithDocuments(rules, resources, new Dictionary<GameAssetKey, JObject>(), assets);

        private static GameAssetContentRules ReadRulesWithDocuments(GameAssetContentRulesDocument rules, IEnumerable<GameAssetResourceRef> resources, Dictionary<GameAssetKey, JObject> documents, params (GameAssetKey Key, string Path)[] assets)
        {
            var manifest = new ModManifest { Mod = "base" };
            var files = new List<GameAssetModuleContentFile>
            {
                new(GameAssetContentRules.FILE_NAME, "json", Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(rules))),
            };
            foreach (var asset in assets)
            {
                manifest.Assets.Add(new ModManifestEntry { Key = asset.Key, GUID = Hash128.Compute(asset.Key.ToString()), RelativeJsonPath = asset.Path });
                var json = documents.TryGetValue(asset.Key, out var document) ? document.ToString() : "{}";
                files.Add(new GameAssetModuleContentFile(asset.Path, "gameAsset", Encoding.UTF8.GetBytes(json)));
            }
            foreach (var resource in resources)
            {
                files.Add(new GameAssetModuleContentFile(resource.RelativePath, "metadata", new byte[] { 1 }));
            }
            using var snapshot = new GameAssetModuleContentSnapshot("test-asset-content", "base", manifest, files);
            var package = new ModPackage(snapshot);
            try
            {
                return GameAssetContentRules.Read(new[] { package });
            }
            finally
            {
                package.ReleaseRuntimeAssets();
            }
        }

        private static GameAssetLibraryLock MakeLibrary(params GameAssetKey[] keys)
        {
            var library = new GameAssetLibraryLock();
            foreach (var key in keys)
            {
                library.Set(key, new GameAssetLibraryLockEntry(key, Hash128.Compute(key.ToString()), key.ToString()));
            }
            return library.Seal();
        }

        private static GameAssetKey Key(string name) => new("base", "definitions", name, "1.0.0");
        private static GameAssetResourceRef Resource(string path) => new("base", path);
    }
}
