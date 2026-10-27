#if UNITY_EDITOR && NEWTONSOFT_EXISTS
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class GameAssetModuleDocumentPreparationTests
    {
        private const string MODULE = "preparation-fixture";
        private const string DOCUMENT_PATH = "static/example/example@1.0.0.json";
        private static readonly GameAssetKey KEY = new(MODULE, "static", "example", "1.0.0");
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), nameof(GameAssetModuleDocumentPreparationTests) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, DOCUMENT_PATH)));
            var key = new JObject { ["Mod"] = MODULE, ["Type"] = KEY.Type, ["Key"] = KEY.Key, ["Version"] = KEY.Version };
            var guid = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(_root, DOCUMENT_PATH), new JObject { ["$type"] = nameof(GameAsset), ["Key"] = key.DeepClone(), ["GUID"] = guid, ["Components"] = new JArray(), ["Marker"] = "original" }.ToString());
            File.WriteAllText(Path.Combine(_root, ModManifest.FILE_NAME), new JObject { ["Mod"] = MODULE, ["ManifestVersion"] = 1, ["GeneratedUtc"] = "2026-10-22T00:00:00Z", ["Assets"] = new JArray(new JObject { ["Key"] = key, ["GUID"] = guid, ["RelativeJsonPath"] = DOCUMENT_PATH }) }.ToString());
            File.WriteAllText(Path.Combine(_root, "resource.bin"), "disk resource");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }

        [Test]
        public void WorkerPreparedSnapshot_MaterializesAfterDiskDocumentDisappears()
        {
            var mainThread = Thread.CurrentThread.ManagedThreadId;
            var preparationThread = mainThread;
            using var prepared = Task.Run(() =>
            {
                preparationThread = Thread.CurrentThread.ManagedThreadId;
                using var scanned = GameAssetModuleContentScanner.ScanDiskBacked(_root, MODULE);
                return scanned.PrepareDocuments();
            }).GetAwaiter().GetResult();

            Assert.That(preparationThread, Is.Not.EqualTo(mainThread));
            Assert.That(prepared.IsDiskBacked, Is.True);
            Assert.That(prepared.HasPreparedDocuments, Is.True);
            File.Delete(Path.Combine(_root, DOCUMENT_PATH));
            var package = new ModPackage(prepared);
            try
            {
                Assert.That(package.TryGetDocument(KEY, out var document), Is.True);
                Assert.That(document["Marker"].Value<string>(), Is.EqualTo("original"));
                Assert.That(package.TryGet(KEY, out var asset), Is.True, "Unity materialization must consume the worker-prepared document without reopening disk JSON.");
                Assert.That(asset.Key, Is.EqualTo(KEY));
                File.WriteAllText(Path.Combine(_root, "resource.bin"), "corrupt resource");
                Assert.Throws<InvalidDataException>(() => package.ReadAllBytes(new GameAssetResourceRef(MODULE, "resource.bin")), "Physical resources remain on their verified disk backend.");
            }
            finally
            {
                package.ReleaseRuntimeAssets();
            }
        }

        [Test]
        public void Retain_PreservesVerifiedIdentityWithoutReopeningDisk()
        {
            using var snapshot = GameAssetModuleContentScanner.ScanDiskBacked(_root, MODULE);
            var hash = snapshot.ContentHash;
            File.Delete(Path.Combine(_root, DOCUMENT_PATH));
            using var retained = Task.Run(snapshot.Retain).GetAwaiter().GetResult();

            Assert.That(retained.ContentHash, Is.EqualTo(hash));
            Assert.That(retained.AssetContentHash, Is.EqualTo(snapshot.AssetContentHash));
            Assert.That(retained.HasPreparedDocuments, Is.False);
            Assert.Throws<FileNotFoundException>(() => retained.ReadAllText(DOCUMENT_PATH));
        }

        [Test]
        public void PreparedDocuments_AreIsolatedBetweenIndependentlyRetiredPackages()
        {
            using var snapshot = GameAssetModuleContentScanner.ScanDiskBacked(_root, MODULE);
            using var prepared = Task.Run(() => snapshot.PrepareDocuments()).GetAwaiter().GetResult();
            var first = new ModPackage(prepared);
            var second = new ModPackage(prepared);
            try
            {
                Assert.That(first.TryGetDocument(KEY, out var firstDocument), Is.True);
                firstDocument["Marker"] = "changed";
                first.ReleaseRuntimeAssets();
                Assert.That(second.TryGetDocument(KEY, out var secondDocument), Is.True);
                Assert.That(secondDocument["Marker"].Value<string>(), Is.EqualTo("original"));
                Assert.Throws<ObjectDisposedException>(() => first.TryGetDocument(KEY, out _), "Retired packages cannot reacquire prepared document access through another owner.");
            }
            finally
            {
                first.ReleaseRuntimeAssets();
                second.ReleaseRuntimeAssets();
            }
        }

        [Test]
        public void CancelledPreparation_DoesNotPublishOrRetireTheInputSnapshot()
        {
            using var snapshot = GameAssetModuleContentScanner.ScanDiskBacked(_root, MODULE);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.Throws<OperationCanceledException>(() => snapshot.PrepareDocuments(cancellation.Token));
            Assert.That(snapshot.HasPreparedDocuments, Is.False);
            Assert.That(snapshot.ReadAllText(DOCUMENT_PATH), Does.Contain("original"));
        }
    }
}
#endif
