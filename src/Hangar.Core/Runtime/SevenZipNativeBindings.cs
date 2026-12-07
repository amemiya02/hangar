using System.Runtime.InteropServices;

namespace Hangar.Core.Runtime;

/// <summary>
/// Direct native COM bindings to 7z.dll (CreateObject / IInArchive / IInStream / IArchiveExtractCallback)
/// for high-performance extraction of .7z, .tar.xz, .xz, and .zip archives without spawning external CLIs.
/// </summary>
public sealed class SevenZipNativeBindings : IDisposable
{
    private static readonly Guid ClsidCFormat7z = new("23170f69-40c1-278a-1000-000110070000");
    private static readonly Guid ClsidCFormatZip = new("23170f69-40c1-278a-1000-000110010000");
    private static readonly Guid ClsidCFormatGZip = new("23170f69-40c1-278a-1000-000110ef0000");
    private static readonly Guid ClsidCFormatXz = new("23170f69-40c1-278a-1000-0001100c0000");
    private static readonly Guid ClsidCFormatTar = new("23170f69-40c1-278a-1000-000110ee0000");

    private const uint KpidPath = 3;
    private const uint KpidIsDir = 6;
    private const uint KpidSize = 7;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateObjectDelegate(
        [In] ref Guid classId,
        [In] ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out object outObject);

    private readonly nint _libraryHandle;
    private readonly CreateObjectDelegate _createObject;

    private SevenZipNativeBindings(nint libraryHandle, CreateObjectDelegate createObject, string dllPath)
    {
        _libraryHandle = libraryHandle;
        _createObject = createObject;
        DllPath = dllPath;
    }

    public string DllPath { get; }

    public static SevenZipNativeBindings? TryLoad(string? explicitDllPath = null)
    {
        foreach (string candidate in EnumerateCandidatePaths(explicitDllPath))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (NativeLibrary.TryLoad(candidate, out nint handle))
            {
                if (NativeLibrary.TryGetExport(handle, "CreateObject", out nint export))
                {
                    var createObj = Marshal.GetDelegateForFunctionPointer<CreateObjectDelegate>(export);
                    return new SevenZipNativeBindings(handle, createObj, candidate);
                }

                NativeLibrary.Free(handle);
            }
        }

        return null;
    }

    public static bool TryGetFormatClsid(string fileName, out Guid clsid)
    {
        string lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".7z", StringComparison.Ordinal))
        {
            clsid = ClsidCFormat7z;
            return true;
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            clsid = ClsidCFormatZip;
            return true;
        }

        if (lower.EndsWith(".xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            clsid = ClsidCFormatXz;
            return true;
        }

        if (lower.EndsWith(".gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            clsid = ClsidCFormatGZip;
            return true;
        }

        if (lower.EndsWith(".tar", StringComparison.Ordinal))
        {
            clsid = ClsidCFormatTar;
            return true;
        }

        clsid = Guid.Empty;
        return false;
    }

    public IReadOnlyList<SevenZipEntryInfo> ListEntries(string archivePath, Guid formatClsid)
    {
        var archive = CreateInArchive(formatClsid);
        try
        {
            using var fileStream = File.OpenRead(archivePath);
            var inStream = new ManagedInStream(fileStream);
            ulong maxCheck = 128 * 1024;
            int hr = archive.Open(inStream, ref maxCheck, null);
            if (hr != 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            try
            {
                uint count = archive.GetNumberOfItems();
                var entries = new List<SevenZipEntryInfo>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    string path = ReadStringProperty(archive, i, KpidPath) ?? string.Empty;
                    bool isDir = ReadBoolProperty(archive, i, KpidIsDir);
                    ulong size = ReadUInt64Property(archive, i, KpidSize);
                    entries.Add(new SevenZipEntryInfo(i, path, isDir, size));
                }

                return entries;
            }
            finally
            {
                archive.Close();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(archive);
        }
    }

    public void ExtractMapped(
        string archivePath,
        Guid formatClsid,
        IReadOnlyDictionary<uint, string> indexToDestinationFilePath)
    {
        var archive = CreateInArchive(formatClsid);
        try
        {
            using var fileStream = File.OpenRead(archivePath);
            var inStream = new ManagedInStream(fileStream);
            ulong maxCheck = 128 * 1024;
            int hr = archive.Open(inStream, ref maxCheck, null);
            if (hr != 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            try
            {
                uint[] indices = [.. indexToDestinationFilePath.Keys.OrderBy(k => k)];
                if (indices.Length == 0)
                {
                    return;
                }

                using var callback = new MappedExtractCallback(indexToDestinationFilePath);
                int extractHr = archive.Extract(indices, (uint)indices.Length, 0, callback);
                if (extractHr != 0)
                {
                    Marshal.ThrowExceptionForHR(extractHr);
                }

                if (callback.FirstFailure is not null)
                {
                    throw new IOException($"7z.dll extraction failed: {callback.FirstFailure}");
                }
            }
            finally
            {
                archive.Close();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(archive);
        }
    }

    private IInArchive CreateInArchive(Guid clsid)
    {
        Guid iid = typeof(IInArchive).GUID;
        int hr = _createObject(ref clsid, ref iid, out object obj);
        if (hr != 0 || obj is not IInArchive archive)
        {
            Marshal.ThrowExceptionForHR(hr != 0 ? hr : unchecked((int)0x80004005));
            throw new InvalidOperationException("Failed to instantiate 7z.dll IInArchive.");
        }

        return archive;
    }

    private static string? ReadStringProperty(IInArchive archive, uint index, uint propId)
    {
        var prop = new PropVariant();
        try
        {
            archive.GetProperty(index, propId, ref prop);
            return prop.VarType == 8 /* VT_BSTR */ && prop.PointerValue != nint.Zero
                ? Marshal.PtrToStringBSTR(prop.PointerValue)
                : null;
        }
        finally
        {
            prop.Clear();
        }
    }

    private static bool ReadBoolProperty(IInArchive archive, uint index, uint propId)
    {
        var prop = new PropVariant();
        try
        {
            archive.GetProperty(index, propId, ref prop);
            return prop.VarType == 11 /* VT_BOOL */ && prop.ShortValue != 0;
        }
        finally
        {
            prop.Clear();
        }
    }

    private static ulong ReadUInt64Property(IInArchive archive, uint index, uint propId)
    {
        var prop = new PropVariant();
        try
        {
            archive.GetProperty(index, propId, ref prop);
            return prop.VarType switch
            {
                21 /* VT_UI8 */ => prop.UInt64Value,
                19 /* VT_UI4 */ => prop.UInt32Value,
                20 /* VT_I8 */ => (ulong)Math.Max(0, prop.Int64Value),
                3 /* VT_I4 */ => (ulong)Math.Max(0, prop.Int32Value),
                _ => 0
            };
        }
        finally
        {
            prop.Clear();
        }
    }

    private static IEnumerable<string> EnumerateCandidatePaths(string? explicitDllPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitDllPath))
        {
            yield return explicitDllPath;
        }

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "7z.dll");
        yield return Path.Combine(baseDir, "native", "7z.dll");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.dll");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.dll");
    }

    public void Dispose()
    {
        if (_libraryHandle != nint.Zero)
        {
            NativeLibrary.Free(_libraryHandle);
        }
    }

    public sealed record SevenZipEntryInfo(uint Index, string Path, bool IsDirectory, ulong Size);

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(2)] public ushort Reserved1;
        [FieldOffset(4)] public ushort Reserved2;
        [FieldOffset(6)] public ushort Reserved3;
        [FieldOffset(8)] public nint PointerValue;
        [FieldOffset(8)] public short ShortValue;
        [FieldOffset(8)] public int Int32Value;
        [FieldOffset(8)] public uint UInt32Value;
        [FieldOffset(8)] public long Int64Value;
        [FieldOffset(8)] public ulong UInt64Value;

        public void Clear()
        {
            if (VarType == 8 /* VT_BSTR */ && PointerValue != nint.Zero)
            {
                Marshal.FreeBSTR(PointerValue);
                PointerValue = nint.Zero;
            }

            VarType = 0;
        }
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000300030000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInStream
    {
        int Read([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] data, uint size, out uint processedSize);
        int Seek(long offset, uint seekOrigin, out ulong newPosition);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000300020000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISequentialOutStream
    {
        int Write([In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] data, uint size, out uint processedSize);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000600100000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IArchiveOpenCallback
    {
        int SetTotal(nint files, nint bytes);
        int SetCompleted(nint files, nint bytes);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000600200000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IArchiveExtractCallback
    {
        int SetTotal(ulong total);
        int SetCompleted([In] ref ulong completeValue);
        int GetStream(uint index, [MarshalAs(UnmanagedType.Interface)] out ISequentialOutStream? outStream, int askExtractMode);
        int PrepareOperation(int askExtractMode);
        int SetOperationResult(int operationResult);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000600600000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInArchive
    {
        [PreserveSig]
        int Open(IInStream stream, [In] ref ulong maxCheckStartPosition, IArchiveOpenCallback? openArchiveCallback);
        void Close();
        uint GetNumberOfItems();
        void GetProperty(uint index, uint propId, ref PropVariant value);
        [PreserveSig]
        int Extract(
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] uint[]? indices,
            uint numItems,
            int testMode,
            IArchiveExtractCallback extractCallback);
    }

    private sealed class ManagedInStream(Stream stream) : IInStream
    {
        public int Read(byte[] data, uint size, out uint processedSize)
        {
            int read = stream.Read(data, 0, (int)Math.Min(size, (uint)data.Length));
            processedSize = (uint)Math.Max(0, read);
            return 0;
        }

        public int Seek(long offset, uint seekOrigin, out ulong newPosition)
        {
            SeekOrigin origin = seekOrigin switch
            {
                0 => SeekOrigin.Begin,
                1 => SeekOrigin.Current,
                2 => SeekOrigin.End,
                _ => SeekOrigin.Begin
            };
            newPosition = (ulong)stream.Seek(offset, origin);
            return 0;
        }
    }

    private sealed class ManagedOutStream(FileStream stream) : ISequentialOutStream, IDisposable
    {
        public int Write(byte[] data, uint size, out uint processedSize)
        {
            int count = (int)Math.Min(size, (uint)data.Length);
            stream.Write(data, 0, count);
            processedSize = (uint)count;
            return 0;
        }

        public void Dispose() => stream.Dispose();
    }

    private sealed class MappedExtractCallback(IReadOnlyDictionary<uint, string> targets) : IArchiveExtractCallback, IDisposable
    {
        private ManagedOutStream? _activeStream;
        public string? FirstFailure { get; private set; }

        public int SetTotal(ulong total) => 0;
        public int SetCompleted(ref ulong completeValue) => 0;
        public int PrepareOperation(int askExtractMode) => 0;

        public int GetStream(uint index, out ISequentialOutStream? outStream, int askExtractMode)
        {
            DisposeActive();
            outStream = null;
            if (askExtractMode != 0 /* kExtract */ || !targets.TryGetValue(index, out string? destPath))
            {
                return 0;
            }

            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
            _activeStream = new ManagedOutStream(fs);
            outStream = _activeStream;
            return 0;
        }

        public int SetOperationResult(int operationResult)
        {
            DisposeActive();
            if (operationResult != 0 && FirstFailure is null)
            {
                FirstFailure = $"7z operation result code {operationResult}";
            }

            return 0;
        }

        private void DisposeActive()
        {
            _activeStream?.Dispose();
            _activeStream = null;
        }

        public void Dispose() => DisposeActive();
    }
}
