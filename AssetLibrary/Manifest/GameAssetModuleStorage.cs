using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using UnityEngine.Scripting;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    // Portable inventory data. It has no physical location, backend or resource lifetime.
    [Serializable, Preserve]
    public sealed class GameAssetModuleFileEntry
    {
        public string RelativePath { get; }
        public string Kind { get; }
        public long Size { get; }
        public string Sha256 { get; }

        public GameAssetModuleFileEntry(string relativePath, string kind, long size, string sha256)
        {
            RelativePath = GameAssetModuleContentScanner.RequireCanonicalRelativePath(relativePath);
            Kind = string.IsNullOrWhiteSpace(kind) ? throw new ArgumentException("A resource kind is required.", nameof(kind)) : kind;
            if (size < 0 || sha256 == null || sha256.Length != 64 || sha256.Any(value => !(value >= '0' && value <= '9' || value >= 'a' && value <= 'f')))
                throw new InvalidDataException("A module inventory requires a size and canonical SHA-256 hash.");
            Size = size;
            Sha256 = sha256;
        }

        public GameAssetModuleFileEntry WithKind(string kind) => new(RelativePath, kind, Size, Sha256);
    }

    // One immutable module backend, shared only through independently retired owner leases.
    public abstract class GameAssetModuleContentStorage
    {
        private readonly object _gate = new();
        private int _leases;
        private bool _retired;
        public abstract string DiagnosticLocation { get; }
        public abstract bool IsDiskBacked { get; }

        public GameAssetModuleStorageLease AcquireLease()
        {
            lock (_gate)
            {
                if (_retired)
                    throw new ObjectDisposedException(nameof(GameAssetModuleContentStorage));
                _leases++;
                return new GameAssetModuleStorageLease(this);
            }
        }

        internal void Release()
        {
            lock (_gate)
            {
                if (--_leases == 0)
                {
                    _retired = true;
                    Retire();
                }
            }
        }

        protected virtual void Retire() { }
        internal abstract Stream OpenRead(GameAssetModuleFileEntry entry, CancellationToken cancellation);
    }

    public sealed class GameAssetModuleStorageLease : IDisposable
    {
        private GameAssetModuleContentStorage _storage;
        internal GameAssetModuleStorageLease(GameAssetModuleContentStorage storage) => _storage = storage;
        public string DiagnosticLocation => RequireStorage().DiagnosticLocation;
        public bool IsDiskBacked => RequireStorage().IsDiskBacked;
        public GameAssetModuleStorageLease Retain() => RequireStorage().AcquireLease();
        public Stream OpenRead(GameAssetModuleFileEntry entry, CancellationToken cancellation = default)
        {
            var storage = RequireStorage();
            var streamLease = storage.AcquireLease();
            try { return new GameAssetModuleReadStream(storage.OpenRead(entry, cancellation), streamLease); }
            catch { streamLease.Dispose(); throw; }
        }
        private GameAssetModuleContentStorage RequireStorage() => _storage ?? throw new ObjectDisposedException(nameof(GameAssetModuleStorageLease));
        public void Dispose()
        {
            var storage = Interlocked.Exchange(ref _storage, null);
            storage?.Release();
            GC.SuppressFinalize(this);
        }
        ~GameAssetModuleStorageLease() => Dispose();
    }

    public sealed class GameAssetModuleReadStream : Stream
    {
        private readonly Stream _stream;
        private IDisposable _lease;
        public GameAssetModuleReadStream(Stream stream, IDisposable lease) { _stream = stream; _lease = lease; }
        public override bool CanRead => _stream.CanRead;
        public override bool CanSeek => _stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _stream.Length;
        public override long Position { get => _stream.Position; set => _stream.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => _stream.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _stream.Seek(offset, origin);
        public override void Flush() => _stream.Flush();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _stream.Dispose(); }
                finally { _lease?.Dispose(); _lease = null; }
            }
            base.Dispose(disposing);
        }
    }

    public sealed class MemoryGameAssetModuleStorage : GameAssetModuleContentStorage
    {
        private readonly Dictionary<string, byte[]> _payloads = new(StringComparer.Ordinal);
        public override string DiagnosticLocation => "memory module snapshot";
        public override bool IsDiskBacked => false;

        public MemoryGameAssetModuleStorage(IReadOnlyList<GameAssetModuleContentFile> files)
        {
            foreach (var file in files)
            {
                if (file == null)
                    throw new InvalidDataException("A memory module contains a null inventory file.");
                if (!_payloads.TryAdd(file.RelativePath, file.CopyBytes()))
                    throw new InvalidDataException("A memory module contains duplicate resource paths.");
            }
        }

        public MemoryGameAssetModuleStorage(string path, byte[] bytes)
        {
            _payloads.Add(GameAssetModuleContentScanner.RequireCanonicalRelativePath(path), bytes == null ? throw new ArgumentNullException(nameof(bytes)) : (byte[])bytes.Clone());
        }

        internal override Stream OpenRead(GameAssetModuleFileEntry entry, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_payloads.TryGetValue(entry.RelativePath, out var bytes) || bytes.LongLength != entry.Size || GameAssetModuleContentScanner.CalculateBytesHash(bytes) != entry.Sha256)
                throw new InvalidDataException($"Memory module resource '{entry.RelativePath}' does not match its inventory.");
            return new MemoryStream(bytes, false);
        }

        protected override void Retire() => _payloads.Clear();
    }

    // Physical paths live here, never in an inventory entry or network/catalog identity.
    public sealed class DiskGameAssetModuleStorage : GameAssetModuleContentStorage
    {
        private readonly string _root;
        private readonly bool _ownsRoot;
        public override string DiagnosticLocation => _root;
        public override bool IsDiskBacked => true;

        public DiskGameAssetModuleStorage(string immutableModuleRoot) : this(immutableModuleRoot, false) {}

        internal DiskGameAssetModuleStorage(string immutableModuleRoot, bool ownsRoot)
        {
            _root = Path.GetFullPath(immutableModuleRoot);
            _ownsRoot = ownsRoot;
            if (!Directory.Exists(_root) || (File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A module storage requires an existing ordinary root directory.");
        }

        public GameAssetModuleFileEntry CaptureEntry(string relativePath, string kind, CancellationToken cancellation = default)
        {
            using var stream = OpenPhysical(relativePath);
            return new GameAssetModuleFileEntry(relativePath, kind, stream.Length, GameAssetModuleStorageHash.Calculate(stream, cancellation));
        }

        internal override Stream OpenRead(GameAssetModuleFileEntry entry, CancellationToken cancellation)
        {
            var stream = OpenPhysical(entry.RelativePath);
            try
            {
                if (stream.Length != entry.Size || GameAssetModuleStorageHash.Calculate(stream, cancellation) != entry.Sha256)
                    throw new InvalidDataException($"Immutable module resource '{entry.RelativePath}' does not match its selected revision.");
                stream.Position = 0;
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        protected override void Retire()
        {
            if (_ownsRoot)
                DeleteOwnedRoot(_root);
        }

        internal static void DeleteOwnedRoot(string root)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                UnityEngine.Debug.LogWarning($"Could not remove retired GameAsset snapshot '{root}': {exception.Message}");
            }
        }

        internal FileStream OpenPhysical(string relativePath)
        {
            var path = GameAssetModuleContentScanner.ResolveInsideRoot(_root, relativePath);
            for (var current = path; current != null && current.Length >= _root.Length; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("A module storage cannot traverse a linked resource or directory.");
            }
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }

    public static class GameAssetModuleStorageHash
    {
        public static string Calculate(Stream stream, CancellationToken cancellation)
        {
            using var sha = SHA256.Create();
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, count, buffer, 0);
            }
            cancellation.ThrowIfCancellationRequested();
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
