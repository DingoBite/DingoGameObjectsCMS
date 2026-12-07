using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DingoGameObjectsCMS.AssetLibrary.AssetsEdit;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    public readonly struct GameAssetPackageProvisioningResult
    {
        public readonly string SourceModuleRoot;
        public readonly string InstalledModuleRoot;
        public readonly string ContentHash;
        public readonly bool Changed;
        public readonly int CopiedFiles;
        public readonly long CopiedBytes;

        public GameAssetPackageProvisioningResult(string sourceModuleRoot, string installedModuleRoot, string contentHash, bool changed)
            : this(sourceModuleRoot, installedModuleRoot, contentHash, changed, 0, 0) {}

        internal GameAssetPackageProvisioningResult(string sourceModuleRoot, string installedModuleRoot, string contentHash, bool changed, int copiedFiles, long copiedBytes)
        {
            SourceModuleRoot = sourceModuleRoot;
            InstalledModuleRoot = installedModuleRoot;
            ContentHash = contentHash;
            Changed = changed;
            CopiedFiles = copiedFiles;
            CopiedBytes = copiedBytes;
        }
    }

    public static class GameAssetPackageProvisioner
    {
        public static GameAssetPackageProvisioningResult ProvisionModule(string sourceModuleRoot, string destinationAssetsRoot, string moduleId) =>
            WithInstallation(sourceModuleRoot, destinationAssetsRoot, moduleId, result => result);

        public static GameAssetSessionSourceState ReadSessionSourceState(string sourceBaseRoot, string destinationAssetsRoot) =>
            GameAssetSessionSourceReader.Read(sourceBaseRoot, GameAssetModPathPolicy.GetAssetsRootPath(destinationAssetsRoot));

        public static GameAssetInstalledRevision ProvisionSessionRevision(string sourceBaseRoot, string destinationAssetsRoot) =>
            WithInstallation(sourceBaseRoot, destinationAssetsRoot, GameAssetLibraryManifest.BASE_MOD,
                result => GameAssetLibraryManifest.CaptureInstalledRevision(result.InstalledModuleRoot, Path.GetDirectoryName(result.InstalledModuleRoot), result));

        private static T WithInstallation<T>(string sourceModuleRoot, string destinationAssetsRoot, string moduleId, Func<GameAssetPackageProvisioningResult, T> useInstallation)
        {
            var sourceRoot = Path.GetFullPath(
                sourceModuleRoot
                ?? throw new ArgumentNullException(
                    nameof(sourceModuleRoot)));
            var canonicalModuleId = GameAssetModuleContentScanner
                .RequireCanonicalModuleId(moduleId);
            var assetsRoot = GameAssetModPathPolicy.GetAssetsRootPath(
                destinationAssetsRoot);
            Directory.CreateDirectory(assetsRoot);
            var installedRoot = GameAssetModPathPolicy.GetModRootPath(
                canonicalModuleId,
                canonicalModuleId,
                assetsRoot);

            // Separate Players may install the same package into one persistent data directory.
            // Check the installed hash and publish the staging directory under the same ownership.
            var identity = Path.DirectorySeparatorChar == '\\' ? installedRoot.ToUpperInvariant() : installedRoot;
            using var sha = SHA256.Create();
            var name = "DingoCMS.Provision." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", string.Empty);
            using var mutex = new Mutex(false, name);
            try
            {
                mutex.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // This caller now owns the mutex and will validate the installed tree again.
            }
            try
            {
                return useInstallation(ProvisionLocked(sourceRoot, assetsRoot, installedRoot, canonicalModuleId));
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }

        private static GameAssetPackageProvisioningResult ProvisionLocked(string sourceRoot, string assetsRoot, string installedRoot, string canonicalModuleId)
        {
            var sourceHash = ReadModuleHash(sourceRoot, canonicalModuleId);
            if (PathsEqual(sourceRoot, installedRoot))
            {
                return new GameAssetPackageProvisioningResult(
                    sourceRoot,
                    installedRoot,
                    sourceHash,
                    changed: false);
            }

            if (TryGetInstalledHash(
                    installedRoot,
                    canonicalModuleId,
                    out var installedHash)
                && string.Equals(
                    installedHash,
                    sourceHash,
                    StringComparison.Ordinal))
            {
                return new GameAssetPackageProvisioningResult(
                    sourceRoot,
                    installedRoot,
                    sourceHash,
                    changed: false);
            }

            var operationId = Guid.NewGuid().ToString("N");
            var stagingRoot = Path.Combine(
                assetsRoot,
                $".{canonicalModuleId}.provisioning-{operationId}");
            var backupRoot = Path.Combine(
                assetsRoot,
                $".{canonicalModuleId}.backup-{operationId}");
            var movedExistingInstallation = false;
            try
            {
                var (copiedFiles, copiedBytes) = CopyModule(sourceRoot, stagingRoot);
                var stagedHash = ReadModuleHash(
                    stagingRoot,
                    canonicalModuleId);
                if (!string.Equals(
                        stagedHash,
                        sourceHash,
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Provisioned GameAsset module '{canonicalModuleId}' "
                        + "does not match its packaged source.");
                }

                if (Directory.Exists(installedRoot))
                {
                    Directory.Move(installedRoot, backupRoot);
                    movedExistingInstallation = true;
                }

                Directory.Move(stagingRoot, installedRoot);
                var installedHashAfterMove = ReadModuleHash(
                    installedRoot,
                    canonicalModuleId);
                if (!string.Equals(
                        installedHashAfterMove,
                        sourceHash,
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Installed GameAsset module '{canonicalModuleId}' "
                        + "does not match its packaged source.");
                }

                if (Directory.Exists(backupRoot))
                {
                    Directory.Delete(backupRoot, recursive: true);
                }

                return new GameAssetPackageProvisioningResult(
                    sourceRoot,
                    installedRoot,
                    sourceHash,
                    changed: true,
                    copiedFiles,
                    copiedBytes);
            }
            catch
            {
                if (movedExistingInstallation
                    && Directory.Exists(backupRoot))
                {
                    if (Directory.Exists(installedRoot))
                    {
                        Directory.Delete(installedRoot, recursive: true);
                    }
                    Directory.Move(backupRoot, installedRoot);
                }
                throw;
            }
            finally
            {
                if (Directory.Exists(stagingRoot))
                {
                    Directory.Delete(stagingRoot, recursive: true);
                }
            }
        }

        private static bool TryGetInstalledHash(
            string moduleRoot,
            string moduleId,
            out string contentHash)
        {
            contentHash = null;
            if (!Directory.Exists(moduleRoot))
            {
                return false;
            }

            try
            {
                contentHash = ReadModuleHash(moduleRoot, moduleId);
                return true;
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Pin a filesystem revision for live catalogs without retaining every resource in memory.
        internal static GameAssetModuleContentSnapshot CaptureRuntimeRevision(string sourceRoot, string moduleId, out int copiedFiles, out long copiedBytes)
        {
            using var source = GameAssetModuleContentScanner.ScanDiskBacked(sourceRoot, moduleId);
            var revision = Path.Combine(Path.GetTempPath(), "dingo-cms-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(revision);
            copiedFiles = 0;
            copiedBytes = 0;
            try
            {
                foreach (var file in source.Files)
                {
                    var path = GameAssetModuleContentScanner.ResolveInsideRoot(revision, file.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using var input = source.RequireFile(file.RelativePath).OpenRead();
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    input.CopyTo(output);
                    copiedFiles++;
                    copiedBytes += output.Length;
                }

                var captured = GameAssetModuleContentScanner.ScanOwnedDiskBacked(revision, moduleId);
                if (string.Equals(source.ContentHash, captured.ContentHash, StringComparison.Ordinal))
                    return captured;
                captured.Dispose();
                throw new InvalidDataException($"GameAsset module '{moduleId}' changed while capturing its runtime revision.");
            }
            catch
            {
                DiskGameAssetModuleStorage.DeleteOwnedRoot(revision);
                throw;
            }
        }

        private static string ReadModuleHash(string root, string moduleId)
        {
            using var module = GameAssetModuleContentScanner.ScanDiskBacked(root, moduleId);
            return module.ContentHash;
        }

        private static (int Files, long Bytes) CopyModule(string sourceRoot, string targetRoot)
        {
            Directory.CreateDirectory(targetRoot);
            var copiedFiles = 0;
            long copiedBytes = 0;
            var directories = Directory.GetDirectories(
                sourceRoot,
                "*",
                SearchOption.AllDirectories);
            Array.Sort(directories, StringComparer.Ordinal);
            for (var index = 0; index < directories.Length; index++)
            {
                var relative = Path.GetRelativePath(
                    sourceRoot,
                    directories[index]);
                Directory.CreateDirectory(Path.Combine(targetRoot, relative));
            }

            var files = Directory.GetFiles(
                sourceRoot,
                "*",
                SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.Ordinal);
            for (var index = 0; index < files.Length; index++)
            {
                if (string.Equals(
                        Path.GetExtension(files[index]),
                        ".meta",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(
                    sourceRoot,
                    files[index]);
                var target = Path.Combine(targetRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(files[index], target, overwrite: false);
                copiedFiles++;
                copiedBytes += new FileInfo(target).Length;
            }
            return (copiedFiles, copiedBytes);
        }

        private static bool PathsEqual(string left, string right)
        {
            var comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                comparison);
        }
    }
}
