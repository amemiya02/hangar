using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Hangar.App.Services;

internal enum InstanceClaim
{
    /// <summary>This process is the one for its root.</summary>
    First,

    /// <summary>Another process is, and it has been asked to show its window.</summary>
    HandedOver,

    /// <summary>Another process is, but Windows does not let this one signal it, for example because it is elevated.</summary>
    Unreachable,

    /// <summary>The process that this one replaces has not exited in time.</summary>
    PreviousStillRunning
}

/// <summary>
/// Keeps one Hangar per root directory and Windows session. Windows releases the claim when the process ends in any way.
/// Dispose on the thread that made the claim.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    /// <summary>Names the process that a restarted Hangar takes over from; it is still running at that moment.</summary>
    public const string ReplacesArgName = "--replaces-pid";

    private readonly Mutex _claim;
    private readonly EventWaitHandle _activation;
    private RegisteredWaitHandle? _listener;

    private SingleInstance(Mutex claim, EventWaitHandle activation)
    {
        _claim = claim;
        _activation = activation;
    }

    public static InstanceClaim Claim(string rootDirectory, int? replacedProcessId, TimeSpan exitTimeout, out SingleInstance? instance)
    {
        instance = null;
        if (replacedProcessId is { } processId && !WaitForExit(processId, exitTimeout))
        {
            return InstanceClaim.PreviousStillRunning;
        }

        string name = NameFor(rootDirectory);
        Mutex? claim = null;
        EventWaitHandle? activation = null;
        try
        {
            claim = new Mutex(false, name);
            activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".activate");
            if (TryOwn(claim))
            {
                instance = new SingleInstance(claim, activation);
                return InstanceClaim.First;
            }

            // Stays set until the first instance listens, if that one is still starting.
            activation.Set();
            return InstanceClaim.HandedOver;
        }
        catch (UnauthorizedAccessException)
        {
            return InstanceClaim.Unreachable;
        }
        finally
        {
            if (instance is null)
            {
                claim?.Dispose();
                activation?.Dispose();
            }
        }
    }

    public static string NameFor(string rootDirectory)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory)).ToUpperInvariant();
        return $@"Local\Hangar.App.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))}";
    }

    /// <param name="activated">Called on a pool thread each time Hangar is started again for this root.</param>
    public void Listen(Action activated) => _listener = ThreadPool.RegisterWaitForSingleObject(
        _activation,
        (_, _) => activated(),
        null,
        Timeout.Infinite,
        executeOnlyOnce: false);

    public void Dispose()
    {
        _listener?.Unregister(null);
        _activation.Dispose();
        _claim.ReleaseMutex();
        _claim.Dispose();
    }

    private static bool TryOwn(Mutex claim)
    {
        try
        {
            return claim.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // The previous owner ended without releasing it; the claim is ours now.
            return true;
        }
    }

    /// <summary>Looks the process up instead of waiting on a handle, which another user's process may refuse.</summary>
    private static bool WaitForExit(int processId, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (IsRunning(processId))
        {
            if (clock.Elapsed > timeout)
            {
                return false;
            }

            Thread.Sleep(50);
        }

        return true;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var _ = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
