using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.Modding;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    /// <summary>Owns one captured on-disk revision of the installed base and its selected modules.</summary>
    public class GameAssetInstalledRevision : IDisposable
    {
        private readonly object _gate = new();
        private GameAssetModuleContentSnapshot[] _modules;

        public string BasePackageRoot { get; }
        public GameAssetPackageProvisioningResult? Installation { get; }

        /// <summary>Payload copied into the owned revision, independent of verification reads and consumer loads.</summary>
        public int CapturedFiles { get; }
        public long CapturedBytes { get; }

        internal GameAssetInstalledRevision(string basePackageRoot, GameAssetPackageProvisioningResult? installation, GameAssetModuleContentSnapshot[] modules, int capturedFiles, long capturedBytes)
        {
            BasePackageRoot = basePackageRoot;
            Installation = installation;
            _modules = modules;
            CapturedFiles = capturedFiles;
            CapturedBytes = capturedBytes;
        }

        public bool MatchesSource(GameAssetSessionSourceState state)
        {
            lock (_gate)
                return GameAssetSessionSourceReader.MatchesSource(RequireModules(), state);
        }

        public GameAssetInstalledRevision Retain()
        {
            lock (_gate)
            {
                var modules = RequireModules();
                var retained = new GameAssetModuleContentSnapshot[modules.Length];
                try
                {
                    for (var index = 0; index < modules.Length; index++)
                    {
                        retained[index] = modules[index].Retain();
                    }
                    return new GameAssetInstalledRevision(BasePackageRoot, Installation, retained, CapturedFiles, CapturedBytes);
                }
                catch
                {
                    DisposeModules(retained);
                    throw;
                }
            }
        }

        internal IReadOnlyList<ModPackage> OpenPackages()
        {
            lock (_gate)
                return OpenPackages(RequireModules());
        }

        private GameAssetModuleContentSnapshot[] RequireModules() =>
            _modules ?? throw new ObjectDisposedException(nameof(GameAssetInstalledRevision));

        internal static IReadOnlyList<ModPackage> OpenPackages(IReadOnlyList<GameAssetModuleContentSnapshot> snapshots)
        {
            var packages = new ModPackage[snapshots.Count];
            try
            {
                for (var index = 0; index < packages.Length; index++)
                {
                    packages[index] = new ModPackage(snapshots[index]);
                }
                return Array.AsReadOnly(packages);
            }
            catch
            {
                foreach (var package in packages)
                {
                    package?.ReleaseRuntimeAssets();
                }
                throw;
            }
        }

        public void Dispose()
        {
            GameAssetModuleContentSnapshot[] modules;
            lock (_gate)
            {
                modules = _modules;
                _modules = null;
            }
            if (modules != null)
                DisposeModules(modules);
        }

        private static void DisposeModules(GameAssetModuleContentSnapshot[] modules)
        {
            foreach (var module in modules)
            {
                module?.Dispose();
            }
        }
    }
}
