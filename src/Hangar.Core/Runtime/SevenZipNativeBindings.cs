using System.Runtime.InteropServices;

namespace Hangar.Core.Runtime;

/// <summary>
/// Direct native COM bindings to 7z.dll (CreateObject / IInArchive / IInStream / IArchiveExtractCallback)
/// for high-performance extraction of .7z, .tar.xz, .xz, and .zip archives without spawning external CLIs.
/// </summary>
public sealed unsafe class SevenZipNativeBindings : IDisposable
{
    private static readonly Guid ClsidCFormat7z = new("23170f69-40c1-278a-1000-000110070000");
    private static readonly Guid ClsidCFormatZip = new("23170f69-40c1-278a-1000-000110010000");
    private static readonly Guid ClsidCFormatGZip = new("23170f69-40c1-278a-1000-000110ef0000");
    private static readonly Guid ClsidCFormatXz = new("23170f69-40c1-278a-1000-0001100c0000");
    private static readonly Guid ClsidCFormatTar = new("23170f69-40c1-278a-1000-000110ee0000");

    private const int HrOk = 0;
    private const int HrAbort = unchecked((int)0x80004004);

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
            Open(archive, new ManagedInStream(fileStream));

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

    /// <exception cref="InvalidDataException">7z.dll read the archive and found damaged data in it.</exception>
    /// <exception cref="IOException">7z.dll could not process the archive, which says nothing about its integrity.</exception>
    public void ExtractMapped(
        string archivePath,
        Guid formatClsid,
        IReadOnlyDictionary<uint, string> indexToDestinationFilePath,
        Action<double>? reportPercentage = null,
        CancellationToken cancellationToken = default)
    {
        var archive = CreateInArchive(formatClsid);
        try
        {
            using var fileStream = File.OpenRead(archivePath);
            var inStream = new ManagedInStream(fileStream);
            Open(archive, inStream);

            try
            {
                uint[] indices = [.. indexToDestinationFilePath.Keys.OrderBy(k => k)];
                if (indices.Length == 0)
                {
                    return;
                }

                using var callback = new MappedExtractCallback(indexToDestinationFilePath, reportPercentage, cancellationToken);
                int extractHr = archive.Extract(indices, (uint)indices.Length, 0, callback);
                cancellationToken.ThrowIfCancellationRequested();

                Exception? cause = callback.Error ?? inStream.Error;
                if (callback.FirstDamage is not null)
                {
                    throw new InvalidDataException(
                        $"The archive '{Path.GetFileName(archivePath)}' is damaged ({callback.FirstDamage}). Download it again.",
                        cause);
                }

                if (extractHr != HrOk || cause is not null || callback.FirstFailure is not null)
                {
                    string reason = cause?.Message ?? callback.FirstFailure ?? $"HRESULT 0x{extractHr:X8}";
                    throw new IOException($"7z.dll extraction failed: {reason}", cause);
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

    private static void Open(IInArchive archive, ManagedInStream stream)
    {
        ulong maxCheck = 128 * 1024;
        int hr = archive.Open(stream, ref maxCheck, null);

        // S_FALSE (1) means "not an archive of this format", so every non-zero result is a failure.
        if (hr != HrOk)
        {
            throw new IOException($"7z.dll could not open the archive: {stream.Error?.Message ?? $"HRESULT 0x{hr:X8}"}", stream.Error);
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
            yield break;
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

    // PROPVARIANT is 24 bytes in a 64-bit process and 7z.dll writes all of it.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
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

    // Interfaces that 7z.dll calls back into. Every method returns the raw HRESULT ([PreserveSig]), and output
    // pointers are nint because 7z.dll passes NULL for the results it does not need.
    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000300030000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInStream
    {
        [PreserveSig]
        int Read(nint data, uint size, nint processedSize);
        [PreserveSig]
        int Seek(long offset, uint seekOrigin, nint newPosition);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000300020000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISequentialOutStream
    {
        [PreserveSig]
        int Write(nint data, uint size, nint processedSize);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000600100000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IArchiveOpenCallback
    {
        [PreserveSig]
        int SetTotal(nint files, nint bytes);
        [PreserveSig]
        int SetCompleted(nint files, nint bytes);
    }

    [ComImport]
    [Guid("23170F69-40C1-278A-0000-000600200000")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IArchiveExtractCallback
    {
        [PreserveSig]
        int SetTotal(ulong total);
        [PreserveSig]
        int SetCompleted(nint completeValue);
        [PreserveSig]
        int GetStream(uint index, [MarshalAs(UnmanagedType.Interface)] out ISequentialOutStream? outStream, int askExtractMode);
        [PreserveSig]
        int PrepareOperation(int askExtractMode);
        [PreserveSig]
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

    private sealed class ManagedInStream(FileStream stream) : IInStream
    {
        public Exception? Error { get; private set; }

        public int Read(nint data, uint size, nint processedSize)
        {
            try
            {
                int read = stream.Read(new Span<byte>((void*)data, (int)Math.Min(size, int.MaxValue)));
                if (processedSize != nint.Zero)
                {
                    *(uint*)processedSize = (uint)read;
                }

                return HrOk;
            }
            catch (Exception ex)
            {
                Error ??= ex;
                return ex.HResult;
            }
        }

        public int Seek(long offset, uint seekOrigin, nint newPosition)
        {
            try
            {
                long position = stream.Seek(offset, (SeekOrigin)seekOrigin);
                if (newPosition != nint.Zero)
                {
                    *(long*)newPosition = position;
                }

                return HrOk;
            }
            catch (Exception ex)
            {
                // 7z.dll probes damaged archives with invalid offsets, so this is not recorded as an I/O error.
                return ex.HResult;
            }
        }
    }

    private sealed class ManagedOutStream(FileStream stream, Action<Exception> onError) : ISequentialOutStream, IDisposable
    {
        public int Write(nint data, uint size, nint processedSize)
        {
            try
            {
                int count = (int)Math.Min(size, int.MaxValue);
                stream.Write(new ReadOnlySpan<byte>((void*)data, count));
                if (processedSize != nint.Zero)
                {
                    *(uint*)processedSize = (uint)count;
                }

                return HrOk;
            }
            catch (Exception ex)
            {
                onError(ex);
                return ex.HResult;
            }
        }

        public void Dispose() => stream.Dispose();
    }

    private sealed class MappedExtractCallback(
        IReadOnlyDictionary<uint, string> targets,
        Action<double>? reportPercentage,
        CancellationToken cancellationToken) : IArchiveExtractCallback, IDisposable
    {
        private ManagedOutStream? _activeStream;
        private ulong _total;

        public string? FirstFailure { get; private set; }

        /// <summary>The first result that proves the archive itself is damaged, as opposed to unsupported.</summary>
        public string? FirstDamage { get; private set; }

        public Exception? Error { get; private set; }

        public int SetTotal(ulong total)
        {
            _total = total;
            return HrOk;
        }

        public int SetCompleted(nint completeValue) => Guard(() =>
        {
            if (completeValue != nint.Zero && _total > 0)
            {
                reportPercentage?.Invoke((double)*(ulong*)completeValue / _total * 100.0);
            }
        });

        public int PrepareOperation(int askExtractMode) => HrOk;

        public int GetStream(uint index, out ISequentialOutStream? outStream, int askExtractMode)
        {
            ManagedOutStream? opened = null;
            int hr = Guard(() =>
            {
                DisposeActive();
                if (askExtractMode != 0 /* kExtract */ || !targets.TryGetValue(index, out string? destPath))
                {
                    return;
                }

                string? dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                opened = _activeStream = new ManagedOutStream(fs, ex => Error ??= ex);
            });
            outStream = opened;
            return hr;
        }

        public int SetOperationResult(int operationResult) => Guard(() =>
        {
            DisposeActive();
            if (operationResult != 0)
            {
                FirstFailure ??= $"7z operation result code {operationResult}";
                FirstDamage ??= DescribeDamage(operationResult);
            }
        });

        // NArchive::NExtract::NOperationResult. Unsupported method (1), not an archive (7), wrong password (9)
        // and unknown codes are no proof of damage.
        private static string? DescribeDamage(int operationResult) => operationResult switch
        {
            2 => "data error",
            3 => "checksum error",
            4 => "missing data",
            5 => "unexpected end of data",
            6 => "data after the end",
            8 => "header error",
            _ => null,
        };

        /// <summary>Turns cancellation and managed exceptions into failing HRESULTs, keeping the original exception.</summary>
        private int Guard(Action action)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return HrAbort;
            }

            try
            {
                action();
                return HrOk;
            }
            catch (Exception ex)
            {
                Error ??= ex;
                return ex.HResult;
            }
        }

        private void DisposeActive()
        {
            _activeStream?.Dispose();
            _activeStream = null;
        }

        public void Dispose() => DisposeActive();
    }
}
