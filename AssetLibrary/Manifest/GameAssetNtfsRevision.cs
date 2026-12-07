using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DingoGameObjectsCMS.AssetLibrary.Manifest
{
    internal static class GameAssetNtfsRevision
    {
        private const uint FILE_READ_ATTRIBUTES = 0x80;
        private const uint SHARE_READ_WRITE_DELETE = 7;
        private const uint OPEN_EXISTING = 3;
        private const uint OPEN_REPARSE_POINT = 0x00200000;
        private const uint BACKUP_SEMANTICS = 0x02000000;
        private const uint DRIVE_REMOVABLE = 2;
        private const uint DRIVE_FIXED = 3;
        private const int FILE_BASIC_INFO_CLASS = 0;

        public static uint? ReadLocalVolume(string root)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null;

            var driveRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length != 3 || driveRoot[1] != ':')
                return null;

            var driveType = GetDriveTypeW(driveRoot);
            if (driveType != DRIVE_FIXED && driveType != DRIVE_REMOVABLE)
                return null;

            using var handle = Open(root, BACKUP_SEMANTICS);
            if (handle.IsInvalid)
                return null;
            var fileSystem = new StringBuilder(32);
            if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out var serial, IntPtr.Zero, IntPtr.Zero, fileSystem, (uint)fileSystem.Capacity) || !string.Equals(fileSystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
                return null;
            return serial;
        }

        public static bool TryWrite(BinaryWriter writer, string path, long expectedBytes, uint expectedVolume)
        {
            using var handle = Open(path, 0);
            if (handle.IsInvalid
                || !GetFileInformationByHandleEx(handle, FILE_BASIC_INFO_CLASS, out var basic, Marshal.SizeOf<NativeFileBasicInfo>())
                || basic.ChangeTime <= 0
                || !GetFileInformationByHandle(handle, out var info)
                || info.VolumeSerialNumber != expectedVolume
                || (info.FileIndexHigh == 0 && info.FileIndexLow == 0))
                return false;
            if ((basic.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException($"GameAsset source '{path}' is a linked resource or directory.");
            if ((((ulong)info.FileSizeHigh << 32) | info.FileSizeLow) != (ulong)expectedBytes)
                throw new IOException($"GameAsset source '{path}' changed during freshness measurement.");

            // ChangeTime survives ordinary restoration of the visible times via SetFileTime.
            // A writer that deliberately sets ChangeTime itself can defeat this NTFS marker.
            writer.Write(true);
            writer.Write(info.VolumeSerialNumber);
            writer.Write(info.FileIndexHigh);
            writer.Write(info.FileIndexLow);
            writer.Write(basic.CreationTime);
            writer.Write(basic.LastWriteTime);
            writer.Write(basic.ChangeTime);
            return true;
        }

        private static SafeFileHandle Open(string path, uint flags)
        {
            var nativePath = path.Replace('/', '\\');
            if (nativePath.Length > 3)
                nativePath = nativePath.TrimEnd('\\');
            if (!nativePath.StartsWith(@"\\?\", StringComparison.Ordinal))
                nativePath = @"\\?\" + nativePath;
            return CreateFileW(nativePath, FILE_READ_ATTRIBUTES, SHARE_READ_WRITE_DELETE, IntPtr.Zero, OPEN_EXISTING, flags | OPEN_REPARSE_POINT, IntPtr.Zero);
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPathName);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint disposition, uint flags, IntPtr templateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName, uint volumeNameSize, out uint serial, IntPtr maximumComponentLength, IntPtr fileSystemFlags, StringBuilder fileSystemName, uint fileSystemNameSize);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out NativeFileBasicInfo information, int size);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeFileHandleInfo information);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileBasicInfo
        {
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public long ChangeTime;
            public FileAttributes FileAttributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileHandleInfo
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint LinkCount;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }
    }
}
