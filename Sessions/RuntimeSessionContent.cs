using System;
using System.Collections.Generic;
using DingoGameObjectsCMS.AssetLibrary;
using DingoGameObjectsCMS.AssetLibrary.Manifest;
using DingoGameObjectsCMS.AssetObjects;
using DingoGameObjectsCMS.AssetObjects.Authoring;
using DingoGameObjectsCMS.Modding;
using DingoGameObjectsCMS.RuntimeObjects;
using DingoGameObjectsCMS.RuntimeObjects.Overrides;
using DingoGameObjectsCMS.Serialization;
using Unity.Collections;

namespace DingoGameObjectsCMS.Sessions
{
    public sealed class RuntimeSessionContent
    {
        private readonly GameAssetRuntimeEnvironment _environment;
        private readonly string _contentTypeCatalogHash;
        private readonly RuntimeSessionLibraryLocks _locks;
        private bool _closed;

        public string ContentTypeCatalogHash
        {
            get
            {
                RequireEnvironment();
                return _contentTypeCatalogHash ?? throw new InvalidOperationException("A content type catalog was not installed when this session captured its content.");
            }
        }

        public string RuntimeSchemaHash => RequireEnvironment().RuntimeSchemaHash;
        public GameAssetLibraryLock LibraryLock => RequireEnvironment().LibraryLock;
        public GameAssetPreparedCatalog ContentCatalog => RequireEnvironment().ContentCatalog;
        public GameAssetContentResources ContentResources => RequireEnvironment().ContentResources;
        public string RequiredContentHash => RequireEnvironment().RequiredContentHash;
        public IReadOnlyList<ModPackage> MountedModules => RequireEnvironment().MountedModules;
        public RuntimePatchCodecRegistry PatchCodecs => RequireEnvironment().PatchCodecs;
        public GameAssetTemplateCache Templates => RequireEnvironment().Templates;

        public NativePrefabOverridePolicy PrefabOverridePolicy => RequireEnvironment().PrefabOverridePolicy;

        public bool TryReadPreparedNativePrefab(GameAssetKey sourceKey, string placementId, string overrideId, out PreparedNativePrefabContent content) =>
            RequireEnvironment().TryReadPreparedNativePrefab(sourceKey, placementId, overrideId, out content);

        public RuntimeSessionLibraryLocks Locks
        {
            get
            {
                RequireEnvironment();
                return _locks;
            }
        }

        internal RuntimeSessionContent(GameAssetRuntimeEnvironment environment)
        {
            _environment = environment;
            _contentTypeCatalogHash = environment.ContentTypeCatalogHash;
            _locks = new RuntimeSessionLibraryLocks(environment);
            environment.RetainSession();
        }

        internal void ThrowIfClosed() => RequireEnvironment();

        internal void SealStartupConfiguration()
        {
            ThrowIfClosed();
            if (!string.Equals(_contentTypeCatalogHash, ContentTypeCatalog.InstalledHash, StringComparison.Ordinal))
                throw new InvalidOperationException("The asset environment was prepared with a different content type catalog.");
            PatchCodecs.Seal();
        }

        internal void Close()
        {
            if (_closed)
                return;
            _closed = true;
            _locks.Close();
            _environment.ReleaseSession();
        }

        private GameAssetRuntimeEnvironment RequireEnvironment()
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(RuntimeSessionContent));
            if (_environment.IsDisposed)
                throw new ObjectDisposedException(nameof(GameAssetRuntimeEnvironment), "The runtime session content was disposed before its context.");
            return _environment;
        }
    }

    public sealed class RuntimeSessionLibraryLocks
    {
        private readonly GameAssetRuntimeEnvironment _environment;
        private readonly Dictionary<(FixedString32Bytes Name, StoreRealm Realm), GameAssetLibraryLock> _locks = new();
        private bool _closed;

        internal RuntimeSessionLibraryLocks(GameAssetRuntimeEnvironment environment)
        {
            _environment = environment;
        }

        public void Set(FixedString32Bytes name, StoreRealm realm, GameAssetLibraryLock assetLock)
        {
            EnsureAvailable();
            if (assetLock == null)
                _locks.Remove((name, realm));
            else
                _locks[(name, realm)] = assetLock;
        }

        public bool TryGet(FixedString32Bytes name, StoreRealm realm, out GameAssetLibraryLock assetLock)
        {
            EnsureAvailable();
            return _locks.TryGetValue((name, realm), out assetLock);
        }

        public void Clear(FixedString32Bytes name, StoreRealm realm)
        {
            EnsureAvailable();
            _locks.Remove((name, realm));
        }

        public void ClearAll(StoreRealm realm)
        {
            EnsureAvailable();
            var names = new List<FixedString32Bytes>();
            foreach (var key in _locks.Keys)
            {
                if (key.Realm == realm)
                    names.Add(key.Name);
            }
            foreach (var name in names)
            {
                _locks.Remove((name, realm));
            }
        }

        public bool TryResolve(FixedString32Bytes name, StoreRealm realm, GameAssetKey key, out GameAssetScriptableObject asset)
        {
            TryGet(name, realm, out var assetLock);
            return GameAssetLibraryLockBuilder.TryResolve(key, assetLock, out asset);
        }

        internal void Close()
        {
            _closed = true;
            _locks.Clear();
        }

        private void EnsureAvailable()
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(RuntimeSessionLibraryLocks));
            if (_environment.IsDisposed)
                throw new ObjectDisposedException(nameof(GameAssetRuntimeEnvironment), "The runtime session content was disposed before its context.");
        }
    }
}
