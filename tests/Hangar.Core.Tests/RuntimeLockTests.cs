using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

/// <summary>Runtime behaviour while the app is running. Every process is a copy of cmd.exe started by the test itself.</summary>
public sealed class RuntimeLockTests : RuntimeTestBase
{
    [Theory]
    [InlineData("RmExplorer")]
    [InlineData("RmCritical")]
    [InlineData("RmService")]
    public async Task ShellCriticalAndServiceProcessesAreNeverClosed(string applicationType)
    {
        using var running = await RunningProcess.StartAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        var info = new LockingProcessInfo(running.Process.Id, "harmless", null, applicationType, false);

        bool closed = await new RestartManagerService().TryGracefullyCloseAsync([info], TimeSpan.FromMilliseconds(200), forceKillFallback: true);

        Assert.False(closed);
        Assert.False(running.Process.HasExited);
    }

    [Fact]
    public async Task ForceKillEndsOnlyTheLockingProcessAndNotItsChildren()
    {
        using var parent = await RunningProcess.StartAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 60 127.0.0.1 >nul");
        using var child = await parent.WaitForChildAsync("PING");
        var info = new LockingProcessInfo(parent.Process.Id, "parent", null, "RmConsole", false);

        Assert.True(await new RestartManagerService().TryGracefullyCloseAsync([info], TimeSpan.FromMilliseconds(200), forceKillFallback: true));

        Assert.True(parent.Process.HasExited);
        Assert.False(child.Process.HasExited);
    }

    [Fact]
    public async Task RunningExecutableDeepInALargeTreeIsDetected()
    {
        string dir = Path.Combine(TempRoot, "big");
        WriteFiles(dir, [.. Enumerable.Range(0, 300).Select(i => ($"lib{i}.dll", "x"))]);
        string deep = Path.Combine(dir, "a", "b", "c", "deep.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(deep)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), deep);
        using var running = await RunningProcess.StartAsync(deep);

        var locks = new RestartManagerService().FindLockingProcessesInDirectory(dir);

        Assert.Contains(locks, l => l.ProcessId == running.Process.Id);
    }

    [Fact]
    public async Task ProcessStartedThroughAJunctionIsFoundByItsImagePath()
    {
        string dir = Path.Combine(TempRoot, "real");
        Directory.CreateDirectory(dir);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(dir, "tool.exe"));
        string junction = Path.Combine(TempRoot, "current");
        ReparsePointManager.CreateOrSwapJunction(junction, dir);
        using var running = await RunningProcess.StartAsync(Path.Combine(junction, "tool.exe"));

        Assert.Equal(running.Process.Id, Assert.Single(RestartManagerService.FindProcessesStartedFrom(dir)).ProcessId);
    }

    private sealed class RunningProcess(Process process) : IDisposable
    {
        public Process Process { get; } = process;

        public static async Task<RunningProcess> StartAsync(string exe, string arguments = "/k")
        {
            // With redirected stdin "/k" waits for input forever and starts no child process.
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            })!;
            await Task.Delay(300);
            Assert.False(process.HasExited);
            return new RunningProcess(process);
        }

        public async Task<RunningProcess> WaitForChildAsync(string name)
        {
            for (int i = 0; i < 50; i++)
            {
                foreach (var candidate in Process.GetProcessesByName(name))
                {
                    if (candidate.StartTime >= Process.StartTime && GetParentId(candidate.Id) == Process.Id)
                    {
                        return new RunningProcess(candidate);
                    }

                    candidate.Dispose();
                }

                await Task.Delay(100);
            }

            throw new TimeoutException($"'{name}' was not started.");
        }

        private static int GetParentId(int processId)
        {
            using var query = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"(Get-CimInstance Win32_Process -Filter 'ProcessId={processId}').ParentProcessId\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            })!;
            return int.TryParse(query.StandardOutput.ReadToEnd().Trim(), out int id) ? id : 0;
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit();
            }

            Process.Dispose();
        }
    }
}
