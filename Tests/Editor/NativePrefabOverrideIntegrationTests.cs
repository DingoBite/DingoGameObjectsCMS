#if NEWTONSOFT_EXISTS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Editor.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;
using DingoGameObjectsCMS.Sessions;
using DingoGameObjectsCMS.Stores;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;
using UnityEngine.TestTools;
using World = Unity.Entities.World;

namespace DingoGameObjectsCMS.Tests.Editor
{
    [Serializable, Preserve, HideInTypeMenu]
    [ContentTypeName("tests.native-placement-override")]
    public class NativePlacementOverrideTest_GAC : GameAssetComponent
    {
        public int Value;
        public int X;
        public int Y;
        public int BaseOnly;
        public int Detail;
    }

    public class NativePrefabOverrideIntegrationTests
    {
        private const string ALIAS = "test-crate";
        private const string VALUE_PATH = "/tests.native-placement-override/Value";
        private const string X_PATH = "/tests.native-placement-override/X";
        private const string Y_PATH = "/tests.native-placement-override/Y";
        private const string BASE_ONLY_PATH = "/tests.native-placement-override/BaseOnly";
        private const string DETAIL_PATH = "/tests.native-placement-override/Detail";
        private PrefabGameAssetTestAssets _assets;
        private IDisposable _catalog;
        private string _previousIndexPath;
        private Func<string, bool> _previousInclude;
        private Func<IReadOnlyList<GameAssetComponent>, IEnumerable<string>> _previousDependencies;
        private string _packageRoot;
        private readonly List<GameAssetTemplateCache> _templates = new();

        [SetUp]
        public void SetUp()
        {
            _assets = new PrefabGameAssetTestAssets();
            _catalog = ContentTypeCatalogTestScope.Push(typeof(NativePlacementOverrideTest_GAC));
            _previousIndexPath = PrefabGameAssetIndexConfiguration.IndexAssetPath;
            _previousInclude = PrefabGameAssetIndexConfiguration.IncludeAssetPath;
            _previousDependencies = PrefabGameAssetIndexConfiguration.ResourceDependencies;
            PrefabGameAssetIndexConfiguration.Configure(_assets.Folder + "/S_PrefabGameAssetIndex.asset", path => path.StartsWith(_assets.Folder + "/", StringComparison.Ordinal));
            _packageRoot = Path.Combine(Path.GetTempPath(), nameof(NativePrefabOverrideIntegrationTests) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_packageRoot);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var templates in _templates)
            {
                templates.Clear();
            }
            _templates.Clear();
            PrefabGameAssetIndexConfiguration.Configure(_previousIndexPath, _previousInclude, _previousDependencies);
            _catalog.Dispose();
            _assets.Dispose();
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var packageRoot = Path.GetFullPath(_packageRoot);
            Assert.That(packageRoot.StartsWith(temp, StringComparison.OrdinalIgnoreCase), Is.True);
            if (Directory.Exists(packageRoot))
                Directory.Delete(packageRoot, recursive: true);
        }

        [TestCase(false, false, NativePrefabOverridePolicy.ModWins, 10, 1, 3, 10, 3)]
        [TestCase(true, false, NativePrefabOverridePolicy.ModWins, 20, 2, 3, 10, 3)]
        [TestCase(false, true, NativePrefabOverridePolicy.ModWins, 30, 1, 4, 30, 4)]
        [TestCase(true, true, NativePrefabOverridePolicy.ModWins, 30, 2, 4, 30, 4)]
        [TestCase(true, true, NativePrefabOverridePolicy.InstanceWins, 20, 2, 4, 30, 4)]
        public void PreparedPlacementsResolveOnlyAuthoredFields(bool instanceEdits, bool modEdits, NativePrefabOverridePolicy policy, int value, int x, int y, int neighborValue, int neighborY)
        {
            var prefabPath = CreateNativePrefab();
            var scenePath = SaveTwoPlacements(prefabPath, instanceEdits ? 20 : null);
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var canonical = NativeKey(AssetDatabase.AssetPathToGUID(prefabPath));
            var alias = NativeKey(ALIAS);
            var modules = modEdits ? new[] { WriteMod("test-mod", alias) } : Array.Empty<ModPackage>();
            using var definitions = Prepare(index);
            var library = Build(definitions, modules, policy);
            var preview = EditorSceneManager.OpenPreviewScene(scenePath);
            try
            {
                PrefabGameAssetOverrideEditorUtility.ApplyIndexedSceneMetadata(preview, index);
                var placements = GetPlacements(preview);
                Assert.That(placements[0].PlacementId, Is.Not.EqualTo(placements[1].PlacementId));
                AssertValues(Resolve(placements[0], definitions, library, out _), value, x, y, 7);
                AssertValues(Resolve(placements[1], definitions, library, out var neighborKey), neighborValue, 1, neighborY, 7);
                Assert.That(neighborKey, Is.EqualTo(canonical));
                Assert.That(GameAssetLibraryLockBuilder.TryResolve(alias, library, out var throughAlias), Is.True);
                Assert.That(throughAlias.Key, Is.EqualTo(canonical));
                Assert.That(throughAlias.GUID, Is.EqualTo(Hash128.Parse(canonical.Key)));
                if (instanceEdits && modEdits)
                {
                    Assert.That(GameAssetLibraryLockBuilder.TryResolve(ModDocumentKey("test-mod"), library, out _), Is.False);
                    Assert.That(definitions.TryGetContentResolution(placements[0], out var resolution), Is.True);
                    Assert.That(resolution.SourceKey, Is.EqualTo(canonical));
                    Assert.That(resolution.Policy, Is.EqualTo(policy));
                    var modWins = policy == NativePrefabOverridePolicy.ModWins;
                    AssertDecision(resolution, VALUE_PATH, NativePrefabFieldOrigin.Mod, "30", modWins, VALUE_PATH);
                    AssertDecision(resolution, VALUE_PATH, NativePrefabFieldOrigin.Instance, "20", !modWins, VALUE_PATH);
                    AssertDecision(resolution, X_PATH, NativePrefabFieldOrigin.Instance, "2", true);
                    AssertDecision(resolution, Y_PATH, NativePrefabFieldOrigin.Mod, "4", true);
                    Assert.That(resolution.Fields.Single(field => field.Origin == NativePrefabFieldOrigin.Mod && field.Path == VALUE_PATH).ModDocument, Is.EqualTo(ModDocumentKey("test-mod")));
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        [Test]
        public void ReadableNativeModAndPlacementOverrideAreStableAcrossAxesAndFileOrder()
        {
            using var runtimeTypes = PrepareRuntimeTypes();
            var prefabPath = CreateNativePrefab();
            var scenePath = SaveTwoPlacements(prefabPath, 20);
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var canonical = NativeKey(AssetDatabase.AssetPathToGUID(prefabPath));
            var alias = NativeKey(ALIAS);
            const string module = "test-mod";
            const NativePrefabOverridePolicy policy = NativePrefabOverridePolicy.ModWins;
            var selection = new JObject
            {
                ["Variants"] = new JArray(
                    NativeVariant(alias, "language", "ru", BASE_ONLY_PATH, 70),
                    NativeVariant(alias, "language", "en", BASE_ONLY_PATH, 60),
                    NativeVariant(alias, "quality", "compact", DETAIL_PATH, 12))
            };

            var package = WriteMod(module, alias, contentSelection: selection);
            try
            {
                var files = package.ContentSnapshot.Files.Select(file => file.RelativePath).ToArray();
                var reversedFiles = files.Reverse().ToArray();
                Assert.That(files.Length, Is.GreaterThan(1));
                Assert.That(reversedFiles, Is.Not.EqualTo(files));
                using var reversedSnapshot = new GameAssetModuleContentSnapshot(package.RootPath, module, package.CreateManifestCopy(), reversedFiles.Select(package.ContentSnapshot.RequireFile).ToArray(), package.DependsOn);
                var reversedPackage = new ModPackage(reversedSnapshot);
                try
                {
                    Assert.That(reversedPackage.ContentSnapshot.Files.Select(file => file.RelativePath), Is.EqualTo(reversedFiles));
                    Assert.That(reversedPackage.ContentHash, Is.EqualTo(package.ContentHash));
                    var request = NativeVariantRequest("ru", "compact");
                    using var original = CreateEnvironment(index, new[] { package }, policy, request);
                    using var repeated = CreateEnvironment(index, new[] { reversedPackage }, policy, request);
                    using var changedLanguage = CreateEnvironment(index, new[] { package }, policy, NativeVariantRequest("de", "compact"));
                    using var changedQuality = CreateEnvironment(index, new[] { package }, policy, NativeVariantRequest("ru", "standard"));

                    var first = ReadSavedPlacements(scenePath, index, original);
                    var again = ReadSavedPlacements(scenePath, index, repeated);
                    var language = ReadSavedPlacements(scenePath, index, changedLanguage);
                    var quality = ReadSavedPlacements(scenePath, index, changedQuality);
                    AssertNativeVariantPlacements(first, 70, 12);
                    AssertNativeVariantPlacements(again, 70, 12);
                    AssertNativeVariantPlacements(language, 60, 12);
                    AssertNativeVariantPlacements(quality, 70, 5);
                    Assert.That(first.First.OverrideId, Is.Not.Null.And.Not.Empty);
                    Assert.That(first.Neighbor.SourceKey, Is.EqualTo(canonical));
                    Assert.That(first.Neighbor.Effective.Key, Is.EqualTo(canonical));
                    Assert.That(again.First.PlacementId, Is.EqualTo(first.First.PlacementId));
                    Assert.That(again.Neighbor.PlacementId, Is.EqualTo(first.Neighbor.PlacementId));
                    Assert.That(again.First.Effective.Key, Is.EqualTo(first.First.Effective.Key));
                    Assert.That(repeated.ContentProfileFingerprint, Is.EqualTo(original.ContentProfileFingerprint));
                    Assert.That(repeated.RequiredContentHash, Is.EqualTo(original.RequiredContentHash));
                    Assert.That(changedLanguage.RequiredContentHash, Is.Not.EqualTo(original.RequiredContentHash));
                    Assert.That(changedQuality.RequiredContentHash, Is.Not.EqualTo(original.RequiredContentHash));

                    var decisions = original.ContentCatalog.DescribeVariants(alias);
                    Assert.That(decisions.Select(decision => (decision.Axis, decision.SelectedValue, decision.FallbackIndex)), Is.EqualTo(new[] { ("language", "ru", 0), ("quality", "compact", 0) }));
                    Assert.That(decisions.All(decision => decision.Source.Contains(module)), Is.True);
                    Assert.That(repeated.ContentCatalog.DescribeVariants(alias).Select(decision => (decision.Axis, decision.SelectedValue, decision.FallbackIndex, decision.Source)), Is.EqualTo(decisions.Select(decision => (decision.Axis, decision.SelectedValue, decision.FallbackIndex, decision.Source))));
                    Assert.That(changedLanguage.ContentCatalog.DescribeVariants(alias)[0].FallbackIndex, Is.EqualTo(1));
                    Assert.That(changedQuality.ContentCatalog.DescribeVariants(alias)[1].SelectedValue, Is.Null);
                    AssertDecision(first.First.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Mod, "30", true, VALUE_PATH);
                    AssertDecision(first.First.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Instance, "20", false, VALUE_PATH);
                    AssertDecision(first.First.Provenance, X_PATH, NativePrefabFieldOrigin.Instance, "2", true);
                    AssertDecision(first.Neighbor.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Mod, "30", true);
                    Assert.That(first.Neighbor.Provenance.Fields.Any(field => field.Origin == NativePrefabFieldOrigin.Instance), Is.False);
                    Assert.That(first.First.Provenance.Fields.Single(field => field.Origin == NativePrefabFieldOrigin.Mod && field.Path == VALUE_PATH).ModDocument, Is.EqualTo(ModDocumentKey(module)));

                    TestContext.Out.WriteLine($"A07 source={alias} canonical={canonical} policy={policy} module={module}");
                    TestContext.Out.WriteLine($"files forward: {string.Join(", ", files)}");
                    TestContext.Out.WriteLine($"files reversed: {string.Join(", ", reversedFiles)}");
                    WriteNativeVariantObservation("forward", first, original, alias);
                    WriteNativeVariantObservation("reversed", again, repeated, alias);
                    WriteNativeVariantObservation("language fallback", language, changedLanguage, alias);
                    WriteNativeVariantObservation("quality base", quality, changedQuality, alias);
                }
                finally
                {
                    reversedPackage.ReleaseRuntimeAssets();
                }
            }
            finally
            {
                package.ReleaseRuntimeAssets();
            }
        }

        [Test]
        public void RepeatedPolicyUsesStableIdentitiesAndNewPreparationLeavesPinnedValuesUntouched()
        {
            using var runtimeTypes = PrepareRuntimeTypes();
            var prefabPath = CreateNativePrefab();
            var scenePath = SaveTwoPlacements(prefabPath, 0);
            var modules = new[] { WriteMod("test-mod", NativeKey(ALIAS)) };
            const NativePrefabOverridePolicy policy = NativePrefabOverridePolicy.InstanceWins;
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var initialRecord = AssertSparseOverride(index, 7);
            using var original = CreateEnvironment(index, modules, policy);
            using var firstWorld = new World("A05 original catalog");
            using var firstSession = new RuntimeSessionContext(new RuntimeSessionOptions(RuntimeExecutionRole.OfflineAuthoritative, firstWorld, original, deterministicIdentity: null));
            var firstLife = firstSession.BeginLife();
            var pinned = ReadSavedPlacements(scenePath, index, original);
            var firstRead = RuntimeInspectionResult.DescribeNativePrefab(firstSession.Content, NativeKey(ALIAS), pinned.First.PlacementId, pinned.First.OverrideId);
            Assert.That(firstRead.Value<bool>("ok"), Is.True);
            Assert.That(firstRead["effectiveGac"][0].Value<int>("BaseOnly"), Is.EqualTo(7));
            Assert.That(firstRead.Value<string>("defaultFieldOrigin"), Is.EqualTo("Prefab"));
            Assert.That(firstRead["fieldOrigins"].Any(edit => edit.Value<string>("path") == "/tests.native-placement-override/BaseOnly"), Is.False);
            Assert.That(firstRead.Value<bool>("hasIndexedOverride"), Is.True);
            Assert.That(firstRead["effectiveKey"].ToObject<GameAssetKey>(), Is.EqualTo(pinned.First.Effective.Key));
            AssertValues(pinned.First.Source, 10, 1, 3, 7);
            AssertValues(pinned.First.Effective, 0, 2, 4, 7);
            AssertValues(pinned.Neighbor.Effective, 30, 1, 4, 7);
            Assert.That(pinned.First.OverrideId, Is.EqualTo(initialRecord.Id));
            AssertDecision(pinned.First.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Instance, "0", true, VALUE_PATH);
            AssertDecision(pinned.Neighbor.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Mod, "30", true);
            Assert.That(pinned.Neighbor.Provenance.Fields.All(field => field.Origin == NativePrefabFieldOrigin.Mod), Is.True);

            index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var repeatedRecord = AssertSparseOverride(index, 7);
            Assert.That(repeatedRecord.Id, Is.EqualTo(initialRecord.Id));
            Assert.That(repeatedRecord.SparseOverridesJson, Is.EqualTo(initialRecord.SparseOverridesJson));
            using var repeated = CreateEnvironment(index, modules, policy);
            var same = ReadSavedPlacements(scenePath, index, repeated);
            AssertValues(same.First.Effective, 0, 2, 4, 7);
            AssertValues(same.Neighbor.Effective, 30, 1, 4, 7);
            Assert.That(same.First.Effective.Key, Is.EqualTo(pinned.First.Effective.Key));
            Assert.That(same.First.Effective.GUID, Is.EqualTo(pinned.First.Effective.GUID));
            Assert.That(same.First.ProfileFingerprint, Is.EqualTo(pinned.First.ProfileFingerprint));
            Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(original.LibraryLock, repeated.LibraryLock).Issues, Is.Empty);

            var source = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<GameAssetAuthoring>();
            ((NativePlacementOverrideTest_GAC)source.Components.Single()).BaseOnly = 8;
            EditorUtility.SetDirty(source);
            PrefabUtility.SavePrefabAsset(source.gameObject);
            index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var updatedRecord = AssertSparseOverride(index, 8);
            Assert.That(updatedRecord.Id, Is.EqualTo(initialRecord.Id));
            Assert.That(updatedRecord.SparseOverridesJson, Is.EqualTo(initialRecord.SparseOverridesJson));
            using var next = CreateEnvironment(index, modules, policy);
            using var secondWorld = new World("A05 updated catalog");
            using var secondSession = new RuntimeSessionContext(new RuntimeSessionOptions(RuntimeExecutionRole.OfflineAuthoritative, secondWorld, next, deterministicIdentity: null));
            var secondLife = secondSession.BeginLife();
            var current = ReadSavedPlacements(scenePath, index, next);
            Assert.That(firstLife.IsCurrent && secondLife.IsCurrent, Is.True);
            Assert.That(secondSession.SessionId, Is.Not.EqualTo(firstSession.SessionId));
            Assert.That(secondSession.World, Is.Not.SameAs(firstSession.World));
            const string profile = "profileFingerprint";
            var secondRead = RuntimeInspectionResult.DescribeNativePrefab(secondSession.Content, NativeKey(ALIAS), current.First.PlacementId, current.First.OverrideId);
            Assert.That(secondRead.Value<bool>("ok"), Is.True);
            Assert.That(secondRead["effectiveGac"][0].Value<int>("BaseOnly"), Is.EqualTo(8));
            Assert.That(secondRead.Value<string>(profile), Is.Not.EqualTo(firstRead.Value<string>(profile)));
            var firstReadAgain = RuntimeInspectionResult.DescribeNativePrefab(firstSession.Content, NativeKey(ALIAS), current.First.PlacementId, current.First.OverrideId);
            Assert.That(JToken.DeepEquals(firstReadAgain, firstRead), Is.True);
            AssertValues(current.First.Source, 10, 1, 3, 8);
            AssertValues(current.First.Effective, 0, 2, 4, 8);
            AssertValues(current.Neighbor.Effective, 30, 1, 4, 8);
            Assert.That(current.First.PlacementId, Is.EqualTo(pinned.First.PlacementId));
            Assert.That(current.Neighbor.PlacementId, Is.EqualTo(pinned.Neighbor.PlacementId));
            Assert.That(current.First.ProfileFingerprint, Is.Not.EqualTo(pinned.First.ProfileFingerprint));
            Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(original.LibraryLock, next.LibraryLock).Issues.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MOD_CHANGED && issue.Mod == PrefabGameAssetDefinitions.MOD), Is.True);

            var retained = ReadSavedPlacements(scenePath, index, original);
            AssertValues(retained.First.Source, 10, 1, 3, 7);
            AssertValues(retained.First.Effective, 0, 2, 4, 7);
            AssertValues(retained.Neighbor.Effective, 30, 1, 4, 7);
            Assert.That(retained.First.Effective.Key, Is.EqualTo(pinned.First.Effective.Key));
            Assert.That(retained.First.ProfileFingerprint, Is.EqualTo(pinned.First.ProfileFingerprint));
            AssertDecision(retained.First.Provenance, VALUE_PATH, NativePrefabFieldOrigin.Instance, "0", true, VALUE_PATH);
        }

        [Test]
        public void NativeModuleCompatibilityFingerprintIncludesEffectiveGacWithoutGrcChanges()
        {
            using var runtimeTypes = PrepareRuntimeTypes();
            var prefabPath = CreateNativePrefab();
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var sourceKey = NativeKey(AssetDatabase.AssetPathToGUID(prefabPath));
            var alias = NativeKey(ALIAS);
            const NativePrefabOverridePolicy policy = NativePrefabOverridePolicy.ModWins;

            using var original = CreateEnvironment(index, new[] { WriteMod("test-mod", alias) }, policy);
            using var updated = CreateEnvironment(index, new[] { WriteMod("test-mod", alias, 31) }, policy);
            Assert.That(original.TryReadPreparedNativePrefab(alias, null, null, out var first), Is.True);
            Assert.That(updated.TryReadPreparedNativePrefab(alias, null, null, out var second), Is.True);
            AssertValues(first.Effective, 30, 1, 4, 7);
            AssertValues(second.Effective, 31, 1, 4, 7);

            Assert.That(original.LibraryLock.TryGet(sourceKey, out var firstEntry), Is.True);
            Assert.That(updated.LibraryLock.TryGet(sourceKey, out var secondEntry), Is.True);
            Assert.That(secondEntry.ResolvedGuid, Is.EqualTo(firstEntry.ResolvedGuid));
            Assert.That(firstEntry.MaterializedContentHash, Is.Not.Empty);
            Assert.That(secondEntry.MaterializedContentHash, Is.EqualTo(firstEntry.MaterializedContentHash));
            Assert.That(original.LibraryLock.TryGetMod(PrefabGameAssetDefinitions.MOD, out var firstNative), Is.True);
            Assert.That(updated.LibraryLock.TryGetMod(PrefabGameAssetDefinitions.MOD, out var secondNative), Is.True);
            Assert.That(secondNative.ContentHash, Is.Not.EqualTo(firstNative.ContentHash));
            Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(original.LibraryLock, updated.LibraryLock).Issues
                .Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MOD_CHANGED && issue.Mod == PrefabGameAssetDefinitions.MOD), Is.True);
        }

        [Test]
        public void EditorPreviewRequiresAnExistingSavedPlacementForItsRequestedSource()
        {
            using var runtimeTypes = PrepareRuntimeTypes();
            var prefabPath = CreateNativePrefab();
            var unrelated = _assets.CreatePrefab("unrelated-preview-source");
            var unrelatedGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(unrelated));
            var scenePath = SaveTwoPlacements(prefabPath, null);
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            Assert.That(index.Overrides, Is.Empty);
            using var environment = CreateEnvironment(index, Array.Empty<ModPackage>(), NativePrefabOverridePolicy.ModWins);

            string placementId;
            var preview = EditorSceneManager.OpenPreviewScene(scenePath);
            try
            {
                placementId = GetPlacements(preview)[1].PlacementId;
                Assert.That(placementId, Is.Not.Null.And.Not.Empty);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }

            var sourceKey = JObject.FromObject(NativeKey(ALIAS), GameAssetJson.JsonSerializer);
            var sourceOnly = NativeCatalogPreview.Read(index, environment, new JObject { ["key"] = sourceKey.DeepClone() });
            Assert.That(sourceOnly.Value<bool>("ok"), Is.True);
            Assert.That(sourceOnly.Value<string>("placementId"), Is.Null.Or.Empty);

            var placement = NativeCatalogPreview.Read(index, environment, new JObject { ["key"] = sourceKey.DeepClone(), ["placementId"] = placementId });
            Assert.That(placement.Value<bool>("ok"), Is.True);
            Assert.That(placement.Value<string>("placementId"), Is.EqualTo(placementId));
            Assert.That(placement.Value<string>("overrideId"), Is.Null.Or.Empty);
            Assert.That(placement.Value<bool>("hasIndexedOverride"), Is.False);

            var sceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
            var unknown = NativeCatalogPreview.Read(index, environment, new JObject { ["key"] = sourceKey.DeepClone(), ["placementId"] = $"{sceneGuid}:{ulong.MaxValue}:{ulong.MaxValue}" });
            Assert.That(unknown.Value<bool>("ok"), Is.False);
            Assert.That(unknown.Value<string>("reason"), Is.Not.Empty);

            var otherDefinition = NativeCatalogPreview.Read(index, environment, new JObject { ["guid"] = unrelatedGuid });
            Assert.That(otherDefinition.Value<bool>("ok"), Is.True);
            var wrongSource = NativeCatalogPreview.Read(index, environment, new JObject { ["guid"] = unrelatedGuid, ["placementId"] = placementId });
            Assert.That(wrongSource.Value<bool>("ok"), Is.False);
            Assert.That(wrongSource.Value<string>("reason"), Is.Not.Empty);
        }

        [Test]
        public void PreparedReadReportsInvalidSparseOverrideAndKeepsTheMountedSource()
        {
            using var runtimeTypes = PrepareRuntimeTypes();
            var prefabPath = CreateNativePrefab();
            SaveTwoPlacements(prefabPath, 0);
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var record = index.Overrides.Single();
            var brokenIndex = ScriptableObject.CreateInstance<PrefabGameAssetIndex>();
            try
            {
                const string corrupt = "{\"OverrideFields\":{\"/tests.native-placement-override/Unknown\":9}}";
                brokenIndex.ReplaceEntries(index.Entries);
                brokenIndex.ReplaceOverrides(new[] { new PrefabGameAssetOverrideEntry(record.Id, record.Source, record.Components, record.OverridesJson, record.ContentHash, corrupt) });
                LogAssert.Expect(LogType.Error, new Regex("Prefab instance override .* unknown source field: .*Unknown.* Using base GameAsset definition"));
                var alias = NativeKey(ALIAS);
                using var environment = CreateEnvironment(brokenIndex, new[] { WriteMod("test-mod", alias) }, NativePrefabOverridePolicy.ModWins);
                Assert.That(environment.TryReadPreparedNativePrefab(alias, record.Id, record.Id, out var fallback), Is.True);
                Assert.That(fallback.FallbackReason, Does.Contain("unknown source field"));
                Assert.That(fallback.PlacementId, Is.EqualTo(record.Id));
                Assert.That(fallback.OverrideId, Is.EqualTo(record.Id));
                Assert.That(fallback.ProfileFingerprint, Is.EqualTo(environment.ContentProfileFingerprint));
                AssertValues(fallback.Source, 10, 1, 3, 7);
                AssertValues(fallback.Effective, 30, 1, 4, 7);
                Assert.That(environment.TryReadPreparedNativePrefab(alias, record.Id, "unrelated", out var refused), Is.False);
                Assert.That(refused.Effective, Is.Null);
                Assert.That(refused.FallbackReason, Does.Contain("do not match"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(brokenIndex);
            }
        }

        [Test]
        public void OverlappingModsCannotClaimTheSameCanonicalFieldThroughDifferentKeys()
        {
            var prefabPath = CreateNativePrefab();
            var index = PrefabGameAssetIndexEditorUtility.Reconcile();
            var aliasMod = WriteMod("test-mod-alias", NativeKey(ALIAS));
            var exactMod = WriteMod("test-mod-exact", NativeKey(AssetDatabase.AssetPathToGUID(prefabPath)));
            using var definitions = Prepare(index);
            var error = Assert.Throws<InvalidDataException>(() => Build(definitions, new[] { aliasMod, exactMod }, NativePrefabOverridePolicy.ModWins));
            Assert.That(error.Message, Does.Contain("Ambiguous native override"));
            Assert.That(error.Message, Does.Contain(VALUE_PATH));
        }

        private string CreateNativePrefab()
        {
            var source = _assets.CreatePrefab("override-source", new[] { new NativePlacementOverrideTest_GAC { Value = 10, X = 1, Y = 3, BaseOnly = 7, Detail = 5 } });
            using var serialized = new SerializedObject(source);
            serialized.FindProperty("_readablePrefabKey").stringValue = ALIAS;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            PrefabUtility.SavePrefabAsset(source.gameObject);
            return AssetDatabase.GetAssetPath(source);
        }

        private string SaveTwoPlacements(string prefabPath, int? firstValue)
        {
            var active = SceneManager.GetActiveScene();
            var mode = string.IsNullOrEmpty(active.path) ? NewSceneMode.Single : NewSceneMode.Additive;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, mode);
            try
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                var first = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                first.name = "A";
                PrefabUtility.RecordPrefabInstancePropertyModifications(first);
                var neighbor = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                neighbor.name = "B";
                PrefabUtility.RecordPrefabInstancePropertyModifications(neighbor);
                if (firstValue.HasValue)
                {
                    var authoring = first.GetComponent<GameAssetAuthoring>();
                    using var serialized = new SerializedObject(authoring);
                    var component = serialized.FindProperty("_components").GetArrayElementAtIndex(0);
                    component.FindPropertyRelative(nameof(NativePlacementOverrideTest_GAC.Value)).intValue = firstValue.Value;
                    component.FindPropertyRelative(nameof(NativePlacementOverrideTest_GAC.X)).intValue = 2;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    PrefabUtility.RecordPrefabInstancePropertyModifications(authoring);
                }
                var path = _assets.Folder + "/placements.unity";
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                return path;
            }
            finally
            {
                if (SceneManager.sceneCount > 1)
                {
                    EditorSceneManager.CloseScene(scene, true);
                    if (active.IsValid() && active.isLoaded)
                        SceneManager.SetActiveScene(active);
                }
                else
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
        }

        private ModPackage WriteMod(string module, GameAssetKey target, int value = 30, JObject contentSelection = null)
        {
            var key = ModDocumentKey(module);
            var root = Path.Combine(_packageRoot, module);
            var relative = $"{key.Type}/{key.Key}/{key.Key}@{key.Version}.json";
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var guid = Hash128.Compute(module + ":native-override");
            var asset = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                asset.ResetToDefault(key, guid);
                var document = JObject.Parse(asset.ToJson());
                document["Prefab"] = new JObject
                {
                    ["Mode"] = "native-override",
                    ["Base"] = JObject.FromObject(target, GameAssetJson.JsonSerializer),
                    ["OverrideFields"] = new JObject { [VALUE_PATH] = value, [Y_PATH] = 4 }
                };
                File.WriteAllText(path, document.ToString());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
            var manifest = new JObject
            {
                ["Mod"] = module,
                ["ManifestVersion"] = 1,
                ["GeneratedUtc"] = "2026-10-03T00:00:00Z",
                ["Assets"] = new JArray { new JObject { ["Key"] = JObject.FromObject(key, GameAssetJson.JsonSerializer), ["GUID"] = guid.ToString(), ["RelativeJsonPath"] = relative } }
            };
            File.WriteAllText(Path.Combine(root, "manifest.json"), manifest.ToString());
            if (contentSelection != null)
                File.WriteAllText(Path.Combine(root, GameAssetContentRules.FILE_NAME), contentSelection.ToString());
            using var snapshot = GameAssetModuleContentScanner.Scan(root, module);
            return new ModPackage(snapshot);
        }

        private GameAssetLibraryLock Build(PrefabGameAssetDefinitions definitions, IReadOnlyList<ModPackage> modules, NativePrefabOverridePolicy policy)
        {
            var templates = new GameAssetTemplateCache(new RuntimePatchCodecRegistry("native-prefab-override-tests"), RuntimeTemplatePatchCodecContext.Instance);
            _templates.Add(templates);
            return GameAssetLibraryLockBuilder.Build(templates, modules, definitions, policy);
        }

        private static PrefabGameAssetDefinitions Prepare(PrefabGameAssetIndex index)
        {
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(index, out var definitions, out var error), Is.True, error);
            return definitions;
        }

        private static IDisposable PrepareRuntimeTypes() => RuntimeComponentTypeRegistry.IsInitialized ? null : RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry>() });

        private static GameAssetRuntimeEnvironment CreateEnvironment(PrefabGameAssetIndex index, IReadOnlyList<ModPackage> modules, NativePrefabOverridePolicy policy, GameAssetContentRequest request = null) => new(new RuntimePatchCodecRegistry("native-prefab-override-tests"), RuntimeTemplatePatchCodecContext.Instance, modules, index, policy, request);

        private static JObject NativeVariant(GameAssetKey target, string axis, string value, string path, int fieldValue) => new()
        {
            ["Key"] = JObject.FromObject(target, GameAssetJson.JsonSerializer),
            ["Axis"] = axis,
            ["Value"] = value,
            ["Overrides"] = new JObject { ["OverrideFields"] = new JObject { [path] = fieldValue } }
        };

        private static GameAssetContentRequest NativeVariantRequest(string language, string quality) =>
            new("stage-6-check", axes: new[] { new GameAssetVariantAxis("language", language, new[] { "en" }), new GameAssetVariantAxis("quality", quality) });

        private static void AssertNativeVariantPlacements((PreparedNativePrefabContent First, PreparedNativePrefabContent Neighbor) placements, int baseOnly, int detail)
        {
            AssertValues(placements.First.Source, 10, 1, 3, 7);
            AssertValues(placements.First.Effective, 30, 2, 4, baseOnly);
            AssertValues(placements.Neighbor.Effective, 30, 1, 4, baseOnly);
            Assert.That(((NativePlacementOverrideTest_GAC)placements.First.Source.Components.Single()).Detail, Is.EqualTo(5));
            Assert.That(((NativePlacementOverrideTest_GAC)placements.First.Effective.Components.Single()).Detail, Is.EqualTo(detail));
            Assert.That(((NativePlacementOverrideTest_GAC)placements.Neighbor.Effective.Components.Single()).Detail, Is.EqualTo(detail));
        }

        private static void WriteNativeVariantObservation(string run, (PreparedNativePrefabContent First, PreparedNativePrefabContent Neighbor) placements, GameAssetRuntimeEnvironment environment, GameAssetKey alias)
        {
            var decisions = environment.ContentCatalog.DescribeVariants(alias).Select(decision => $"{decision.Axis}=[{string.Join(" -> ", decision.Chain)}] selected={decision.SelectedValue ?? "<base>"} source={decision.Source ?? "<base>"}");
            TestContext.Out.WriteLine($"{run}: required={environment.RequiredContentHash} catalog={environment.ContentProfileFingerprint} {string.Join("; ", decisions)}");
            foreach (var placement in new[] { placements.First, placements.Neighbor })
            {
                var values = (NativePlacementOverrideTest_GAC)placement.Effective.Components.Single();
                TestContext.Out.WriteLine($"  {placement.PlacementId} override={placement.OverrideId ?? "<none>"} key={placement.Effective.Key} Value={values.Value} X={values.X} Y={values.Y} BaseOnly={values.BaseOnly} Detail={values.Detail}");
                foreach (var field in placement.Provenance.Fields)
                {
                    TestContext.Out.WriteLine($"    {field.Path} origin={field.Origin} module={field.ModDocument} authored={field.AuthoredValueJson} applied={field.Applied} conflicts=[{string.Join(", ", field.ConflictingPaths)}]");
                }
            }
        }

        private static PrefabGameAssetOverrideEntry AssertSparseOverride(PrefabGameAssetIndex index, int baseOnly)
        {
            Assert.That(index.Overrides, Has.Count.EqualTo(1));
            var record = index.Overrides.Single();
            var fields = (JObject)JObject.Parse(record.SparseOverridesJson)["OverrideFields"];
            Assert.That(fields.Properties().Select(property => property.Name), Is.EquivalentTo(new[] { VALUE_PATH, X_PATH }));
            Assert.That(fields[VALUE_PATH].Value<int>(), Is.Zero);
            Assert.That(fields[X_PATH].Value<int>(), Is.EqualTo(2));
            var captured = (NativePlacementOverrideTest_GAC)record.Components.Single();
            Assert.That((captured.Value, captured.X, captured.Y, captured.BaseOnly), Is.EqualTo((0, 2, 3, baseOnly)));
            return record;
        }

        private static (PreparedNativePrefabContent First, PreparedNativePrefabContent Neighbor) ReadSavedPlacements(string scenePath, PrefabGameAssetIndex index, GameAssetRuntimeEnvironment environment)
        {
            var preview = EditorSceneManager.OpenPreviewScene(scenePath);
            try
            {
                PrefabGameAssetOverrideEditorUtility.ApplyIndexedSceneMetadata(preview, index);
                var placements = GetPlacements(preview);
                var dirty = preview.isDirty;
                var alias = NativeKey(ALIAS);
                Assert.That(environment.TryReadPreparedNativePrefab(alias, placements[0].PlacementId, placements[0].RuntimeOverrideId, out var first), Is.True);
                Assert.That(environment.TryReadPreparedNativePrefab(alias, placements[1].PlacementId, placements[1].RuntimeOverrideId, out var neighbor), Is.True);
                Assert.That(first.SourceKey, Is.EqualTo(NativeKey(placements[0].SourceDefinitionGuid)));
                Assert.That(neighbor.SourceKey, Is.EqualTo(first.SourceKey));
                Assert.That(neighbor.OverrideId, Is.Null.Or.Empty);
                Assert.That(neighbor.PlacementId, Is.EqualTo(placements[1].PlacementId));
                Assert.That(first.PlacementId, Is.Not.EqualTo(neighbor.PlacementId));
                Assert.That(first.ProfileFingerprint, Has.Length.EqualTo(64));
                Assert.That(first.ProfileFingerprint, Is.EqualTo(environment.ContentProfileFingerprint));
                Assert.That(neighbor.ProfileFingerprint, Is.EqualTo(first.ProfileFingerprint));
                Assert.That(first.FallbackReason, Is.Null.Or.Empty);
                Assert.That(neighbor.FallbackReason, Is.Null.Or.Empty);
                Assert.That(preview.isDirty, Is.EqualTo(dirty));
                return (first, neighbor);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        private static GameAssetAuthoring[] GetPlacements(Scene scene) => scene.GetRootGameObjects().OrderBy(root => root.name, StringComparer.Ordinal).Select(root => root.GetComponent<GameAssetAuthoring>()).ToArray();

        private static GameAsset Resolve(GameAssetAuthoring authoring, PrefabGameAssetDefinitions definitions, GameAssetLibraryLock library, out GameAssetKey key)
        {
            Assert.That(definitions.TryResolveReference(authoring, out var reference), Is.True);
            key = reference.RequestedKey;
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(key, library, out var asset), Is.True);
            return (GameAsset)asset;
        }

        private static void AssertValues(GameAsset asset, int value, int x, int y, int baseOnly)
        {
            var component = (NativePlacementOverrideTest_GAC)asset.Components.Single();
            Assert.That((component.Value, component.X, component.Y, component.BaseOnly), Is.EqualTo((value, x, y, baseOnly)));
        }

        private static void AssertDecision(NativePrefabContentResolution resolution, string path, NativePrefabFieldOrigin origin, string value, bool applied, params string[] conflicts)
        {
            var decision = resolution.Fields.Single(field => field.Path == path && field.Origin == origin);
            Assert.That(decision.AuthoredValueJson, Is.EqualTo(value));
            Assert.That(decision.Applied, Is.EqualTo(applied));
            Assert.That(decision.ConflictingPaths, Is.EquivalentTo(conflicts));
        }

        private static GameAssetKey NativeKey(string key) => new(PrefabGameAssetDefinitions.MOD, PrefabGameAssetDefinitions.TYPE, key, PrefabGameAssetDefinitions.VERSION);

        private static GameAssetKey ModDocumentKey(string module) => new(module, "data", "overlay", "1.0.0");
    }
}
#endif
