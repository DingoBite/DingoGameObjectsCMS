using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects.Stores;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    public class GameAssetRuntimeEnvironment : IDisposable
    {
        private bool _disposed;
        private readonly bool _ownsMountedPackages;

        public RuntimePatchCodecRegistry PatchCodecs { get; }
        public GameAssetTemplateCache Templates { get; }
        public GameAssetLibraryLock LibraryLock { get; }
        public GameAssetSessionCatalog AssetCatalog => LibraryLock.AssetCatalog;
        public IReadOnlyList<ModPackage> MountedModules { get; }
        public PrefabGameAssetDefinitions PrefabDefinitions { get; }
        public bool IsDisposed => _disposed;
        
        public string RuntimeSchemaHash => PatchCodecs.SchemaHash;

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext)
            : this(patchCodecs, templateContext, null, false, null) {}

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, PrefabGameAssetIndex prefabIndex)
            : this(patchCodecs, templateContext, prefabIndex, true, null) {}

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, IReadOnlyList<ModPackage> selectedModules, PrefabGameAssetIndex prefabIndex)
            : this(patchCodecs, templateContext, prefabIndex, false, selectedModules ?? throw new ArgumentNullException(nameof(selectedModules))) {}

        private GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, PrefabGameAssetIndex prefabIndex, bool requirePrefabIndex, IReadOnlyList<ModPackage> selectedModules)
        {
            _ownsMountedPackages = selectedModules != null;
            PatchCodecs = patchCodecs ?? throw new ArgumentNullException(nameof(patchCodecs));
            if (templateContext == null)
                throw new ArgumentNullException(nameof(templateContext));
            if (requirePrefabIndex && prefabIndex == null)
                throw new ArgumentNullException(nameof(prefabIndex), "A native prefab GameAsset runtime environment requires its configured prefab index.");
            if (!RuntimeComponentTypeRegistry.IsInitialized)
                throw new InvalidOperationException("Runtime component types must be initialized before the GA runtime environment.");

            if (selectedModules == null)
                GameAssetLibraryManifest.EnsureInitialized();
            Templates = new GameAssetTemplateCache(PatchCodecs, templateContext);
            try
            {
                if (prefabIndex != null)
                {
                    if (!PrefabGameAssetDefinitions.TryPrepare(prefabIndex, out var definitions, out var error))
                        throw new InvalidOperationException($"Prefab GameAsset definitions are not ready: {error}");
                    PrefabDefinitions = definitions;
                }
                if (selectedModules == null)
                {
                    MountedModules = GameAssetLibraryManifest.CollectImmutableModPackages();
                    LibraryLock = BuildConfiguredSessionSnapshot();
                }
                else
                {
                    var packages = new ModPackage[selectedModules.Count];
                    MountedModules = Array.AsReadOnly(packages);
                    for (var index = 0; index < packages.Length; index++)
                    {
                        packages[index] = new ModPackage(selectedModules[index].ContentSnapshot);
                    }
                    GameAssetLibraryManifest.BindSelectedPackageResolvers(MountedModules);
                    LibraryLock = GameAssetLibraryLockBuilder.Build(Templates, MountedModules, PrefabDefinitions);
                    if (LibraryLock.Entries.Count == 0)
                        throw new InvalidOperationException("The selected session package set contains no loadable GameAssets.");
                }
            }
            catch
            {
                Templates.Clear();
                PrefabDefinitions?.Dispose();
                ReleaseOwnedPackages();
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Templates.Clear();
            PrefabDefinitions?.Dispose();
            ReleaseOwnedPackages();
        }

        private void ReleaseOwnedPackages()
        {
            if (!_ownsMountedPackages || MountedModules == null)
                return;
            foreach (var module in MountedModules)
            {
                module?.ReleaseRuntimeAssets();
            }
        }

        private GameAssetLibraryLock BuildConfiguredSessionSnapshot()
        {
            if (!GameAssetLibraryManifest.HasConfiguredSessionBasePackage)
            {
                throw new InvalidOperationException("A session base package must be configured explicitly before creating a dynamic GameAsset lock.");
            }

            var sessionLock = GameAssetLibraryLockBuilder.Build(Templates, MountedModules, PrefabDefinitions);
            if (sessionLock.Mods.Count == 0 || sessionLock.Entries.Count == 0)
            {
                throw new InvalidOperationException($"The configured session GameAsset package at '{GameAssetLibraryManifest.GetSessionBasePackageRoot()}' " + "contains no loadable manifest or assets.");
            }

            return sessionLock;
        }
    }
}
