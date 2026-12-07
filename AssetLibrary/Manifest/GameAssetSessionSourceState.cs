using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.Serialization;
using Newtonsoft.Json;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    /// <summary>A freshness digest of the installed session's authored inputs.</summary>
    public readonly struct GameAssetSessionSourceState
    {
        public readonly string Fingerprint;
        public readonly int MetadataFilesRead;
        public readonly long MetadataBytesRead;
        public readonly int OpaquePayloadFilesRead;
        public readonly long OpaquePayloadBytesRead;
        internal readonly string SnapshotFingerprint;
        private readonly HashSet<(string Module, string Path)> _hashedOpaque;

        internal GameAssetSessionSourceState(string fingerprint, int metadataFilesRead, long metadataBytesRead, long opaquePayloadBytesRead, string snapshotFingerprint, HashSet<(string Module, string Path)> hashedOpaque)
        {
            Fingerprint = fingerprint;
            MetadataFilesRead = metadataFilesRead;
            MetadataBytesRead = metadataBytesRead;
            OpaquePayloadFilesRead = hashedOpaque.Count;
            OpaquePayloadBytesRead = opaquePayloadBytesRead;
            SnapshotFingerprint = snapshotFingerprint;
            _hashedOpaque = hashedOpaque;
        }

        internal bool IsHashedOpaque(string module, string path) => _hashedOpaque?.Contains((module, path)) == true;
    }

    internal static class GameAssetSessionSourceReader
    {
        private const int FINGERPRINT_FORMAT = 2;

        public static GameAssetSessionSourceState Read(string sourceBaseRoot, string assetsRoot)
        {
            var baseRoot = Path.GetFullPath(sourceBaseRoot ?? throw new ArgumentNullException(nameof(sourceBaseRoot)));
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
            using var inventory = new MemoryStream();
            using var inventoryWriter = new BinaryWriter(inventory, Encoding.UTF8, leaveOpen: true);
            writer.Write(FINGERPRINT_FORMAT);
            inventoryWriter.Write(FINGERPRINT_FORMAT);
            writer.Write(PathIdentity(assetsRoot));
            var hashedOpaque = new HashSet<(string Module, string Path)>();
            var (metadataFiles, metadataBytes, opaqueBytes) = ReadModule(writer, inventoryWriter, GameAssetLibraryManifest.BASE_MOD, baseRoot, hashedOpaque);

            if (Directory.Exists(assetsRoot))
            {
                if ((File.GetAttributes(assetsRoot) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"GameAsset assets root '{assetsRoot}' is linked.");
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var root in GameAssetLibraryDirectoryPolicy.EnumerateModuleDirectories(assetsRoot).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal))
                {
                    var moduleId = Path.GetFileName(root);
                    if (string.Equals(moduleId, GameAssetLibraryManifest.BASE_MOD, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(root, ModManifest.FILE_NAME)))
                        continue;
                    if (!visited.Add(moduleId))
                        throw new InvalidDataException($"GameAsset session contains duplicate or case-colliding module '{moduleId}' at '{root}'.");

                    var (moduleMetadataFiles, moduleMetadataBytes, moduleOpaqueBytes) = ReadModule(writer, inventoryWriter, GameAssetModuleContentScanner.RequireCanonicalModuleId(moduleId), root, hashedOpaque);
                    metadataFiles += moduleMetadataFiles;
                    metadataBytes += moduleMetadataBytes;
                    opaqueBytes += moduleOpaqueBytes;
                }
            }
            else if (File.Exists(assetsRoot))
            {
                throw new IOException($"GameAsset assets root '{assetsRoot}' is a file.");
            }

            writer.Flush();
            inventoryWriter.Flush();
            return new GameAssetSessionSourceState(GameAssetModuleContentScanner.CalculateBytesHash(buffer.ToArray()), metadataFiles, metadataBytes, opaqueBytes, GameAssetModuleContentScanner.CalculateBytesHash(inventory.ToArray()), hashedOpaque);
        }

        internal static bool MatchesSource(IReadOnlyList<GameAssetModuleContentSnapshot> modules, GameAssetSessionSourceState state)
        {
            if (state.SnapshotFingerprint == null)
                return false;
            using var inventory = new MemoryStream();
            using var writer = new BinaryWriter(inventory, Encoding.UTF8, leaveOpen: true);
            writer.Write(FINGERPRINT_FORMAT);
            foreach (var module in modules)
            {
                var metadata = AuthoritativePaths();
                foreach (var definition in module.Assets)
                {
                    metadata.Add(definition.RelativeJsonPath);
                }

                writer.Write(module.ModuleId);
                writer.Write(module.Files.Count);
                foreach (var file in module.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal))
                {
                    var hashed = metadata.Contains(file.RelativePath) || state.IsHashedOpaque(module.ModuleId, file.RelativePath);
                    WriteInventoryFile(writer, file.RelativePath, file.Size, hashed ? file.Sha256 : null);
                }
            }
            writer.Flush();
            return string.Equals(GameAssetModuleContentScanner.CalculateBytesHash(inventory.ToArray()), state.SnapshotFingerprint, StringComparison.Ordinal);
        }

        private static (int MetadataFiles, long MetadataBytes, long OpaqueBytes) ReadModule(BinaryWriter writer, BinaryWriter inventoryWriter, string moduleId, string root, HashSet<(string Module, string Path)> hashedOpaque)
        {
            var files = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            GameAssetModuleContentScanner.VisitModuleFiles(root, (relativePath, physicalPath) =>
            {
                if (!uniquePaths.Add(relativePath))
                    throw new InvalidDataException($"GameAsset module '{moduleId}' contains a duplicate or case-colliding path '{relativePath}'.");
                files.Add(relativePath, new FileInfo(physicalPath).Length);
            });

            if (!files.TryGetValue(ModManifest.FILE_NAME, out var manifestFile))
                throw new FileNotFoundException($"GameAsset module '{moduleId}' requires exact path '{ModManifest.FILE_NAME}'.", Path.Combine(root, ModManifest.FILE_NAME));
            var storage = new DiskGameAssetModuleStorage(root);
            var manifest = ReadManifest(storage, manifestFile, moduleId, out var manifestDigest);
            var metadata = FindAuthoritativeFiles(manifest, files);
            var ntfsVolume = GameAssetNtfsRevision.ReadLocalVolume(root);

            writer.Write(moduleId);
            writer.Write(PathIdentity(root));
            writer.Write(files.Count);
            inventoryWriter.Write(moduleId);
            inventoryWriter.Write(files.Count);
            var metadataFiles = 0;
            long metadataBytes = 0;
            long opaqueBytes = 0;
            foreach (var (path, length) in files)
            {
                writer.Write(path);
                writer.Write(length);
                var isMetadata = metadata.Contains(path);
                writer.Write(isMetadata);
                string digest = null;
                if (isMetadata)
                {
                    digest = path == ModManifest.FILE_NAME ? manifestDigest : ReadDigest(storage, path, length);
                    writer.Write(digest);
                    metadataFiles++;
                    metadataBytes += length;
                }
                else if (!ntfsVolume.HasValue || !GameAssetNtfsRevision.TryWrite(writer, GameAssetModuleContentScanner.ResolveInsideRoot(root, path), length, ntfsVolume.Value))
                {
                    writer.Write(false);
                    digest = ReadDigest(storage, path, length);
                    writer.Write(digest);
                    hashedOpaque.Add((moduleId, path));
                    opaqueBytes += length;
                }
                WriteInventoryFile(inventoryWriter, path, length, digest);
            }
            return (metadataFiles, metadataBytes, opaqueBytes);
        }

        private static void WriteInventoryFile(BinaryWriter writer, string path, long length, string digest)
        {
            writer.Write(path);
            writer.Write(length);
            writer.Write(digest ?? string.Empty);
        }

        private static HashSet<string> AuthoritativePaths() => new(StringComparer.Ordinal)
        {
            ModManifest.FILE_NAME,
            ModDependencies.FILE_NAME,
            GameAssetContentRules.FILE_NAME,
            GameAssetTextCatalog.FILE_NAME,
        };

        private static HashSet<string> FindAuthoritativeFiles(ModManifest manifest, SortedDictionary<string, long> files)
        {
            var metadata = AuthoritativePaths();
            foreach (var definition in manifest.Assets ?? Enumerable.Empty<ModManifestEntry>())
            {
                var path = GameAssetModuleContentScanner.RequireCanonicalRelativePath(definition?.RelativeJsonPath);
                if (!files.ContainsKey(path))
                    throw new FileNotFoundException($"GameAsset manifest for '{manifest.Mod}' declares a missing file '{path}'.", path);
                metadata.Add(path);
            }
            return metadata;
        }

        private static ModManifest ReadManifest(DiskGameAssetModuleStorage storage, long length, string moduleId, out string digest)
        {
            if (length > GameAssetModuleContentScanner.MAX_DISK_DOCUMENT_BYTES)
                throw new InvalidDataException($"GameAsset manifest at '{storage.DiagnosticLocation}' exceeds the preparation limit.");
            using var stream = OpenDigestInput(storage, ModManifest.FILE_NAME, length);
            var payload = new byte[(int)length];
            var read = 0;
            while (read < payload.Length)
            {
                var count = stream.Read(payload, read, payload.Length - read);
                if (count == 0)
                    throw Changed(storage, ModManifest.FILE_NAME);
                read += count;
            }
            if (stream.ReadByte() != -1)
                throw Changed(storage, ModManifest.FILE_NAME);

            digest = GameAssetModuleContentScanner.CalculateBytesHash(payload);
            using var text = new StreamReader(new MemoryStream(payload), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            ModManifest manifest;
            try
            {
                manifest = JsonConvert.DeserializeObject<ModManifest>(text.ReadToEnd(), GameAssetJson.DataSettings);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                throw new InvalidDataException($"GameAsset manifest at '{storage.DiagnosticLocation}' is invalid JSON.", exception);
            }
            if (manifest == null || !string.Equals(manifest.Mod, moduleId, StringComparison.Ordinal))
                throw new InvalidDataException($"GameAsset manifest at '{storage.DiagnosticLocation}' must declare exact module '{moduleId}'.");
            return manifest;
        }

        private static string ReadDigest(DiskGameAssetModuleStorage storage, string path, long expectedBytes)
        {
            using var stream = OpenDigestInput(storage, path, expectedBytes);
            var digest = GameAssetModuleStorageHash.Calculate(stream, default);
            if (stream.Position != expectedBytes)
                throw Changed(storage, path);
            return digest;
        }

        private static FileStream OpenDigestInput(DiskGameAssetModuleStorage storage, string path, long expectedBytes)
        {
            var stream = storage.OpenPhysical(path);
            try
            {
                if (stream.Length != expectedBytes)
                    throw Changed(storage, path);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static IOException Changed(DiskGameAssetModuleStorage storage, string path) =>
            new($"GameAsset source '{Path.Combine(storage.DiagnosticLocation, path)}' changed during freshness measurement.");

        private static string PathIdentity(string path)
        {
            var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.DirectorySeparatorChar == '\\' ? fullPath.ToUpperInvariant() : fullPath;
        }
    }
}
