using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.RestartManager;

namespace Hangar.Core.Runtime;

public sealed record LockingProcessInfo(
    int ProcessId,
    string ApplicationName,
    string? ServiceShortName,
    string ApplicationType,
    bool IsRestartable);

/// <summary>
/// Uses the native Windows Restart Manager API (RmStartSession, RmRegisterResources, RmGetList)
/// to detect processes locking executables/DLLs inside an active portable app directory before atomic swap.
/// </summary>
public sealed partial class RestartManagerService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>Restart Manager types whose termination would take down the desktop, the system or a service.</summary>
    private static readonly string[] ProtectedApplicationTypes =
    [
        nameof(RM_APP_TYPE.RmExplorer), nameof(RM_APP_TYPE.RmCritical), nameof(RM_APP_TYPE.RmService)
    ];

    private static readonly string[] LockableDataExtensions = [".dll", ".ocx", ".pyd", ".node", ".lock", ".db"];

    private static readonly EnumerationOptions EveryAccessibleEntry = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true
    };

    public IReadOnlyList<LockingProcessInfo> FindLockingProcesses(IEnumerable<string> filePaths) =>
        QueryRestartManager(filePaths, out _);

    /// <summary>
    /// Lists processes that hold binaries or databases below the directory open, or that were started from it.
    /// Restart Manager can fail on a machine for good, so its failure is only reported through onIncomplete:
    /// running executables are still found by their image path.
    /// </summary>
    public IReadOnlyList<LockingProcessInfo> FindLockingProcessesInDirectory(string directoryPath, Action<string>? onIncomplete = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return [];
        }

        // Check binaries and open data files without recursing through persist reparse points.
        var executables = new List<string>();
        var dataFiles = new List<string>();
        var queue = new Queue<DirectoryInfo>();
        queue.Enqueue(new DirectoryInfo(directoryPath));

        while (queue.TryDequeue(out var dir))
        {
            foreach (var entry in dir.EnumerateFileSystemInfos("*", EveryAccessibleEntry))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (entry is DirectoryInfo subDirectory)
                {
                    queue.Enqueue(subDirectory);
                }
                else if (entry.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    executables.Add(entry.FullName);
                }
                else if (LockableDataExtensions.Contains(entry.Extension, StringComparer.OrdinalIgnoreCase))
                {
                    dataFiles.Add(entry.FullName);
                }
            }
        }

        var results = new List<LockingProcessInfo>(QueryRestartManager(executables.Concat(dataFiles), out bool complete));
        if (!complete)
        {
            onIncomplete?.Invoke("Windows Restart Manager could not check every file; only running executables were checked for the rest.");
        }

        if (executables.Count > 0)
        {
            results.AddRange(FindProcessesStartedFrom(directoryPath).Where(p => results.All(r => r.ProcessId != p.ProcessId)).ToList());
        }

        return results;
    }

    /// <summary>Lists running processes whose executable lies below the directory.</summary>
    public static IReadOnlyList<LockingProcessInfo> FindProcessesStartedFrom(string directoryPath)
    {
        string prefix = Path.GetFullPath(directoryPath).TrimEnd('\\') + "\\";
        char[] pathBuffer = new char[32 * 1024];
        var results = new List<LockingProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id != Environment.ProcessId &&
                    TryGetImagePath(process.Id, pathBuffer) is { } image &&
                    image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new LockingProcessInfo(
                        process.Id,
                        process.ProcessName,
                        ServiceShortName: null,
                        nameof(RM_APP_TYPE.RmUnknownApp),
                        IsRestartable: false));
                }
            }
        }

        return results;
    }

    private static unsafe List<LockingProcessInfo> QueryRestartManager(IEnumerable<string> filePaths, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        string[] files = filePaths
            .Where(f => !string.IsNullOrWhiteSpace(f) && File.Exists(f))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        complete = true;
        if (files.Length == 0)
        {
            return [];
        }

        char[] sessionKey = new char[64];
        uint sessionHandle = 0;

        fixed (char* pSessionKey = sessionKey)
        {
            WIN32_ERROR startErr = PInvoke.RmStartSession(&sessionHandle, 0, new PWSTR(pSessionKey));
            if (startErr != WIN32_ERROR.ERROR_SUCCESS)
            {
                complete = false;
                return [];
            }
        }

        try
        {
            // Register resources in batches of 64 to keep stack/pin overhead small.
            foreach (string[] batch in files.Chunk(64))
            {
                if (!RegisterFiles(sessionHandle, batch))
                {
                    // One bad file fails its whole batch, so register the others one by one.
                    foreach (string file in batch)
                    {
                        complete &= RegisterFiles(sessionHandle, [file]);
                    }
                }
            }

            // Another process can open a file between two calls, so grow the buffer until the list fits.
            RM_PROCESS_INFO[] infos = [];
            uint count = 0;
            WIN32_ERROR err = WIN32_ERROR.ERROR_MORE_DATA;
            for (int attempt = 0; attempt < 6 && err == WIN32_ERROR.ERROR_MORE_DATA; attempt++)
            {
                count = (uint)infos.Length;
                err = PInvoke.RmGetList(sessionHandle, out uint needed, ref count, infos.AsSpan(), out _);
                if (err == WIN32_ERROR.ERROR_MORE_DATA)
                {
                    infos = new RM_PROCESS_INFO[needed + 4];
                }
            }

            if (err != WIN32_ERROR.ERROR_SUCCESS)
            {
                complete = false;
                return [];
            }

            int currentPid = Environment.ProcessId;
            var results = new List<LockingProcessInfo>((int)count);
            var seenPids = new HashSet<int>();

            for (int i = 0; i < count; i++)
            {
                int pid = (int)infos[i].Process.dwProcessId;
                if (pid <= 0 || pid == currentPid || !seenPids.Add(pid))
                {
                    continue;
                }

                string appName = infos[i].strAppName.ToString();
                string serviceName = infos[i].strServiceShortName.ToString();
                results.Add(new LockingProcessInfo(
                    ProcessId: pid,
                    ApplicationName: string.IsNullOrWhiteSpace(appName) ? $"PID {pid}" : appName,
                    ServiceShortName: string.IsNullOrWhiteSpace(serviceName) ? null : serviceName,
                    ApplicationType: infos[i].ApplicationType.ToString(),
                    IsRestartable: infos[i].bRestartable));
            }

            return results;
        }
        finally
        {
            _ = PInvoke.RmEndSession(sessionHandle);
        }
    }

    private static unsafe bool RegisterFiles(uint sessionHandle, string[] batch)
    {
        var pinned = new GCHandle[batch.Length];
        var ptrs = new PCWSTR[batch.Length];
        try
        {
            for (int i = 0; i < batch.Length; i++)
            {
                pinned[i] = GCHandle.Alloc(batch[i], GCHandleType.Pinned);
                ptrs[i] = new PCWSTR((char*)pinned[i].AddrOfPinnedObject());
            }

            fixed (PCWSTR* pFiles = ptrs)
            {
                return PInvoke.RmRegisterResources(sessionHandle, (uint)ptrs.Length, pFiles, 0, null, 0, null) == WIN32_ERROR.ERROR_SUCCESS;
            }
        }
        finally
        {
            for (int i = 0; i < pinned.Length; i++)
            {
                if (pinned[i].IsAllocated)
                {
                    pinned[i].Free();
                }
            }
        }
    }

    private static string? TryGetImagePath(int processId, char[] buffer)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == nint.Zero)
        {
            return null;
        }

        try
        {
            uint length = (uint)buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, (int)length) : null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(nint process, uint flags, [Out] char[] imageName, ref uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>
    /// Asks each process to close and, with forceKillFallback, ends that process (never its children, which may be unrelated programs).
    /// Explorer, critical and service processes are left alone and make the result false.
    /// </summary>
    public async Task<bool> TryGracefullyCloseAsync(
        IEnumerable<LockingProcessInfo> processes,
        TimeSpan gracefulTimeout,
        bool forceKillFallback = false,
        CancellationToken cancellationToken = default)
    {
        bool allClosed = true;
        foreach (var info in processes)
        {
            if (ProtectedApplicationTypes.Contains(info.ApplicationType, StringComparer.Ordinal))
            {
                allClosed = false;
                continue;
            }

            try
            {
                using var proc = Process.GetProcessById(info.ProcessId);
                if (proc.HasExited)
                {
                    continue;
                }

                if (proc.MainWindowHandle != nint.Zero)
                {
                    proc.CloseMainWindow();
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(gracefulTimeout);
                try
                {
                    await proc.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (forceKillFallback && !proc.HasExited)
                    {
                        proc.Kill();
                        await proc.WaitForExitAsync(cancellationToken);
                    }
                    else
                    {
                        allClosed = false;
                    }
                }
            }
            catch (ArgumentException)
            {
                // Already exited
            }
            catch
            {
                allClosed = false;
            }
        }

        return allClosed;
    }
}
