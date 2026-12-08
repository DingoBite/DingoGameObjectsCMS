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
using DingoGameObjectsCMS.Protocol;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;
using DingoGameObjectsCMS.Stores;
using DingoUnityExtensions;
using Newtonsoft.Json.Linq;
using DingoGameObjectsCMS.Tests.Fixtures;
using NUnit.Framework;
using UnityEditor;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Hash128 = UnityEngine.Hash128;
using World = Unity.Entities.World;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class PrefabGameAssetLibraryIntegrationTests
    {
        private PrefabGameAssetTestAssets _assets;
        private PrefabGameAssetIndex _index;
        private PrefabGameAssetDefinitions _definitions;
        private GameAssetTemplateCache _templates;
        private string _packageRoot;
        private readonly List<GameAssetScriptableObject> _moduleAssets = new();

        [SetUp]
        public void SetUp()
        {
            _assets = new PrefabGameAssetTestAssets();
            _index = ScriptableObject.CreateInstance<PrefabGameAssetIndex>();
            _templates = CreateTemplates();
            _packageRoot = Path.Combine(Path.GetTempPath(), nameof(PrefabGameAssetLibraryIntegrationTests) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_packageRoot);
        }

        [TearDown]
        public void TearDown()
        {
            _templates.Clear();
            _definitions?.Dispose();
            foreach (var asset in _moduleAssets)
            {
                if (asset != null)
                    UnityEngine.Object.DestroyImmediate(asset);
            }
            _moduleAssets.Clear();
            UnityEngine.Object.DestroyImmediate(_index);
            _assets.Dispose();
            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var packageRoot = Path.GetFullPath(_packageRoot);
            Assert.That(packageRoot.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase), Is.True);
            if (Directory.Exists(packageRoot))
                Directory.Delete(packageRoot, true);
        }

        [Test]
        public void ReadablePrefabRequestsResolveTheCanonicalAssetAndUseOneCatalogIdentity()
        {
            var authoring = _assets.CreatePrefab("readable-root");
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            var canonical = new GameAssetKey("_p_unity", "training-prop", guid, "0.0.0");
            var readable = new GameAssetKey("_p_unity", "training-prop", "Training-Crate", "0.0.0");
            var latest = new GameAssetKey("_p_unity", "training-prop", "training-crate", string.Empty);
            var unknown = new GameAssetKey("_p_unity", "training-prop", "training-crate", "9.0.0");
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "native-content-hash", " training-crate ") });

            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var library = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var blueprint = _templates.ResolveStrict(new GameAssetReference(canonical), library);
            Assert.That(_definitions.TryResolveRootKey(readable, out var target), Is.True);
            Assert.That(target, Is.EqualTo(canonical));
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(readable, library, out var asset), Is.True);
            Assert.That(asset.Key, Is.EqualTo(canonical));
            Assert.That(asset.GUID, Is.EqualTo(Hash128.Parse(guid)));
            Assert.That(_templates.ResolveStrict(new GameAssetReference(readable), library), Is.SameAs(blueprint));
            Assert.That(_templates.ResolveStrict(new GameAssetReference(latest), library), Is.SameAs(blueprint));
            Assert.That(library.ResolveAssetIndex(readable), Is.EqualTo(library.ResolveAssetIndex(canonical)));
            Assert.That(RuntimeSessionAssetCatalog.FromLock(library).ManifestEntries.Count, Is.EqualTo(1));
            Assert.That(_definitions.TryResolveRootKey(unknown, out _), Is.False);
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(unknown, library, out _), Is.False);

            var unregistered = new GameAssetLibraryLock();
            Assert.That(library.TryGet(canonical, out var entry), Is.True);
            unregistered.Set(readable, entry);
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(readable, unregistered.Seal(), out _), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CollidingReadablePrefabKeysDoNotShadowCanonicalRoots(bool collidesWithGuid)
        {
            var first = _assets.CreatePrefab("first-readable-root");
            var second = _assets.CreatePrefab("second-readable-root");
            var firstGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(first));
            var secondGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(second));
            var readable = collidesWithGuid ? secondGuid : "shared-prefab";
            var firstDeclaration = collidesWithGuid ? $" {secondGuid.ToUpperInvariant()} " : readable;
            _index.ReplaceEntries(new[]
            {
                new PrefabGameAssetIndexEntry(firstGuid, first, "first-content-hash", firstDeclaration),
                new PrefabGameAssetIndexEntry(secondGuid, second, "second-content-hash", collidesWithGuid ? null : " Shared-Prefab ")
            });
            LogAssert.Expect(LogType.Error, new Regex(collidesWithGuid ? "Readable prefab key .* conflicts with a reserved GameAsset address" : "Readable prefab key .* is declared by multiple prefab GUIDs"));

            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var library = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var alias = new GameAssetKey("_p_unity", "training-prop", readable, "0.0.0");
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(alias, library, out var resolved), Is.EqualTo(collidesWithGuid));
            if (collidesWithGuid)
            {
                Assert.That(resolved.GUID, Is.EqualTo(Hash128.Parse(secondGuid)));
                Assert.That(_definitions.TryResolveRootKey(alias, out var canonical), Is.True);
                Assert.That(canonical, Is.EqualTo(alias));
            }
            var firstCanonical = new GameAssetKey("_p_unity", "training-prop", firstGuid, "0.0.0");
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(firstCanonical, library, out _), Is.True);
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(new GameAssetKey("_p_unity", "training-prop", secondGuid, "0.0.0"), library, out _), Is.True);
            Assert.That(_definitions.TryReadPreparedNativePrefab(firstCanonical, null, null, null, out var rejectedAlias), Is.True);
            Assert.That(rejectedAlias.ReadableKey, Is.Null);
        }

        [Test]
        public void ReadablePrefabKeysAreScopedBySemanticType()
        {
            var prop = _assets.CreatePrefab("typed-prop");
            var door = _assets.CreatePrefab("typed-door", assetType: "door");
            var propGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(prop));
            var doorGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(door));
            const string alias = "training";
            _index.ReplaceEntries(new[]
            {
                new PrefabGameAssetIndexEntry(propGuid, prop, "prop-hash", alias),
                new PrefabGameAssetIndexEntry(doorGuid, door, "door-hash", alias)
            });

            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var library = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var propAlias = new GameAssetKey("_p_unity", "training-prop", alias, "0.0.0");
            var doorAlias = new GameAssetKey("_p_unity", "door", alias, "0.0.0");
            Assert.That(library.TryGet(propAlias, out var propEntry), Is.True);
            Assert.That(library.TryGet(doorAlias, out var doorEntry), Is.True);
            Assert.That(propEntry.ResolvedKey, Is.EqualTo(new GameAssetKey("_p_unity", "training-prop", propGuid, "0.0.0")));
            Assert.That(doorEntry.ResolvedKey, Is.EqualTo(new GameAssetKey("_p_unity", "door", doorGuid, "0.0.0")));
            Assert.That(_definitions.TryResolveRootKey(new GameAssetKey("_p_unity", "door", propGuid, "0.0.0"), out _), Is.False);
        }

        [Test]
        public void PreparedReadsShareProfileAndKeepEarlierAliasWhenTheIndexRenamesIt()
        {
            using var componentTypes = RuntimeComponentTypeRegistry.InitializeScoped(new Manifest { Version = RuntimeComponentTypeRegistry.CURRENT_MANIFEST_VERSION, Types = new List<Entry>() });
            var authoring = _assets.CreatePrefab("prepared-readable-root");
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            var canonical = new GameAssetKey("_p_unity", "training-prop", guid, "0.0.0");
            var original = new GameAssetKey("_p_unity", "training-prop", "reading-original", "0.0.0");
            var renamed = new GameAssetKey("_p_unity", "training-prop", "reading-renamed", string.Empty);
            var codecs = new RuntimePatchCodecRegistry("prepared-readable-root");
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "same-native-content-hash", original.Key) });

            using var earlier = new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, Array.Empty<ModPackage>(), _index);
            using var repeated = new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, Array.Empty<ModPackage>(), _index);
            Assert.That(earlier.TryReadPreparedNativePrefab(canonical, null, null, out var canonicalRead), Is.True);
            Assert.That(earlier.TryReadPreparedNativePrefab(original, null, null, out var aliasRead), Is.True);
            Assert.That(aliasRead.SourceKey, Is.EqualTo(canonical));
            Assert.That(canonicalRead.ReadableKey, Is.EqualTo(original));
            Assert.That(aliasRead.ReadableKey, Is.EqualTo(original));
            Assert.That(aliasRead.Source, Is.SameAs(canonicalRead.Source));
            Assert.That(aliasRead.Effective, Is.SameAs(canonicalRead.Effective));
            Assert.That(aliasRead.ProfileFingerprint, Has.Length.EqualTo(64));
            Assert.That(aliasRead.ProfileFingerprint, Is.EqualTo(canonicalRead.ProfileFingerprint).And.EqualTo(repeated.ContentProfileFingerprint));

            Assert.That(_index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "same-native-content-hash", renamed.Key) }), Is.True);
            using var successor = new GameAssetRuntimeEnvironment(codecs, RuntimeTemplatePatchCodecContext.Instance, Array.Empty<ModPackage>(), _index);
            Assert.That(successor.TryReadPreparedNativePrefab(renamed, null, null, out var renamedRead), Is.True);
            Assert.That(renamedRead.SourceKey, Is.EqualTo(canonical));
            Assert.That(renamedRead.ReadableKey, Is.EqualTo(new GameAssetKey(renamed.Mod, renamed.Type, renamed.Key, "0.0.0")));
            Assert.That(renamedRead.Source.GUID, Is.EqualTo(aliasRead.Source.GUID));
            Assert.That(renamedRead.ProfileFingerprint, Is.Not.EqualTo(aliasRead.ProfileFingerprint));
            Assert.That(earlier.LibraryLock.TryGet(canonical, out var earlierEntry), Is.True);
            Assert.That(successor.LibraryLock.TryGet(canonical, out var successorEntry), Is.True);
            Assert.That(successorEntry.MaterializedContentHash, Is.EqualTo(earlierEntry.MaterializedContentHash));
            Assert.That(earlier.LibraryLock.TryGetMod("_p_unity", out var earlierModule), Is.True);
            Assert.That(successor.LibraryLock.TryGetMod("_p_unity", out var successorModule), Is.True);
            Assert.That(successorModule.ContentHash, Is.Not.EqualTo(earlierModule.ContentHash));
            Assert.That(successor.TryReadPreparedNativePrefab(original, null, null, out var missing), Is.False);
            Assert.That(missing.FallbackReason, Is.Not.Empty);
            Assert.That(earlier.TryReadPreparedNativePrefab(renamed, null, null, out _), Is.False);
            Assert.That(earlier.TryReadPreparedNativePrefab(original, null, null, out var captured), Is.True);
            Assert.That(captured.ProfileFingerprint, Is.EqualTo(aliasRead.ProfileFingerprint));
            Assert.That(captured.ReadableKey, Is.EqualTo(original));
            Assert.That(captured.Effective, Is.SameAs(aliasRead.Effective));
        }

        [Test]
        public void NativeAndJsonDefinitionsMountBeforeSealAndResolveExactAndLatestRequests()
        {
            var authoring = PrepareNative("native");
            var reference = new PrefabGameAssetReference(authoring);
            Assert.That(_definitions.TryResolveReference(reference, out var nativeReference), Is.True);
            var legacyKey = new GameAssetKey("base", "data", "legacy", "1.0.0");
            var package = CreatePackage(legacyKey, Hash128.Compute("legacy-json-definition"));

            var library = GameAssetLibraryLockBuilder.Build(_templates, new[] { package }, _definitions);

            Assert.That(library.IsReadOnly, Is.True);
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(nativeReference.RequestedKey, library, out var native), Is.True);
            Assert.That(native.Key, Is.EqualTo(nativeReference.RequestedKey));
            Assert.That(native.GUID, Is.EqualTo(Hash128.Parse(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring)))));
            var latest = new GameAssetKey(native.Key.Mod, native.Key.Type, native.Key.Key, string.Empty);
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(latest, library, out var latestAsset), Is.True);
            Assert.That(latestAsset, Is.SameAs(native));
            Assert.That(GameAssetLibraryLockBuilder.TryResolve(legacyKey, library, out var legacy), Is.True);
            Assert.That(legacy.Key, Is.EqualTo(legacyKey));
            Assert.That(library.TryGetMod("_p_unity", out var nativeMod), Is.True);
            Assert.That(nativeMod.ContentHash, Has.Length.EqualTo(64));
            var repeated = GameAssetLibraryLockBuilder.Build(CreateTemplates(), new[] { package }, _definitions);
            Assert.That(repeated.TryGetMod("_p_unity", out var repeatedMod), Is.True);
            Assert.That(repeatedMod.ContentHash, Is.EqualTo(nativeMod.ContentHash));
            Assert.That(library.TryGetMod("base", out _), Is.True);

            var catalog = RuntimeSessionAssetCatalog.FromLock(library);
            Assert.That(catalog.ManifestEntries.Count, Is.EqualTo(2), "Exact and latest aliases must share one network asset identity.");
            Assert.That(catalog.ManifestEntries.Any(entry => entry.AssetGuid == native.GUID.ToString()), Is.True);
        }

        [Test]
        public void NativeOnlyLockMaterializesExactPrefabOriginAndIndependentInstances()
        {
            var authoring = PrepareNative("materialization");
            Assert.That(_definitions.TryResolveReference(new PrefabGameAssetReference(authoring), out var reference), Is.True);
            var library = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var firstGuid = Hash128.Compute("first-native-runtime-instance");
            var secondGuid = Hash128.Compute("second-native-runtime-instance");

            var first = _templates.Materialize(GameAssetInstanceFactory.Create(reference, firstGuid), library);
            var second = _templates.Materialize(GameAssetInstanceFactory.Create(reference, secondGuid), library);

            Assert.That(first.GUID, Is.EqualTo(firstGuid));
            Assert.That(second.GUID, Is.EqualTo(secondGuid));
            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(first.Origin.InstanceGuid, Is.EqualTo(firstGuid));
            Assert.That(first.Origin.Asset.ExactKey, Is.EqualTo(reference.RequestedKey));
            Assert.That(first.Origin.Asset.AssetGuid, Is.EqualTo(Hash128.Parse(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring)))));
            Assert.That(first.Origin.Asset.MaterializedContentHash, Is.Not.Empty);
            Assert.That(first.RuntimeGameAssetIdentity.AssetIndex, Is.EqualTo(second.RuntimeGameAssetIdentity.AssetIndex));
            Assert.That(_templates.ResolveStrict(reference, library).Asset.MaterializedContentHash, Is.EqualTo(first.Origin.Asset.MaterializedContentHash));
        }

        [Test]
        public void ComparisonMatchesNativeAndJsonSnapshotsWithoutReadingLiveDefinitions()
        {
            PrepareNative("comparison-mixed");
            var jsonKey = new GameAssetKey("base", "data", "comparison-json", "1.0.0");
            var package = CreatePackage(jsonKey, Hash128.Compute("comparison-json-definition"));
            var locked = GameAssetLibraryLockBuilder.Build(_templates, new[] { package }, _definitions);
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var currentDefinitions, out var error), Is.True, error);
            var currentTemplates = CreateTemplates();
            try
            {
                var current = GameAssetLibraryLockBuilder.Build(currentTemplates, new[] { package }, currentDefinitions);
                Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current).Issues, Is.Empty);

                currentDefinitions.Dispose();
                _definitions.Dispose();
                Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current).Issues, Is.Empty,
                    "A comparison reads captured key/GUID/hash metadata, even after temporary definition SOs are released.");
            }
            finally
            {
                currentTemplates.Clear();
                currentDefinitions.Dispose();
            }
        }

        [Test]
        public void ComparisonReportsRemovedNativeModuleAndDefinitions()
        {
            PrepareNative("comparison-deleted");
            var locked = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var current = new GameAssetLibraryLock().Seal();

            var report = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current);

            Assert.That(report.Issues.Select(issue => issue.Kind).Distinct(), Is.EquivalentTo(new[]
            {
                GameAssetLibraryLockIssueKinds.MISSING_MOD,
                GameAssetLibraryLockIssueKinds.IDENTITY_MISSING_IN_CURRENT_LIBRARY,
                GameAssetLibraryLockIssueKinds.MISSING_GUID,
                GameAssetLibraryLockIssueKinds.MISSING_RESOLVED_KEY,
            }));
            Assert.That(report.Issues.Single(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MISSING_MOD).Mod,
                Is.EqualTo(PrefabGameAssetDefinitions.MOD));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ComparisonReportsNativeGuidAndKeyChanges(bool changeGuid, bool changeKey)
        {
            PrepareNative("comparison-identity");
            var locked = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var original = locked.Entries.Values.First();
            var changedKey = changeKey
                ? new GameAssetKey(original.ResolvedKey.Mod, original.ResolvedKey.Type, Hash128.Compute("replacement-native-prefab").ToString(), original.ResolvedKey.Version)
                : original.ResolvedKey;
            var changedGuid = changeGuid ? Hash128.Compute("replacement-native-guid") : original.ResolvedGuid;
            var current = CreateComparisonSnapshot(locked, new GameAssetLibraryLockEntry(changedKey, changedGuid, original.MaterializedContentHash));

            var report = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current);
            var kinds = report.Issues.Select(issue => issue.Kind).Distinct().ToArray();

            Assert.That(kinds.Contains(GameAssetLibraryLockIssueKinds.MISSING_GUID), Is.EqualTo(changeGuid));
            Assert.That(kinds.Contains(GameAssetLibraryLockIssueKinds.MISSING_RESOLVED_KEY), Is.EqualTo(changeKey));
            Assert.That(kinds.Contains(GameAssetLibraryLockIssueKinds.IDENTITY_MISSING_IN_CURRENT_LIBRARY), Is.EqualTo(changeKey));
            Assert.That(kinds.Contains(GameAssetLibraryLockIssueKinds.GUID_KEY_MISMATCH), Is.EqualTo(changeGuid != changeKey));
            Assert.That(kinds, Does.Not.Contain(GameAssetLibraryLockIssueKinds.MISSING_MOD));
            Assert.That(kinds, Does.Not.Contain(GameAssetLibraryLockIssueKinds.CONTENT_HASH_MISMATCH));
            if (changeGuid != changeKey)
            {
                var mismatch = report.Issues.First(issue => issue.Kind == GameAssetLibraryLockIssueKinds.GUID_KEY_MISMATCH);
                Assert.That(mismatch.CurrentResolvedKey, Is.EqualTo(changedKey));
                Assert.That(mismatch.CurrentResolvedGuid, Is.EqualTo(changedGuid));
            }
        }

        [Test]
        public void ComparisonReportsMaterializedContentChangesWithBothCapturedHashes()
        {
            PrepareNative("comparison-content");
            var locked = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var original = locked.Entries.Values.First();
            var changedHash = new string('a', 64);
            Assert.That(changedHash, Is.Not.EqualTo(original.MaterializedContentHash));
            var current = CreateComparisonSnapshot(locked, new GameAssetLibraryLockEntry(original.ResolvedKey, original.ResolvedGuid, changedHash));

            var report = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current);

            Assert.That(report.Issues, Is.Not.Empty);
            Assert.That(report.Issues.All(issue => issue.Kind == GameAssetLibraryLockIssueKinds.CONTENT_HASH_MISMATCH), Is.True);
            foreach (var issue in report.Issues)
            {
                Assert.That(issue.LockedResolvedKey, Is.EqualTo(original.ResolvedKey));
                Assert.That(issue.CurrentResolvedKey, Is.EqualTo(original.ResolvedKey));
                Assert.That(issue.LockedResolvedGuid, Is.EqualTo(original.ResolvedGuid));
                Assert.That(issue.CurrentResolvedGuid, Is.EqualTo(original.ResolvedGuid));
                Assert.That(issue.LockedContentHash, Is.EqualTo(original.MaterializedContentHash));
                Assert.That(issue.CurrentContentHash, Is.EqualTo(changedHash));
            }
        }

        [Test]
        public void ComparisonReportsRemovedDerivedInstanceKeysAndNativeModuleChanges()
        {
            var authoring = PrepareNative("comparison-overrides", new PrefabAuthoringAlpha_GAC { Value = 5 });
            _definitions.Dispose();
            _index.ReplaceOverrides(new[] { CreateComparisonOverride(authoring, 25) });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var locked = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            Assert.That(locked.Entries.Values.Any(entry => GameAssetDerivedIdentity.IsDerived(entry.ResolvedKey)), Is.True);
            _index.ReplaceOverrides(new[] { CreateComparisonOverride(authoring, 50) });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var currentDefinitions, out error), Is.True, error);
            var currentTemplates = CreateTemplates();
            try
            {
                var current = GameAssetLibraryLockBuilder.Build(currentTemplates, Array.Empty<ModPackage>(), currentDefinitions);
                var report = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current);

                Assert.That(report.Issues.Select(issue => issue.Kind), Is.EquivalentTo(new[]
                {
                    GameAssetLibraryLockIssueKinds.MOD_CHANGED,
                    GameAssetLibraryLockIssueKinds.IDENTITY_MISSING_IN_CURRENT_LIBRARY,
                    GameAssetLibraryLockIssueKinds.MISSING_GUID,
                    GameAssetLibraryLockIssueKinds.MISSING_RESOLVED_KEY,
                }));
                Assert.That(report.Issues.Single(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MOD_CHANGED).Mod,
                    Is.EqualTo(PrefabGameAssetDefinitions.MOD));
                Assert.That(report.Issues.Where(issue => issue.Kind != GameAssetLibraryLockIssueKinds.MOD_CHANGED)
                    .All(issue => GameAssetDerivedIdentity.IsDerived(issue.LockedResolvedKey)), Is.True);
            }
            finally
            {
                currentTemplates.Clear();
                currentDefinitions.Dispose();
            }
        }

        [Test]
        public void NativePrefabOriginSurvivesBinaryBaselineAndReplicaMaterialization()
        {
            var authoring = PrepareNative("replica");
            Assert.That(_definitions.TryResolveReference(new PrefabGameAssetReference(authoring), out var reference), Is.True);
            var serverLibrary = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var serverCatalog = RuntimeSessionAssetCatalog.FromLock(serverLibrary);
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var clientDefinitions, out var error), Is.True, error);
            var clientTemplates = CreateTemplates();
            var clientLibrary = GameAssetLibraryLockBuilder.Build(clientTemplates, Array.Empty<ModPackage>(), clientDefinitions);
            var clientCatalog = RuntimeSessionAssetCatalog.FromLock(clientLibrary);
            try
            {
                using var scope = new RuntimeSessionTestScope(RuntimeExecutionRole.ServerAuthoritative, preserveInstalledRuntimeTypes: true);
                var client = scope.AddPeer(RuntimeExecutionRole.ClientReplica);
                var world = client.World;
                var storeId = new FixedString32Bytes("native-prefab-replica");
                var server = scope.Session.Stores.GetOrAddRuntimeStore(storeId);
                var instanceGuid = Hash128.Compute("native-prefab-replica-instance");
                var original = server.Spawn(GameAssetInstanceFactory.Create(reference, instanceGuid), serverLibrary, _templates);
                server.FlushToQuiescence();
                var policies = new RuntimeReplicationPolicyRegistry();
                policies.Seal(Array.Empty<uint>());
                var baseline = RuntimeStoreBaselineBuilder.Build(server, serverCatalog, 1, _templates, serverLibrary, RuntimeTemplatePatchCodecContext.Instance, policies);
                var codec = new RuntimeStoreBaselineCodec(_templates.CodecRegistry);
                var bytes = codec.Encode(baseline);
                var spawnFactory = new RuntimeReplicaBaselineSpawnFactory(clientCatalog, clientLibrary, clientTemplates, policies);
                var staging = new RuntimeReplicaStagingRealms(client);
                var stager = RuntimeReplicaBaselineStager.ForSession(client, codec, spawnFactory, staging);
                var stage = stager.Prepare(bytes);
                stage.Build();
                var replica = stage.Publish();

                Assert.That(replica.TryTakeRO(original.InstanceId, out var restored), Is.True);
                Assert.That(restored.GUID, Is.EqualTo(instanceGuid));
                Assert.That(restored.Origin.InstanceGuid, Is.EqualTo(instanceGuid));
                Assert.That(restored.Origin.Asset.ExactKey, Is.EqualTo(reference.RequestedKey));
                Assert.That(restored.Origin.Asset.AssetGuid, Is.EqualTo(original.Origin.Asset.AssetGuid));
                Assert.That(restored.Origin.Asset.MaterializedContentHash, Is.EqualTo(original.Origin.Asset.MaterializedContentHash));
                Assert.That(restored.RuntimeGameAssetIdentity.AssetIndex, Is.EqualTo(original.RuntimeGameAssetIdentity.AssetIndex));
                Assert.That(restored.HasEntityProjection, Is.True, "Baseline staging projects ordinary replica objects into the supplied ECS world.");
                Assert.That(replica.TryGetEntity(restored.InstanceId, out var entity), Is.True);
                Assert.That(world.EntityManager.Exists(entity), Is.True);
                Assert.That(world.EntityManager.GetComponentData<RuntimeInstance>(entity).Id, Is.EqualTo(restored.InstanceId));
                Assert.That(world.EntityManager.GetComponentData<RuntimeInstance>(entity).StoreId, Is.EqualTo(replica.Id));
            }
            finally
            {
                clientTemplates.Clear();
                clientDefinitions.Dispose();
            }
        }

        [Test]
        public void PreparedDefinitionValuesAndNativeHashRemainFixedUntilAnotherPreparation()
        {
            var authoring = PrepareNative("frozen", new PrefabAuthoringAlpha_GAC { Value = 5 });
            var originalHash = _definitions.NativeContentHash;
            var originalAsset = _definitions.Assets.Single();
            ((PrefabAuthoringAlpha_GAC)authoring.Components.Single()).Value = 99;
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "changed-definition-hash") });

            Assert.That(_definitions.NativeContentHash, Is.EqualTo(originalHash));
            Assert.That(((PrefabAuthoringAlpha_GAC)originalAsset.Components.Single()).Value, Is.EqualTo(5));
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var next, out var error), Is.True, error);
            try
            {
                Assert.That(next.NativeContentHash, Is.Not.EqualTo(originalHash));
                Assert.That(((PrefabAuthoringAlpha_GAC)next.Assets.Single().Components.Single()).Value, Is.EqualTo(99));
                Assert.That(next.Assets.Single(), Is.Not.SameAs(originalAsset));
            }
            finally
            {
                next.Dispose();
            }
        }

        [Test]
        public void NativeHashIsIndependentOfInputOrderAndChangesWhenResourceMetadataChanges()
        {
            var first = _assets.CreatePrefab("hash-first");
            var second = _assets.CreatePrefab("hash-second");
            var firstGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(first));
            var secondGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(second));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(firstGuid, first, "first-resource-hash"), new PrefabGameAssetIndexEntry(secondGuid, second, "second-resource-hash") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var before = _definitions.NativeContentHash;
            Assert.That(before, Has.Length.EqualTo(64));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(secondGuid, second, "second-resource-hash"), new PrefabGameAssetIndexEntry(firstGuid, first, "first-resource-hash") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var reordered, out error), Is.True, error);
            try
            {
                Assert.That(reordered.NativeContentHash, Is.EqualTo(before));
            }
            finally
            {
                reordered.Dispose();
            }
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(firstGuid, first, "changed-resource-hash"), new PrefabGameAssetIndexEntry(secondGuid, second, "second-resource-hash") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var changed, out error), Is.True, error);
            try
            {
                Assert.That(changed.NativeContentHash, Is.Not.EqualTo(before));
            }
            finally
            {
                changed.Dispose();
            }
        }

        [Test]
        public void ResourceOnlyChangesModifyNativeModuleIdentityWithoutChangingRuntimeBaselineHash()
        {
            var authoring = PrepareNative("resource-only");
            var firstLibrary = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var reference = new PrefabGameAssetReference(authoring);
            Assert.That(_definitions.TryResolveReference(reference, out var request), Is.True);
            Assert.That(firstLibrary.TryGet(request.RequestedKey, out var firstEntry), Is.True);
            Assert.That(firstLibrary.TryGetMod("_p_unity", out var firstMod), Is.True);
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "resource-only-change") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var second, out var error), Is.True, error);
            try
            {
                var secondLibrary = GameAssetLibraryLockBuilder.Build(CreateTemplates(), Array.Empty<ModPackage>(), second);
                Assert.That(secondLibrary.TryGet(request.RequestedKey, out var secondEntry), Is.True);
                Assert.That(secondLibrary.TryGetMod("_p_unity", out var secondMod), Is.True);
                Assert.That(secondEntry.MaterializedContentHash, Is.EqualTo(firstEntry.MaterializedContentHash));
                Assert.That(secondMod.ContentHash, Is.Not.EqualTo(firstMod.ContentHash));
                Assert.That(_definitions.NativeContentHash, Is.Not.EqualTo(second.NativeContentHash));
                var report = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(firstLibrary, secondLibrary);
                Assert.That(report.Issues.Select(issue => issue.Kind), Is.EqualTo(new[] { GameAssetLibraryLockIssueKinds.MOD_CHANGED }),
                    "A captured resource change must not report native definitions as missing or their unchanged runtime baselines as modified.");
                Assert.That(report.Issues[0].Mod, Is.EqualTo(PrefabGameAssetDefinitions.MOD));
            }
            finally
            {
                second.Dispose();
            }
        }

        [Test]
        public void NativeMountRequiresCapturedContentHashes()
        {
            var authoring = _assets.CreatePrefab("missing-hash");
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring) });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            Assert.Throws<InvalidOperationException>(() => GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions));
        }

        [TestCase("_p_unity")]
        [TestCase("_P_UNITY")]
        public void JsonModulesCannotUseReservedNativeModuleIdentity(string module)
        {
            PrepareNative("reserved-module");
            var package = CreatePackage(new GameAssetKey(module, "data", "shadow", "1.0.0"), Hash128.Compute("reserved-json-definition"));
            var error = Assert.Throws<InvalidOperationException>(() => GameAssetLibraryLockBuilder.Build(_templates, new[] { package }, _definitions));
            Assert.That(error.Message, Does.Contain("_p_unity").IgnoreCase);
        }

        [Test]
        public void JsonAndNativeDefinitionsCannotShareAnAssetGuid()
        {
            var authoring = PrepareNative("guid-collision");
            var nativeGuid = Hash128.Parse(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring)));
            var package = CreatePackage(new GameAssetKey("base", "data", "shadow", "1.0.0"), nativeGuid);
            var error = Assert.Throws<InvalidOperationException>(() => GameAssetLibraryLockBuilder.Build(_templates, new[] { package }, _definitions));
            Assert.That(error.Message, Does.Contain(nativeGuid.ToString()));
        }

        [Test]
        public void DisposedDefinitionsCannotBeMountedAndDoNotDestroyNativePrefabAssets()
        {
            var authoring = PrepareNative("disposed-mount");
            var owned = _definitions.Assets.ToArray();
            _definitions.Dispose();
            Assert.That(authoring != null, Is.True);
            Assert.That(_index != null, Is.True);
            Assert.That(owned.All(asset => asset == null), Is.True);
            Assert.Throws<ObjectDisposedException>(() => GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions));
        }

        [Test]
        public void ExplicitCatalogComparisonAcceptsNativePackagedAndDerivedEntriesWithoutGlobalRegistration()
        {
            var source = PrepareNative("compare-native", new PrefabAuthoringAlpha_GAC { Value = 5 });
            var json = GameAssetDocumentComposer.CanonicalizeOverrides(new GameAssetOverrides { OverrideComponents = new List<JObject> { new() { ["$type"] = nameof(PrefabAuthoringAlpha_GAC), ["Value"] = 25 } } });
            _index.ReplaceOverrides(new[] { new PrefabGameAssetOverrideEntry("compare-instance", source, new[] { new PrefabAuthoringAlpha_GAC { Value = 25 } }, json, "compare-override-content") });
            _definitions.Dispose();
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            var package = CreatePackage(new GameAssetKey("comparison-package", "data", "retained", "1.0.0"), Hash128.Compute("comparison-package"));
            var locked = GameAssetLibraryLockBuilder.Build(_templates, new[] { package }, _definitions);
            var currentTemplates = CreateTemplates();
            try
            {
                var current = GameAssetLibraryLockBuilder.Build(currentTemplates, new[] { package }, _definitions);
                Assert.That(current.Entries.Values.Any(entry => GameAssetDerivedIdentity.IsDerived(entry.ResolvedKey)), Is.True);
                _definitions.Dispose();

                Assert.That(GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current).Issues, Is.Empty, "Comparison uses captured metadata, including exact derived entries, after definition resources retire.");
            }
            finally
            {
                currentTemplates.Clear();
            }
        }

        [Test]
        public void ExplicitCatalogComparisonReportsNativeResourceChangesAndMissingNativeDefinitions()
        {
            var source = PrepareNative("compare-resource");
            var locked = GameAssetLibraryLockBuilder.Build(_templates, Array.Empty<ModPackage>(), _definitions);
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, source, "changed-native-resource-content") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out var next, out var error), Is.True, error);
            var currentTemplates = CreateTemplates();
            try
            {
                var current = GameAssetLibraryLockBuilder.Build(currentTemplates, Array.Empty<ModPackage>(), next);
                var changed = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current).Issues;
                Assert.That(changed.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MOD_CHANGED && issue.Mod == PrefabGameAssetDefinitions.MOD), Is.True);
                Assert.That(changed.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.CONTENT_HASH_MISMATCH), Is.False, "A resource-only change can preserve its GRC baseline while changing native content identity.");

                var missing = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, new GameAssetLibraryLock().Seal()).Issues;
                Assert.That(missing.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MISSING_MOD && issue.Mod == PrefabGameAssetDefinitions.MOD), Is.True);
                Assert.That(missing.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MISSING_RESOLVED_KEY), Is.True);
                Assert.That(missing.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MISSING_GUID), Is.True);
            }
            finally
            {
                currentTemplates.Clear();
                next.Dispose();
            }
        }

        [Test]
        public void ExplicitCatalogComparisonChecksPackagedAndDerivedMaterializedHashesAndGuidChanges()
        {
            var rootKey = new GameAssetKey("package", "data", "root", "1.0.0");
            var derivedKey = new GameAssetKey(PrefabGameAssetDefinitions.MOD, "training-prop", "definition#snapshot", "0.0.0");
            var rootGuid = Hash128.Compute("comparison-root");
            var derivedGuid = Hash128.Compute("comparison-derived");
            var locked = new GameAssetLibraryLock();
            locked.SetMod(new GameAssetLibraryLockMod("package", 1, "same-generation", "before-package"));
            locked.Set(rootKey, new GameAssetLibraryLockEntry(rootKey, rootGuid, "before-root"));
            locked.Set(derivedKey, new GameAssetLibraryLockEntry(derivedKey, derivedGuid, "before-derived"));
            locked.Seal();
            var current = new GameAssetLibraryLock();
            current.SetMod(new GameAssetLibraryLockMod("package", 1, "same-generation", "after-package"));
            current.Set(rootKey, new GameAssetLibraryLockEntry(rootKey, Hash128.Compute("replacement-root"), "after-root"));
            current.Set(derivedKey, new GameAssetLibraryLockEntry(derivedKey, derivedGuid, "after-derived"));
            current.Seal();

            var issues = GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current).Issues;

            Assert.That(issues.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.MOD_CHANGED && issue.Mod == "package"), Is.True);
            Assert.That(issues.Any(issue => issue.Kind == GameAssetLibraryLockIssueKinds.GUID_KEY_MISMATCH && issue.LockedResolvedKey == rootKey), Is.True);
            Assert.That(issues.Count(issue => issue.Kind == GameAssetLibraryLockIssueKinds.CONTENT_HASH_MISMATCH), Is.EqualTo(2));
            Assert.That(issues.Single(issue => issue.Kind == GameAssetLibraryLockIssueKinds.CONTENT_HASH_MISMATCH && issue.LockedResolvedKey == derivedKey).CurrentContentHash, Is.EqualTo("after-derived"));
            Assert.Throws<InvalidOperationException>(() => GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, new GameAssetLibraryLock()));
        }

        private GameAssetAuthoring PrepareNative(string name, GameAssetComponent component = null)
        {
            var authoring = _assets.CreatePrefab(name, new[] { component ?? new PrefabAuthoringBeta_GAC() });
            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(authoring));
            _index.ReplaceEntries(new[] { new PrefabGameAssetIndexEntry(guid, authoring, "initial-" + name + "-content-hash") });
            Assert.That(PrefabGameAssetDefinitions.TryPrepare(_index, out _definitions, out var error), Is.True, error);
            return authoring;
        }

        private ModPackage CreatePackage(GameAssetKey key, Hash128 guid)
        {
            var moduleRoot = Path.Combine(_packageRoot, key.Mod);
            var relativePath = $"{key.Type}/{key.Key}/{key.Key}@{key.Version}.json";
            var path = Path.Combine(moduleRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var source = ScriptableObject.CreateInstance<GameAsset>();
            try
            {
                source.ResetToDefault(key, guid);
                File.WriteAllText(path, source.ToJson());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
            }
            var manifest = new JObject
            {
                ["Mod"] = key.Mod,
                ["ManifestVersion"] = 1,
                ["GeneratedUtc"] = "2026-10-03T00:00:00Z",
                ["Assets"] = new JArray { new JObject { ["Key"] = JObject.FromObject(key, GameAssetJson.JsonSerializer), ["GUID"] = guid.ToString(), ["RelativeJsonPath"] = relativePath } },
            };
            File.WriteAllText(Path.Combine(moduleRoot, "manifest.json"), manifest.ToString());
            var package = new ModPackage(GameAssetModuleContentScanner.Scan(moduleRoot, key.Mod));
            Assert.That(package.TryGet(key, out var loaded), Is.True);
            _moduleAssets.Add(loaded);
            return package;
        }

        private static GameAssetTemplateCache CreateTemplates()
        {
            return new GameAssetTemplateCache(new RuntimePatchCodecRegistry("native-prefab-integration-tests"), RuntimeTemplatePatchCodecContext.Instance);
        }

        private static GameAssetLibraryLock CreateComparisonSnapshot(GameAssetLibraryLock source, GameAssetLibraryLockEntry entry)
        {
            var snapshot = new GameAssetLibraryLock();
            foreach (var mod in source.Mods.Values)
            {
                snapshot.SetMod(mod);
            }
            snapshot.Set(entry.ResolvedKey, entry);
            snapshot.Set(new GameAssetKey(entry.ResolvedKey.Mod, entry.ResolvedKey.Type, entry.ResolvedKey.Key, string.Empty), entry);
            return snapshot.Seal();
        }

        private static PrefabGameAssetOverrideEntry CreateComparisonOverride(GameAssetAuthoring authoring, int value)
        {
            var overrides = new GameAssetOverrides { OverrideFields = new Dictionary<string, JToken> { ["/" + nameof(PrefabAuthoringAlpha_GAC) + "/" + nameof(PrefabAuthoringAlpha_GAC.Value)] = value } };
            var json = JObject.FromObject(overrides, GameAssetJson.JsonSerializer).ToString();
            return new PrefabGameAssetOverrideEntry("comparison-instance", authoring, new[] { new PrefabAuthoringAlpha_GAC { Value = value } }, json, "comparison-override-content-" + value);
        }
    }
}
#endif
