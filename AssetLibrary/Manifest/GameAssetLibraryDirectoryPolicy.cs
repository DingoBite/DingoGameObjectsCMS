using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    public static class GameAssetLibraryDirectoryPolicy
    {
        public static IEnumerable<(string Id, string Root)> EnumerateModuleRoots(string basePackageRoot, string assetsRoot)
        {
            var baseModule = GameAssetLibraryManifest.BASE_MOD;
            yield return (baseModule, string.IsNullOrWhiteSpace(basePackageRoot) ? Path.Combine(assetsRoot, baseModule) : basePackageRoot);
            if (!Directory.Exists(assetsRoot))
                yield break;

            foreach (var root in EnumerateModuleDirectories(assetsRoot).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var id = Path.GetFileName(root);
                if (!string.Equals(id, baseModule, StringComparison.OrdinalIgnoreCase))
                    yield return (id, root);
            }
        }

        public static bool IsIgnoredLibraryDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new ArgumentException(
                    "Library directory path is required.",
                    nameof(directoryPath));
            }

            var name = Path.GetFileName(directoryPath.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar));
            return name.StartsWith(".", StringComparison.Ordinal);
        }

        public static string[] EnumerateModuleDirectories(string assetsRoot)
        {
            if (string.IsNullOrWhiteSpace(assetsRoot))
            {
                throw new ArgumentException(
                    "Assets root is required.",
                    nameof(assetsRoot));
            }

            var directories = Directory.GetDirectories(assetsRoot);
            var result = new List<string>(directories.Length);
            for (var index = 0; index < directories.Length; index++)
            {
                if (!IsIgnoredLibraryDirectory(directories[index]))
                {
                    result.Add(directories[index]);
                }
            }
            return result.ToArray();
        }
    }
}
