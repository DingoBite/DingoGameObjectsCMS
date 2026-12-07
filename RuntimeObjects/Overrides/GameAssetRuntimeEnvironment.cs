using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects.Stores;
using DingoGameObjectsCMS.Serialization;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    public class GameAssetRuntimeEnvironment : IDisposable
    {
        private bool _disposed;
        private bool _disposeRequested;
        private int _sessions;

        public RuntimePatchCodecRegistry PatchCodecs { get; }
        public GameAssetTemplateCache Templates { get; }
        public GameAssetLibraryLock LibraryLock { get; }
        public GameAssetSessionCatalog AssetCatalog => LibraryLock.AssetCatalog;
        public GameAssetPreparedCatalog ContentCatalog { get; }
        public GameAssetContentResources ContentResources { get; }
        public string RequiredContentHash => ContentCatalog.RequiredContentHash;
        public IReadOnlyList<ModPackage> MountedModules { get; }
        public PrefabGameAssetDefinitions PrefabDefinitions { get; }
        public bool IsDisposed => _disposed;
        public NativePrefabOverridePolicy PrefabOverridePolicy { get; }
        public string ContentProfileFingerprint { get; }
        
        public string RuntimeSchemaHash => PatchCodecs.SchemaHash;
        internal string ContentTypeCatalogHash { get; }

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, IReadOnlyList<ModPackage> selectedModules, PrefabGameAssetIndex prefabIndex, NativePrefabOverridePolicy prefabOverridePolicy = NativePrefabOverridePolicy.InstanceWins, GameAssetContentRequest contentRequest = null, Func<GameAssetResourceRef, Task> waitForResourceReady = null)
            : this(patchCodecs, templateContext, prefabIndex, selectedModules ?? throw new ArgumentNullException(nameof(selectedModules)), prefabOverridePolicy, contentRequest, waitForResourceReady) {}

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, PrefabGameAssetIndex prefabIndex, string basePackageRoot, string assetsRoot, NativePrefabOverridePolicy prefabOverridePolicy = NativePrefabOverridePolicy.InstanceWins, GameAssetContentRequest contentRequest = null, Func<GameAssetResourceRef, Task> waitForResourceReady = null)
            : this(patchCodecs, templateContext, prefabIndex, null, prefabOverridePolicy, contentRequest, waitForResourceReady, (basePackageRoot, assetsRoot)) {}

        public GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, PrefabGameAssetIndex prefabIndex, GameAssetInstalledRevision installedRevision, NativePrefabOverridePolicy prefabOverridePolicy = NativePrefabOverridePolicy.InstanceWins, GameAssetContentRequest contentRequest = null, Func<GameAssetResourceRef, Task> waitForResourceReady = null)
            : this(patchCodecs, templateContext, prefabIndex, null, prefabOverridePolicy, contentRequest, waitForResourceReady, installedRevision: installedRevision ?? throw new ArgumentNullException(nameof(installedRevision))) {}

        private GameAssetRuntimeEnvironment(RuntimePatchCodecRegistry patchCodecs, RuntimePatchCodecContext templateContext, PrefabGameAssetIndex prefabIndex, IReadOnlyList<ModPackage> selectedModules, NativePrefabOverridePolicy prefabOverridePolicy, GameAssetContentRequest contentRequest, Func<GameAssetResourceRef, Task> waitForResourceReady, (string BasePackageRoot, string AssetsRoot)? roots = null, GameAssetInstalledRevision installedRevision = null)
        {
            PrefabOverridePolicy = prefabOverridePolicy;
            ContentTypeCatalogHash = ContentTypeCatalog.InstalledHash;
            PatchCodecs = patchCodecs ?? throw new ArgumentNullException(nameof(patchCodecs));
            if (templateContext == null)
                throw new ArgumentNullException(nameof(templateContext));
            if (!RuntimeComponentTypeRegistry.IsInitialized)
                throw new InvalidOperationException("Runtime component types must be initialized before the GA runtime environment.");

            Templates = new GameAssetTemplateCache(PatchCodecs, templateContext);
            try
            {
                if (prefabIndex != null)
                {
                    if (!PrefabGameAssetDefinitions.TryPrepare(prefabIndex, out var definitions, out var error))
                        throw new InvalidOperationException($"Prefab GameAsset definitions are not ready: {error}");
                    PrefabDefinitions = definitions;
                }
                if (roots is { } explicitRoots)
                {
                    using var captured = GameAssetLibraryManifest.CaptureInstalledRevision(explicitRoots.BasePackageRoot, explicitRoots.AssetsRoot);
                    MountedModules = captured.OpenPackages();
                }
                else if (installedRevision != null)
                {
                    MountedModules = installedRevision.OpenPackages();
                }
                else
                {
                    MountedModules = GameAssetInstalledRevision.OpenPackages(selectedModules.Select(module => module.ContentSnapshot).ToArray());
                }
                GameAssetLibraryManifest.BindSelectedPackageResolvers(MountedModules);

                contentRequest ??= new GameAssetContentRequest();
                var texts = new GameAssetTextCatalog(MountedModules, contentRequest);
                var rules = GameAssetContentRules.Read(MountedModules);
                var variants = new GameAssetContentVariants(rules, contentRequest, MountedModules, PrefabDefinitions);
                foreach (var module in MountedModules)
                {
                    module.BindTextCatalog(texts);
                    if (variants.HasRules)
                        module.BindContentVariants(variants.Apply);
                }
                LibraryLock = GameAssetLibraryLockBuilder.Build(Templates, MountedModules, PrefabDefinitions, PrefabOverridePolicy, variants.HasRules ? variants : null);
                var configuredBaseRoot = installedRevision?.BasePackageRoot ?? roots?.BasePackageRoot;
                if (configuredBaseRoot != null && (LibraryLock.Mods.Count == 0 || HasNoLoadableContent(LibraryLock)))
                    throw new InvalidOperationException($"The configured session GameAsset package at '{configuredBaseRoot}' contains no loadable manifest or assets.");
                if (HasNoLoadableContent(LibraryLock))
                    throw new InvalidOperationException("The selected session package set contains no loadable GameAssets.");
                variants.ValidateTargets(LibraryLock);
                ContentCatalog = new GameAssetPreparedCatalog(LibraryLock, MountedModules, rules, contentRequest, variants.Decisions, texts);
                ContentResources = new GameAssetContentResources(MountedModules, waitForResourceReady);

                if (!string.Equals(ContentTypeCatalogHash, ContentTypeCatalog.InstalledHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("The content type catalog changed while materializing the asset environment.");
                ContentProfileFingerprint = CalculateProfileFingerprint();
            }
            catch
            {
                Templates.Clear();
                PrefabDefinitions?.Dispose();
                ReleaseOwnedPackages();
                throw;
            }
        }

        public bool TryReadPreparedNativePrefab(GameAssetKey sourceKey, string placementId, string overrideId, out PreparedNativePrefabContent result)
        {
            result = null;
            if (!_disposed && PrefabDefinitions != null)
                return PrefabDefinitions.TryReadPreparedNativePrefab(sourceKey, placementId, overrideId, ContentProfileFingerprint, out result);
            result = new PreparedNativePrefabContent(sourceKey, placementId, overrideId, null, null, null, "The environment has no available native prefab preparation.", ContentProfileFingerprint);
            return false;
        }

        private string CalculateProfileFingerprint()
        {
            using var writer = new CanonicalPatchBinaryWriter();
            writer.WriteString(ContentTypeCatalogHash);
            writer.WriteString(RuntimeSchemaHash);
            writer.WriteString(PrefabOverridePolicy.ToString());
            ContentCatalog.WriteRequest(writer);
            writer.WriteInt32(LibraryLock.Mods.Count);
            foreach (var module in LibraryLock.Mods.Values.OrderBy(value => value.Mod, StringComparer.Ordinal))
            {
                writer.WriteString(module.Mod);
                writer.WriteInt32(module.ManifestVersion);
                writer.WriteString(module.ContentHash);
            }
            writer.WriteInt32(LibraryLock.Entries.Count);
            foreach (var request in LibraryLock.Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(request.Key);
                writer.WriteString(GameAssetRequestKey.Normalize(request.Value.ResolvedKey));
                writer.WriteHash128(request.Value.ResolvedGuid);
                writer.WriteString(request.Value.MaterializedContentHash);
            }
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(writer.ToArray())).Replace("-", string.Empty).ToLowerInvariant();
        }

        internal void RetainSession()
        {
            if (_disposeRequested)
                throw new ObjectDisposedException(nameof(GameAssetRuntimeEnvironment));
            _sessions++;
        }

        internal void ReleaseSession()
        {
            if (--_sessions == 0 && _disposeRequested)
                ReleaseContent();
        }

        public void Dispose()
        {
            if (_disposeRequested)
                return;
            _disposeRequested = true;
            if (_sessions == 0)
                ReleaseContent();
        }

        private void ReleaseContent()
        {
            _disposed = true;
            Templates.Clear();
            PrefabDefinitions?.Dispose();
            ReleaseOwnedPackages();
        }

        private void ReleaseOwnedPackages()
        {
            if (MountedModules == null)
                return;
            foreach (var module in MountedModules)
            {
                module?.ReleaseRuntimeAssets();
            }
        }

        private bool HasNoLoadableContent(GameAssetLibraryLock sessionLock)
        {
            return sessionLock.Entries.Count == 0
                   && !MountedModules.Any(module => module.HasSkippedUnknownTypeDocuments);
        }
    }
}
