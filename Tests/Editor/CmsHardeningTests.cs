#if NEWTONSOFT_EXISTS
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DingoGameObjectsCMS.AssetLibrary.AssetsEdit;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Commands;
using DingoGameObjectsCMS.RuntimeObjects.Objects;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Scripting.APIUpdating;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class CmsHardeningRuntimeComponent : GameRuntimeComponent
    {
    }

    [MovedFrom(true, sourceAssembly: "Assembly-CSharp-Editor")]
    public class CmsHardeningSecondRuntimeComponent : GameRuntimeComponent
    {
    }

    public class CmsHardeningTests
    {
        [Test]
        public void TypeAliasBinder_RejectsUnknownTypesInBothDirections()
        {
            using var catalog = UseGameAssetCatalog();
            var binder = new TypeAliasBinder();

            Assert.That(binder.BindToType(null, "cms.game-asset"), Is.EqualTo(typeof(GameAsset)));
            Assert.That(binder.BindToType(null, nameof(GameAsset)), Is.EqualTo(typeof(GameAsset)));
            binder.BindToName(typeof(GameAsset), out var assemblyName, out var typeName);
            Assert.That(assemblyName, Is.Null);
            Assert.That(typeName, Is.EqualTo("cms.game-asset"));

            Assert.Throws<JsonSerializationException>(() => binder.BindToType("DingoGameObjectsCMS", "cms.game-asset"));
            Assert.Throws<JsonSerializationException>(() => binder.BindToType(null, typeof(GameAsset).FullName));
            Assert.Throws<JsonSerializationException>(() => binder.BindToType(null, "System.Version"));
            Assert.Throws<JsonSerializationException>(() =>
            {
                binder.BindToName(typeof(Version), out _, out _);
            });
        }

        [Test]
        public void GameAssetJson_ReadsFormerNamesAndWritesOnlyActiveNames()
        {
            using var catalog = UseGameAssetCatalog();
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            GameAsset copy = null;
            try
            {
                asset.ResetToDefault(new GameAssetKey("test", "asset", "former_alias", "0.0.0"));
                asset.AddOrReplaceComponent(new BakedEntityPrefab_GAC());
                var json = JObject.Parse(asset.ToJson(pretty: false));
                Assert.That(json["$type"].Value<string>(), Is.EqualTo("cms.game-asset"));
                Assert.That(json["Components"][0]["$type"].Value<string>(), Is.EqualTo("cms.baked-entity-prefab"));

                json["$type"] = nameof(GameAsset);
                json["Components"][0]["$type"] = nameof(BakedEntityPrefab_GAC);
                copy = (GameAsset)GameAssetJson.FromJObject(json);
                Assert.That(copy.Components[0], Is.TypeOf<BakedEntityPrefab_GAC>());
                var rewritten = copy.ToJson();
                Assert.That(rewritten, Does.Contain("\"cms.game-asset\"").And.Contain("\"cms.baked-entity-prefab\""));
                Assert.That(rewritten, Does.Not.Contain("\"GameAsset\"").And.Not.Contain("\"BakedEntityPrefab_GAC\""));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(copy);
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void GameAssetJson_CanonicalizesRawPrefabOverridesWithoutChangingAsset()
        {
            using var catalog = UseGameAssetCatalog();
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                var baseKey = new GameAssetKey("test", "asset", "base", "0.0.0");
                asset.ResetToDefault(new GameAssetKey("test", "asset", "variant", "0.0.0"));
                asset.Prefab = new GameAssetPrefab
                {
                    Base = baseKey,
                    RemovedComponents = new List<string> { nameof(BakedEntityPrefab_GAC) },
                    OverrideComponents = new List<JObject> { new() { ["$type"] = nameof(BakedEntityPrefab_GAC) } },
                    OverrideFields = new Dictionary<string, JToken> { ["/BakedEntityPrefab_GAC/Prefab"] = "2026-11-25T12:00:00Z" },
                };

                var written = asset.ToJson(pretty: false);
                Assert.That(written, Does.Not.Contain("\n"));
                Assert.That(written, Does.Contain("\"2026-11-25T12:00:00Z\""));
                var json = JObject.Parse(written);
                Assert.That(json["Prefab"]["RemovedComponents"][0].Value<string>(), Is.EqualTo("cms.baked-entity-prefab"));
                Assert.That(json["Prefab"]["OverrideComponents"][0]["$type"].Value<string>(), Is.EqualTo("cms.baked-entity-prefab"));
                Assert.That(json["Prefab"]["OverrideFields"]["/cms.baked-entity-prefab/Prefab"], Is.Not.Null);
                Assert.That(asset.Prefab.RemovedComponents[0], Is.EqualTo(nameof(BakedEntityPrefab_GAC)));
                Assert.That(asset.Prefab.OverrideComponents[0]["$type"].Value<string>(), Is.EqualTo(nameof(BakedEntityPrefab_GAC)));
                Assert.That(asset.Prefab.OverrideFields.ContainsKey("/BakedEntityPrefab_GAC/Prefab"), Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void DocumentNormalizerCanonicalizesTypeNameOverrideValues()
        {
            using var catalog = UseGameAssetCatalog();
            const string formerPath = "/BakedEntityPrefab_GAC/$type";
            const string activePath = "/cms.baked-entity-prefab/$type";
            var fields = new JObject { [formerPath] = nameof(BakedEntityPrefab_GAC) };
            var document = new JObject { ["Prefab"] = new JObject { ["OverrideFields"] = fields } };

            var copy = GameAssetDocumentComposer.NormalizeTypeNames(document);

            Assert.That(copy["Prefab"]["OverrideFields"][activePath].Value<string>(), Is.EqualTo("cms.baked-entity-prefab"));
            Assert.That(fields[formerPath].Value<string>(), Is.EqualTo(nameof(BakedEntityPrefab_GAC)));
        }

        [Test]
        public void DocumentNormalizerReportsMalformedTypeMetadataWithoutClassifyingItAsUnknown()
        {
            var document = new JObject { ["Components"] = new JArray(new JObject { ["$type"] = new JArray() }) };

            var exception = Assert.Throws<JsonSerializationException>(() => GameAssetDocumentComposer.NormalizeTypeNames(document));

            Assert.That(exception.Message, Does.Contain("Components[0].$type"));
        }

        [Test]
        public void GameAssetJson_RejectsUnknownRootTypeAlias() => AssertRootTypeRejected("System.Version", "strict_alias");

        [Test]
        public void GameAssetJson_RejectsRegisteredRuntimeTypeOutsideAssetHierarchy() => AssertRootTypeRejected(nameof(CmsHardeningRuntimeComponent), "wrong_domain");

        [Test]
        public void GameAssetJson_RejectsAssemblyQualifiedRootType() => AssertRootTypeRejected("cms.game-asset, DingoGameObjectsCMS", "strict_alias");

        [TestCase("cms.baked-entity-prefab")]
        [TestCase("cms.baked-entity-prefab-converter")]
        public void GameAssetJson_RejectsRegisteredNonRootContentType(string typeName) => AssertRootTypeRejected(typeName, "wrong_domain");

        private static void AssertRootTypeRejected(string typeName, string key)
        {
            using var catalog = UseGameAssetCatalog();
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                asset.ResetToDefault(new GameAssetKey("test", "asset", key, "0.0.0"));
                var json = JObject.Parse(asset.ToJson());
                json["$type"] = typeName;

                Assert.Throws<JsonSerializationException>(
                    () => GameAssetJson.FromJObject(json));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void GameRuntimeJson_RejectsUnknownComponentTypeAlias()
        {
            const string json =
                "{\"Components\":[{\"$type\":\"System.Version\"}]}";

            Assert.Throws<JsonSerializationException>(
                () => JsonConvert.DeserializeObject<GameRuntimeObject>(
                    json,
                    GameRuntimeJson.Settings));
        }

        [Test]
        public void PlainManifestSerialization_DoesNotUsePolymorphicTypeMetadata()
        {
            var manifest = new ModManifest
            {
                Mod = "test",
                Assets = new List<ModManifestEntry>()
            };

            var json = JsonConvert.SerializeObject(
                manifest,
                Formatting.None,
                GameAssetJson.DataSettings);

            Assert.That(json, Does.Not.Contain("\"$type\""));
            Assert.That(
                JsonConvert.DeserializeObject<ModManifest>(
                    json,
                    GameAssetJson.DataSettings),
                Is.Not.Null);
        }

        [Test]
        public void ModPaths_RejectTraversalRootedAndNonCanonicalPaths()
        {
            var root = CreateTempDirectory();
            try
            {
                Assert.That(
                    GameAssetPathPolicy.CombineAbsolute(
                        root,
                        "assets/type/key/key@0.0.0.json"),
                    Does.StartWith(root).IgnoreCase);
                Assert.Throws<InvalidDataException>(
                    () => GameAssetPathPolicy.CombineAbsolute(root, "../escape.json"));
                Assert.Throws<InvalidDataException>(
                    () => GameAssetPathPolicy.CombineAbsolute(
                        root,
                        Path.Combine(root, "escape.json")));
                Assert.Throws<InvalidDataException>(
                    () => GameAssetPathPolicy.CombineAbsolute(
                        root,
                        "assets\\type\\escape.json"));
                Assert.Throws<InvalidDataException>(
                    () => GameAssetPathPolicy.CombineAbsolute(
                        root,
                        "assets//escape.json"));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void ModPackage_RejectsEscapingManifestEntryBeforeRead()
        {
            var root = CreateTempDirectory();
            try
            {
                var manifest = new ModManifest
                {
                    Mod = "test",
                    Assets = new List<ModManifestEntry>
                    {
                        new()
                        {
                            Key = new GameAssetKey(
                                "test",
                                "asset",
                                "escape",
                                "0.0.0"),
                            RelativeJsonPath = "../escape.json"
                        }
                    }
                };

                Assert.Throws<InvalidDataException>(
                    () => new GameAssetModuleContentSnapshot(
                        root,
                        "test",
                        manifest,
                        Array.Empty<GameAssetModuleContentFile>()));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void ModPackage_RejectsNonCanonicalAssetVersion()
        {
            var root = CreateTempDirectory();
            try
            {
                var manifest = new ModManifest
                {
                    Mod = "test",
                    Assets = new List<ModManifestEntry>
                    {
                        new()
                        {
                            Key = new GameAssetKey(
                                "test",
                                "asset",
                                "prerelease",
                                "1.0.0-beta.2"),
                            RelativeJsonPath =
                                "assets/asset/prerelease/prerelease@1.0.0-beta.2.json"
                        }
                    }
                };

                var snapshot = new GameAssetModuleContentSnapshot(
                    root,
                    "test",
                    manifest,
                    Array.Empty<GameAssetModuleContentFile>());
                Assert.Throws<InvalidDataException>(
                    () => new ModPackage(snapshot));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void NumericAssetVersions_CompareAndIncrementWithoutStringFallback()
        {
            Assert.That(
                GameAssetVersionUtils.Compare("1.0.11", "1.0.2"),
                Is.GreaterThan(0));
            Assert.That(
                GameAssetVersionUtils.IncrementPatch("2.7.9"),
                Is.EqualTo("2.7.10"));
            Assert.Throws<ArgumentException>(
                () => GameAssetVersionUtils.Compare("1.0.0-beta.2", "1.0.0"));
            Assert.Throws<ArgumentException>(
                () => GameAssetVersionUtils.Compare("1.0.0+build", "1.0.0"));
            Assert.Throws<ArgumentException>(
                () => GameAssetVersionUtils.IncrementPatch("invalid"));
        }

        [Test]
        public void RuntimeObjectDeserialize_RejectsDuplicateConcreteComponentTypes()
        {
            var runtimeObject = new GameRuntimeObject();
            SetComponents(
                runtimeObject,
                new List<GameRuntimeComponent>
                {
                    new CmsHardeningRuntimeComponent(),
                    new CmsHardeningRuntimeComponent()
                });

            var exception = Assert.Throws<InvalidOperationException>(
                () => ((ISerializationCallbackReceiver)runtimeObject)
                    .OnAfterDeserialize());
            Assert.That(exception.Message, Does.Contain("duplicate runtime component type"));
        }

        [Test]
        public void RuntimeCommandDeserialize_RejectsDuplicateConcreteComponentTypes()
        {
            var command = new GameRuntimeCommand();
            SetComponents(
                command,
                new List<GameRuntimeComponent>
                {
                    new CmsHardeningRuntimeComponent(),
                    new CmsHardeningRuntimeComponent()
                });

            var exception = Assert.Throws<InvalidOperationException>(
                () => ((ISerializationCallbackReceiver)command)
                    .OnAfterDeserialize());
            Assert.That(exception.Message, Does.Contain("duplicate runtime component type"));
        }

        [Test]
        public void AddOrReplaceById_RejectsConflictingRuntimeTypeIds()
        {
            var runtimeObject = new GameRuntimeObject();
            runtimeObject.AddOrReplaceById(
                uint.MaxValue,
                new CmsHardeningRuntimeComponent());

            Assert.Throws<InvalidOperationException>(
                () => runtimeObject.AddOrReplaceById(
                    uint.MaxValue,
                    new CmsHardeningSecondRuntimeComponent()));
            Assert.Throws<InvalidOperationException>(
                () => runtimeObject.AddOrReplaceById(
                    uint.MaxValue - 1,
                    new CmsHardeningRuntimeComponent()));
        }

        [Test]
        public void EmptyGameAsset_AlwaysCreatesRuntimeCommand()
        {
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                asset.ResetToDefault(
                    new GameAssetKey("test", "command", "empty", "0.0.0"));
                asset.SetComponents(null);

                var command = asset.CreateRuntimeCommand();

                Assert.That(command, Is.Not.Null);
                Assert.That(command.Components, Is.Empty);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void ChildrenView_IsLiveButCannotBeCastBackToMutableList()
        {
            using var scope = new RuntimeSessionTestScope();
            var store = scope.Session.Stores.GetOrAddRuntimeStore(new FixedString32Bytes("readonly-children"));
            var list = new List<long> { 2, 3 };
            TakePrivateField<Dictionary<long, List<long>>>(
                store,
                "_childrenByParent")[1] = list;

            Assert.That(store.TryTakeChildren(1, out var children), Is.True);
            Assert.That(children, Is.Not.InstanceOf<List<long>>());
            Assert.Throws<NotSupportedException>(
                () => ((IList<long>)children)[0] = 9);

            list.Add(4);
            Assert.That(children, Is.EqualTo(new long[] { 2, 3, 4 }));
        }

        [Test]
        public void RootLookup_HandlesHierarchyDeeperThanPreviousHardLimit()
        {
            using var scope = new RuntimeSessionTestScope();
            var store = scope.Session.Stores.GetOrAddRuntimeStore(new FixedString32Bytes("deep-hierarchy"));
            var parents = TakePrivateField<Dictionary<long, long>>(
                store,
                "_parentByChild");
            const int depth = 2048;
            for (var id = 1; id <= depth; id++)
            {
                parents[id] = id - 1;
            }

            var root = (long)TakePrivateMethod(
                store,
                "GetRootId").Invoke(store, new object[] { (long)depth });

            Assert.That(root, Is.Zero);
        }

        [Test]
        public void ModuleDirectoryDiscovery_IgnoresDotPrefixedDirectories()
        {
            var root = CreateTempDirectory();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "base"));
                Directory.CreateDirectory(Path.Combine(root, "playground"));
                Directory.CreateDirectory(Path.Combine(root, ".git"));
                Directory.CreateDirectory(Path.Combine(root, ".cache"));

                var directories = GameAssetLibraryDirectoryPolicy
                    .EnumerateModuleDirectories(root);
                Array.Sort(directories, StringComparer.Ordinal);

                Assert.That(
                    Array.ConvertAll(directories, Path.GetFileName),
                    Is.EqualTo(new[] { "base", "playground" }));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static IDisposable UseGameAssetCatalog()
        {
            return ContentTypeCatalog.PushForTests(new[]
            {
                new ContentTypeCatalogEntry("cms.game-asset", ContentTypeKind.Root, typeof(GameAsset), nameof(GameAsset)),
                new ContentTypeCatalogEntry("cms.baked-entity-prefab", ContentTypeKind.Component, typeof(BakedEntityPrefab_GAC), nameof(BakedEntityPrefab_GAC)),
                new ContentTypeCatalogEntry("cms.baked-entity-prefab-converter", ContentTypeKind.Converter, typeof(BakedEntityPrefabConverter), nameof(BakedEntityPrefabConverter)),
            });
        }

        private static string CreateTempDirectory()
        {
            var path = Path.Combine(
                Path.GetTempPath(),
                $"{nameof(CmsHardeningTests)}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return Path.GetFullPath(path)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
        }

        private static void SetComponents(
            object target,
            List<GameRuntimeComponent> components)
        {
            var field = target.GetType().GetField(
                "_components",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            field.SetValue(target, components);
        }

        private static T TakePrivateField<T>(object target, string fieldName)
        {
            var field = target.GetType().GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            return (T)field.GetValue(target);
        }

        private static MethodInfo TakePrivateMethod(
            object target,
            string methodName)
        {
            var method = target.GetType().GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            return method;
        }
    }
}
#endif
