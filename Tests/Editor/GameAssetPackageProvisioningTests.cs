using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using NUnit.Framework;

namespace DingoGameObjectsCMS.Tests.Editor
{
    public class GameAssetPackageProvisioningTests
    {
        [Test]
        public void ConcurrentLaunchesPublishOneCompleteModuleForColdInstallAndUpdate()
        {
            var temp = Path.GetFullPath(Path.GetTempPath());
            var root = Path.GetFullPath(Path.Combine(temp, "DingoCMS-provision-" + Guid.NewGuid().ToString("N")));
            var source = Path.Combine(root, "packaged");
            var destination = Path.Combine(root, "installed");
            Directory.CreateDirectory(source);
            try
            {
                File.WriteAllText(Path.Combine(source, "manifest.json"), "{\"Mod\":\"base\",\"ManifestVersion\":1,\"Assets\":[]}");
                var content = Path.Combine(source, "payload.bin");
                File.WriteAllBytes(content, new byte[16384]);
                AssertSinglePublication(source, destination);
                File.WriteAllBytes(content, new byte[32768]);
                AssertSinglePublication(source, destination);
            }
            finally
            {
                if (Path.GetDirectoryName(root) == temp.TrimEnd(Path.DirectorySeparatorChar) && Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        private static void AssertSinglePublication(string source, string destination)
        {
            const int launches = 4;
            using var expected = GameAssetModuleContentScanner.Scan(source, "base");
            using var gate = new Barrier(launches);
            var workers = Enumerable.Range(0, launches).Select(_ => Task.Factory.StartNew(() =>
            {
                gate.SignalAndWait();
                return GameAssetPackageProvisioner.ProvisionModule(source, destination, "base");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Task.WaitAll(workers);
            var results = workers.Select(task => task.Result).ToArray();
            Assert.That(results.Count(result => result.Changed), Is.EqualTo(1));
            Assert.That(results.All(result => result.ContentHash == expected.ContentHash), Is.True);
            using var installed = GameAssetModuleContentScanner.Scan(Path.Combine(destination, "base"), "base");
            Assert.That(installed.ContentHash, Is.EqualTo(expected.ContentHash));
            Assert.That(Directory.GetDirectories(destination), Has.Length.EqualTo(1));
        }
    }
}
