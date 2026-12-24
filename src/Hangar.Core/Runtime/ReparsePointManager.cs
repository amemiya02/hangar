using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Hangar.Core.Runtime;

/// <summary>
/// Safe NTFS Reparse Point manager:
/// - Creates and atomically swaps NTFS Directory Junctions (no admin required).
/// - Creates NTFS Hard Links for persisted files.
/// - NEVER traverses through FILE_ATTRIBUTE_REPARSE_POINT during upgrades or uninstalls.
/// </summary>
public static class ReparsePointManager
{
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint FileAttributeReparsePoint = 0x0400;
    private const uint FileAttributeDirectory = 0x0010;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const string NonInterpretedPathPrefix = @"\??\";
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    public static bool IsReparsePoint(string path)
    {
        uint attrs = GetAttributes(path);
        return attrs != InvalidFileAttributes && (attrs & FileAttributeReparsePoint) != 0;
    }

    public static bool IsDirectory(string path)
    {
        uint attrs = GetAttributes(path);
        return attrs != InvalidFileAttributes && (attrs & FileAttributeDirectory) != 0;
    }

    /// <summary>
    /// Creates an NTFS Directory Junction at junctionPath pointing to targetDirectory.
    /// If junctionPath is already a junction, updates its target atomically in-place via FSCTL_SET_REPARSE_POINT.
    /// </summary>
    public static unsafe void CreateOrSwapJunction(string junctionPath, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(junctionPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        string fullJunction = Path.GetFullPath(junctionPath).TrimEnd('\\');
        string fullTarget = Path.GetFullPath(targetDirectory).TrimEnd('\\');

        if ((fullJunction + "\\").StartsWith(fullTarget + "\\", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Cannot create junction at '{fullJunction}': its target '{fullTarget}' contains the junction itself.");
        }

        if (!Directory.Exists(fullTarget))
        {
            Directory.CreateDirectory(fullTarget);
        }

        string? parent = Path.GetDirectoryName(fullJunction);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        uint existingAttrs = GetAttributes(fullJunction);
        if (existingAttrs == InvalidFileAttributes)
        {
            Directory.CreateDirectory(fullJunction);
        }
        else if ((existingAttrs & FileAttributeReparsePoint) == 0)
        {
            if ((existingAttrs & FileAttributeDirectory) == 0)
            {
                throw new IOException($"Cannot create junction at '{fullJunction}': a regular file exists at that path.");
            }

            // Regular empty directory can be converted into a junction; non-empty regular directories must not be overwritten.
            if (Directory.EnumerateFileSystemEntries(fullJunction).Any())
            {
                throw new IOException($"Cannot create junction at '{fullJunction}': a non-empty regular directory exists.");
            }
        }

        // Prepare REPARSE_DATA_BUFFER for IO_REPARSE_TAG_MOUNT_POINT.
        string substituteName = NonInterpretedPathPrefix + fullTarget;
        string printName = fullTarget;

        byte[] substituteBytes = Encoding.Unicode.GetBytes(substituteName);
        byte[] printBytes = Encoding.Unicode.GetBytes(printName);

        int pathBufferBytes = substituteBytes.Length + 2 + printBytes.Length + 2;
        ushort reparseDataLength = checked((ushort)(8 + pathBufferBytes));
        byte[] buffer = new byte[8 + reparseDataLength];

        // Header: ReparseTag (4) + ReparseDataLength (2) + Reserved (2)
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
        BitConverter.TryWriteBytes(buffer.AsSpan(4, 2), reparseDataLength);
        BitConverter.TryWriteBytes(buffer.AsSpan(6, 2), (ushort)0);

        // MountPointReparseBuffer header:
        // SubstituteNameOffset (2) + SubstituteNameLength (2) + PrintNameOffset (2) + PrintNameLength (2)
        BitConverter.TryWriteBytes(buffer.AsSpan(8, 2), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(10, 2), checked((ushort)substituteBytes.Length));
        BitConverter.TryWriteBytes(buffer.AsSpan(12, 2), checked((ushort)(substituteBytes.Length + 2)));
        BitConverter.TryWriteBytes(buffer.AsSpan(14, 2), checked((ushort)printBytes.Length));

        // PathBuffer: SubstituteName + NUL + PrintName + NUL
        substituteBytes.CopyTo(buffer, 16);
        printBytes.CopyTo(buffer, 16 + substituteBytes.Length + 2);

        using SafeFileHandle handle = OpenReparsePointHandle(fullJunction, writeAccess: true);
        fixed (byte* pBuf = buffer)
        {
            uint bytesReturned = 0;
            BOOL ok = DeviceIoControlSafe(
                handle,
                PInvoke.FSCTL_SET_REPARSE_POINT,
                pBuf,
                (uint)buffer.Length,
                null,
                0,
                &bytesReturned);

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"FSCTL_SET_REPARSE_POINT failed for '{fullJunction}' -> '{fullTarget}'.");
            }
        }
    }

    public static unsafe string? GetJunctionTarget(string junctionPath)
    {
        if (!IsReparsePoint(junctionPath))
        {
            return null;
        }

        using SafeFileHandle handle = OpenReparsePointHandle(junctionPath, writeAccess: false);
        byte[] buffer = new byte[16 * 1024];

        fixed (byte* pBuf = buffer)
        {
            uint bytesReturned = 0;
            BOOL ok = DeviceIoControlSafe(
                handle,
                PInvoke.FSCTL_GET_REPARSE_POINT,
                null,
                0,
                pBuf,
                (uint)buffer.Length,
                &bytesReturned);

            if (!ok || bytesReturned < 16)
            {
                return null;
            }
        }

        uint tag = BitConverter.ToUInt32(buffer, 0);
        if (tag != IoReparseTagMountPoint)
        {
            return null;
        }

        ushort subOffset = BitConverter.ToUInt16(buffer, 8);
        ushort subLength = BitConverter.ToUInt16(buffer, 10);
        if (16 + subOffset + subLength > buffer.Length)
        {
            return null;
        }

        string target = Encoding.Unicode.GetString(buffer, 16 + subOffset, subLength);
        if (target.StartsWith(NonInterpretedPathPrefix, StringComparison.Ordinal))
        {
            target = target[NonInterpretedPathPrefix.Length..];
        }

        return target;
    }

    public static void CreateHardLink(string linkPath, string existingFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingFilePath);

        string fullLink = Path.GetFullPath(linkPath);
        string fullExisting = Path.GetFullPath(existingFilePath);

        string? parent = Path.GetDirectoryName(fullLink);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (File.Exists(fullLink))
        {
            File.Delete(fullLink);
        }

        BOOL ok = PInvoke.CreateHardLink(ToExtendedPath(fullLink), ToExtendedPath(fullExisting));
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"CreateHardLinkW failed for '{fullLink}' -> '{fullExisting}'.");
        }
    }

    /// <summary>
    /// Removes ONLY the reparse point (junction or symlink) without ever touching its target contents.
    /// </summary>
    public static unsafe void RemoveReparsePointOnly(string path)
    {
        uint attrs = GetAttributes(path);
        if (attrs == InvalidFileAttributes)
        {
            return;
        }

        if ((attrs & FileAttributeReparsePoint) == 0)
        {
            throw new InvalidOperationException($"Path '{path}' is not a reparse point.");
        }

        if ((attrs & FileAttributeDirectory) != 0)
        {
            // Clear reparse tag explicitly first, then remove the empty directory stub.
            using (SafeFileHandle handle = OpenReparsePointHandle(path, writeAccess: true))
            {
                uint tag = ReadReparseTag(handle);
                if (tag != 0)
                {
                    byte[] header = new byte[8];
                    BitConverter.TryWriteBytes(header.AsSpan(0, 4), tag);
                    fixed (byte* pHeader = header)
                    {
                        uint bytesReturned = 0;
                        DeviceIoControlSafe(
                            handle,
                            PInvoke.FSCTL_DELETE_REPARSE_POINT,
                            pHeader,
                            (uint)header.Length,
                            null,
                            0,
                            &bytesReturned);
                    }
                }
            }

            if (!PInvoke.RemoveDirectory(ToExtendedPath(path)))
            {
                int err = Marshal.GetLastWin32Error();
                if (err is not ErrorFileNotFound and not ErrorPathNotFound)
                {
                    throw new Win32Exception(err, $"RemoveDirectoryW failed after unlinking reparse point '{path}'.");
                }
            }
        }
        else
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Safely deletes a directory tree while guaranteeing that NO NTFS Junction or Symlink
    /// (FILE_ATTRIBUTE_REPARSE_POINT) is ever traversed or has its target contents deleted.
    /// </summary>
    public static void SafeDeleteDirectory(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return;
        }

        uint rootAttrs = GetAttributesOrThrow(rootPath);
        if (rootAttrs == InvalidFileAttributes)
        {
            return;
        }

        // If the root itself is a reparse point, unlink ONLY the reparse point!
        if ((rootAttrs & FileAttributeReparsePoint) != 0)
        {
            RemoveReparsePointOnly(rootPath);
            return;
        }

        if ((rootAttrs & FileAttributeDirectory) == 0)
        {
            ClearReadOnlyAndDeleteFile(rootPath);
            return;
        }

        // Depth-first post-order traversal without crossing reparse points.
        var stack = new Stack<(string Path, bool Visited)>();
        stack.Push((rootPath, false));

        while (stack.Count > 0)
        {
            var (current, visited) = stack.Pop();
            if (visited)
            {
                ClearReadOnlyAttributes(current);
                if (!PInvoke.RemoveDirectory(ToExtendedPath(current)))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err is not ErrorFileNotFound and not ErrorPathNotFound)
                    {
                        throw new Win32Exception(err, $"Failed to remove directory '{current}'.");
                    }
                }

                continue;
            }

            stack.Push((current, true));

            foreach (string entry in Directory.EnumerateFileSystemEntries(current))
            {
                uint attrs = GetAttributesOrThrow(entry);
                if (attrs == InvalidFileAttributes)
                {
                    continue;
                }

                if ((attrs & FileAttributeReparsePoint) != 0)
                {
                    // CRITICAL SAFETY INVARIANT: unlink the junction/symlink itself; NEVER traverse!
                    RemoveReparsePointOnly(entry);
                }
                else if ((attrs & FileAttributeDirectory) != 0)
                {
                    stack.Push((entry, false));
                }
                else
                {
                    ClearReadOnlyAndDeleteFile(entry);
                }
            }
        }
    }

    private static uint GetAttributes(string path) => PInvoke.GetFileAttributes(ToExtendedPath(path));

    /// <summary>
    /// Returns InvalidFileAttributes only when the path does not exist, so that an unreadable entry is never mistaken for a deleted one.
    /// </summary>
    private static uint GetAttributesOrThrow(string path)
    {
        uint attrs = GetAttributes(path);
        if (attrs == InvalidFileAttributes)
        {
            int err = Marshal.GetLastWin32Error();
            if (err is not ErrorFileNotFound and not ErrorPathNotFound)
            {
                throw new Win32Exception(err, $"Failed to read the attributes of '{path}'.");
            }
        }

        return attrs;
    }

    /// <summary>
    /// Raw Win32 calls stop at MAX_PATH unless the path is fully qualified and carries the \\?\ prefix (.NET file APIs add it themselves).
    /// </summary>
    private static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        string fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static unsafe uint ReadReparseTag(SafeFileHandle handle)
    {
        byte[] buffer = new byte[16 * 1024];
        fixed (byte* pBuf = buffer)
        {
            uint bytesReturned = 0;
            BOOL ok = DeviceIoControlSafe(
                handle,
                PInvoke.FSCTL_GET_REPARSE_POINT,
                null,
                0,
                pBuf,
                (uint)buffer.Length,
                &bytesReturned);
            return ok && bytesReturned >= 4 ? BitConverter.ToUInt32(buffer, 0) : 0;
        }
    }

    private static unsafe BOOL DeviceIoControlSafe(
        SafeFileHandle handle,
        uint ioControlCode,
        void* inBuffer,
        uint inBufferSize,
        void* outBuffer,
        uint outBufferSize,
        uint* bytesReturned)
    {
        bool refAdded = false;
        try
        {
            handle.DangerousAddRef(ref refAdded);
            return PInvoke.DeviceIoControl(
                new HANDLE(handle.DangerousGetHandle()),
                ioControlCode,
                inBuffer,
                inBufferSize,
                outBuffer,
                outBufferSize,
                bytesReturned,
                null);
        }
        finally
        {
            if (refAdded)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static SafeFileHandle OpenReparsePointHandle(string path, bool writeAccess)
    {
        uint access = writeAccess ? 0x40000000u | 0x80000000u /* GENERIC_WRITE | GENERIC_READ */ : 0x80000000u;
        SafeFileHandle handle = PInvoke.CreateFile(
            ToExtendedPath(path),
            access,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
            null);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(err, $"CreateFileW failed while opening reparse point '{path}'.");
        }

        return handle;
    }

    private static void ClearReadOnlyAttributes(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Best-effort attribute normalization
        }
    }

    private static void ClearReadOnlyAndDeleteFile(string filePath)
    {
        ClearReadOnlyAttributes(filePath);
        File.Delete(filePath);
    }
}
