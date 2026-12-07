using System.Diagnostics;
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
public sealed class RestartManagerService
{
    private const uint ErrorMoreData = 234;

    public unsafe IReadOnlyList<LockingProcessInfo> FindLockingProcesses(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        string[] files = filePaths
            .Where(f => !string.IsNullOrWhiteSpace(f) && File.Exists(f))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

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
                return [];
            }
        }

        try
        {
            // Register resources in batches of 64 to keep stack/pin overhead small.
            foreach (string[] batch in files.Chunk(64))
            {
                var pinned = new System.Runtime.InteropServices.GCHandle[batch.Length];
                var ptrs = new PCWSTR[batch.Length];
                try
                {
                    for (int i = 0; i < batch.Length; i++)
                    {
                        pinned[i] = System.Runtime.InteropServices.GCHandle.Alloc(batch[i], System.Runtime.InteropServices.GCHandleType.Pinned);
                        ptrs[i] = new PCWSTR((char*)pinned[i].AddrOfPinnedObject());
                    }

                    fixed (PCWSTR* pFiles = ptrs)
                    {
                        WIN32_ERROR regErr = PInvoke.RmRegisterResources(
                            sessionHandle,
                            (uint)ptrs.Length,
                            pFiles,
                            0,
                            null,
                            0,
                            null);
                        if (regErr != WIN32_ERROR.ERROR_SUCCESS)
                        {
                            // Continue with remaining files if one cannot be registered.
                            continue;
                        }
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

            uint pnProcInfoNeeded = 0;
            uint pnProcInfo = 0;
            uint rebootReasons = 0;

            WIN32_ERROR err = PInvoke.RmGetList(sessionHandle, out pnProcInfoNeeded, ref pnProcInfo, Span<RM_PROCESS_INFO>.Empty, out rebootReasons);
            if (err == WIN32_ERROR.ERROR_SUCCESS || pnProcInfoNeeded == 0)
            {
                return [];
            }

            if ((uint)err != ErrorMoreData)
            {
                return [];
            }

            // Allocate slightly extra headroom in case another process opens a file between calls.
            pnProcInfo = pnProcInfoNeeded + 4;
            var infos = new RM_PROCESS_INFO[pnProcInfo];

            err = PInvoke.RmGetList(sessionHandle, out pnProcInfoNeeded, ref pnProcInfo, infos.AsSpan(), out rebootReasons);
            if (err != WIN32_ERROR.ERROR_SUCCESS)
            {
                return [];
            }

            int currentPid = Environment.ProcessId;
            var results = new List<LockingProcessInfo>((int)pnProcInfo);
            var seenPids = new HashSet<int>();

            for (int i = 0; i < pnProcInfo; i++)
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

    public IReadOnlyList<LockingProcessInfo> FindLockingProcessesInDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return [];
        }

        // Check binaries and open data files without recursing through persist reparse points.
        var candidates = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(directoryPath);

        while (queue.Count > 0 && candidates.Count < 256)
        {
            string dir = queue.Dequeue();
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (ReparsePointManager.IsReparsePoint(entry))
                {
                    continue;
                }

                if (ReparsePointManager.IsDirectory(entry))
                {
                    queue.Enqueue(entry);
                }
                else
                {
                    string ext = Path.GetExtension(entry);
                    if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".ocx", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".pyd", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".node", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".lock", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".db", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(entry);
                    }
                }
            }
        }

        return FindLockingProcesses(candidates);
    }

    public async Task<bool> TryGracefullyCloseAsync(
        IEnumerable<LockingProcessInfo> processes,
        TimeSpan gracefulTimeout,
        bool forceKillFallback = false,
        CancellationToken cancellationToken = default)
    {
        bool allClosed = true;
        foreach (var info in processes)
        {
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
                        proc.Kill(entireProcessTree: true);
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
