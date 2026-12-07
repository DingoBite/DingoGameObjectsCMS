#if NEWTONSOFT_EXISTS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve]
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    [ContentTypeName("tests.discovery-resource", FormerNames = new[] { nameof(DiscoveryResourceFixture_GAC) })]
    public class DiscoveryResourceFixture_GAC : GameAssetComponent
    {
        public GameAssetResourceRef Sprite;
    }

    public class GameAssetComposedResourceDiscoveryTests
    {
        private const string MODULE = "base";
        private const string BASE_SPRITE = "gameplay_sprites/plain.png";
        private const string VARIANT_SPRITE = "gameplay_sprites/variant.png";
        private const string UNKNOWN_SPRITE = "gameplay_sprites/unknown.png";
        private const string UNKNOWN_TYPE = "fixtures.unknown";
        private const string UNKNOWN_ARRAY_SELECTOR = "/tests.discovery-resource/Items/" + UNKNOWN_TYPE + "/Value";

        private static readonly GameAssetKey PLAIN = new(MODULE, "static", "plain", "1.0.0");
        private static readonly GameAssetKey VARIANT = new(MODULE, "static", "variant", "1.0.0");
        private static readonly GameAssetKey UNKNOWN = new(MODULE, "static", "unknown", "1.0.0");

        private string _root;
        private IDisposable _catalogScope;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(
                Path.GetTempPath(),
                $"{nameof(GameAssetComposedResourceDiscoveryTests)}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            _catalogScope = ContentTypeCatalogTestScope.Push(typeof(DiscoveryResourceFixture_GAC));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            finally
            {
                _catalogScope?.Dispose();
            }
        }

        [Test]
        public void Discovery_FindsTheSpriteAVariantIntroducesThroughItsOverride()
        {
            var package = WriteModule();

            var resources = GameAssetModuleResourceDiscovery
                .CollectLocalResources(package, "sprite")
                .Select(resource => resource.RelativePath)
                .ToList();

            Assert.That(resources, Does.Contain(BASE_SPRITE));
            Assert.That(
                resources,
                Does.Contain(VARIANT_SPRITE),
                "the override names it and nothing else in the module does");
        }

        [Test]
        public void Discovery_AttributesAnInheritedResourceToBothAssets()
        {
            var package = WriteModule();

            var owners = GameAssetModuleResourceDiscovery
                .CollectLocalResourceUses(package, "sprite")
                .Where(use => string.Equals(
                    use.Resource.RelativePath,
                    VARIANT_SPRITE,
                    StringComparison.Ordinal))
                .Select(use => use.AssetKey)
                .ToList();

            Assert.That(owners, Is.EqualTo(new[] { VARIANT }));
        }

        [Test]
        public void ComposedDocument_KeepsTheAuthoredOneReadableAsWritten()
        {
            var package = WriteModule();

            Assert.That(package.TryGetComposedDocument(VARIANT, out var composed), Is.True);
            Assert.That(package.TryGetDocument(VARIANT, out var authored), Is.True);

            Assert.That(
                composed["Components"],
                Is.Not.Null,
                "composition materializes the inherited component list");
            Assert.That(
                authored["Components"],
                Is.Null,
                "the authored document still states only the override");
            Assert.That(authored["Prefab"], Is.Not.Null);
        }

        [TestCase(false, TestName = nameof(MountedLibraryAndDiscoverySkipOnlyTheDocumentWithAnUnknownType))]
        [TestCase(true, TestName = "MountedLibraryAndDiscoverySkipOnlyTheDocumentWithAnUnknownNestedArraySelector")]
        public void MountedLibraryAndDiscoverySkipOnlyTheDocumentWithAnUnknownType(bool useNestedArraySelector)
        {
            var package = WriteModule(includeUnknown: true, useNestedArraySelector: useNestedArraySelector);
            var templates = new GameAssetTemplateCache(new RuntimePatchCodecRegistry("content-type-skip-test"), RuntimeTemplatePatchCodecContext.Instance);
            var warnings = new List<string>();
            Application.LogCallback capture = (message, stackTrace, type) =>
            {
                if (type == LogType.Warning)
                    warnings.Add(message);
            };

            Application.logMessageReceived += capture;
            try
            {
                GameAssetLibraryManifest.BindSelectedPackageResolvers(new[] { package });
                var resources = GameAssetModuleResourceDiscovery.CollectLocalResources(package, "sprite").Select(resource => resource.RelativePath).ToArray();
                var library = GameAssetLibraryLockBuilder.Build(templates, new[] { package });

                Assert.That(resources, Is.EquivalentTo(new[] { BASE_SPRITE, VARIANT_SPRITE }));
                Assert.That(library.TryGet(PLAIN, out _), Is.True);
                Assert.That(library.TryGet(VARIANT, out _), Is.True);
                Assert.That(library.TryGet(UNKNOWN, out _), Is.False);
                Assert.That(package.TryGet(UNKNOWN, out _), Is.False);
                Assert.That(package.TryGetDocument(PLAIN, out var authored), Is.True);
                Assert.That(authored.Value<string>("$type"), Is.EqualTo(nameof(GameAsset)));

                var unknown = warnings.Single(message => message.Contains("unknown content type name"));
                var sourcePath = useNestedArraySelector
                    ? $"Prefab.OverrideFields['{UNKNOWN_ARRAY_SELECTOR}']"
                    : "Components[0].$type";
                Assert.That(unknown, Does.Contain(UNKNOWN.ToString())
                    .And.Contain("module 'base'")
                    .And.Contain("static/unknown/unknown@1.0.0.json")
                    .And.Contain(UNKNOWN_TYPE)
                    .And.Contain($"at JSON path '{sourcePath}'."));
                Assert.That(warnings.Count(message => message.Contains("former content type name 'GameAsset'")), Is.EqualTo(1));
                Assert.That(warnings.Count(message => message.Contains("former content type name 'DiscoveryResourceFixture_GAC'")), Is.EqualTo(1));

                warnings.Clear();
                var nextSession = new ModPackage(package.ContentSnapshot);
                try
                {
                    GameAssetLibraryManifest.BindSelectedPackageResolvers(new[] { nextSession });
                    Assert.That(nextSession.TryGetComposedDocument(PLAIN, out _), Is.True);
                    Assert.That(warnings.Count(message => message.Contains("former content type name 'GameAsset'")), Is.EqualTo(1));
                }
                finally
                {
                    nextSession.ReleaseRuntimeAssets();
                }
            }
            finally
            {
                Application.logMessageReceived -= capture;
                templates.Clear();
                package.ReleaseRuntimeAssets();
            }
        }

        private ModPackage WriteModule(bool includeUnknown = false, bool useNestedArraySelector = false)
        {
            var moduleRoot = Path.Combine(_root, MODULE);
            WriteSprite(moduleRoot, BASE_SPRITE);
            WriteSprite(moduleRoot, VARIANT_SPRITE);

            var plain = new JObject
            {
                ["$type"] = nameof(GameAsset),
                ["Components"] = new JArray
                {
                    new JObject
                    {
                        ["$type"] = nameof(DiscoveryResourceFixture_GAC),
                        ["Sprite"] = new JObject
                        {
                            ["ModuleId"] = MODULE,
                            ["RelativePath"] = BASE_SPRITE,
                        },
                    },
                },
                ["Key"] = JObject.FromObject(PLAIN, GameAssetJson.JsonSerializer),
                ["GUID"] = Guid.NewGuid().ToString("N"),
            };
            var variant = new JObject
            {
                ["$type"] = nameof(GameAsset),
                ["Prefab"] = new JObject
                {
                    ["Base"] = JObject.FromObject(PLAIN, GameAssetJson.JsonSerializer),
                    ["OverrideFields"] = new JObject
                    {
                        [$"/{nameof(DiscoveryResourceFixture_GAC)}/Sprite/RelativePath"] = VARIANT_SPRITE,
                    },
                },
                ["Key"] = JObject.FromObject(VARIANT, GameAssetJson.JsonSerializer),
                ["GUID"] = Guid.NewGuid().ToString("N"),
            };

            var documents = new List<(GameAssetKey, JObject)> { (PLAIN, plain), (VARIANT, variant) };
            if (includeUnknown)
            {
                JObject unknown;
                if (useNestedArraySelector)
                {
                    plain["Components"][0]["Items"] = new JArray(new JObject
                    {
                        ["$type"] = "tests.discovery-resource",
                        ["Value"] = 1,
                    });
                    unknown = (JObject)variant.DeepClone();
                    unknown["Prefab"]["OverrideFields"] = new JObject { [UNKNOWN_ARRAY_SELECTOR] = 2 };
                }
                else
                {
                    WriteSprite(moduleRoot, UNKNOWN_SPRITE);
                    unknown = (JObject)plain.DeepClone();
                    unknown["Components"][0]["$type"] = UNKNOWN_TYPE;
                    unknown["Components"][0]["Sprite"]["RelativePath"] = UNKNOWN_SPRITE;
                }
                unknown["Key"] = JObject.FromObject(UNKNOWN, GameAssetJson.JsonSerializer);
                unknown["GUID"] = Guid.NewGuid().ToString("N");
                documents.Add((UNKNOWN, unknown));
            }

            var manifestAssets = new JArray();
            foreach (var (key, document) in documents)
            {
                var relativeJsonPath = $"{key.Type}/{key.Key}/{key.Key}@{key.Version}.json";
                var assetPath = Path.Combine(
                    moduleRoot,
                    relativeJsonPath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(assetPath));
                File.WriteAllText(assetPath, document.ToString());
                manifestAssets.Add(new JObject
                {
                    ["Key"] = JObject.FromObject(key, GameAssetJson.JsonSerializer),
                    ["GUID"] = document["GUID"],
                    ["RelativeJsonPath"] = relativeJsonPath,
                });
            }

            File.WriteAllText(
                Path.Combine(moduleRoot, "manifest.json"),
                new JObject
                {
                    ["Mod"] = MODULE,
                    ["ManifestVersion"] = 1,
                    ["GeneratedUtc"] = "2026-01-01T00:00:00Z",
                    ["Assets"] = manifestAssets,
                }.ToString());

            return new ModPackage(GameAssetModuleContentScanner.Scan(moduleRoot, MODULE));
        }

        private static void WriteSprite(string moduleRoot, string relativePath)
        {
            var path = Path.Combine(
                moduleRoot,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, Array.Empty<byte>());
        }
    }
}
#endif
