using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

/// <summary>Runtime behaviour while the app is running. Every process is a copy of cmd.exe started by the test itself.</summary>
public sealed class RuntimeLockTests : RuntimeTestBase
{
    [Fact]
    public async Task UninstallOfARunningAppChangesNothingUntilItIsClosed()
    {
        var shim = new ShimDefinition("sleeper", "sleeper.exe");
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0"), shim));
        string current = Paths.GetAppCurrentJunction("lockapp");

        using (var running = await RunningProcess.StartAsync(Path.Combine(current, "sleeper.exe")))
        {
            var result = await Runtime.UninstallAsync("lockapp");

            Assert.False(result.Succeeded);
            Assert.NotEmpty(result.LockingProcesses!);
            Assert.False(running.Process.HasExited);
            Assert.True(File.Exists(Paths.GetShimExePath("sleeper")));
            Assert.True(File.Exists(Path.Combine(current, "sleeper.exe")));
            Assert.True(File.Exists(Path.Combine(current, "ver.txt")));
        }

        Assert.True((await Runtime.UninstallAsync("lockapp")).Succeeded);
        Assert.False(Directory.Exists(Paths.GetAppRoot("lockapp")));
        Assert.False(File.Exists(Paths.GetShimExePath("sleeper")));
    }

    [Fact]
    public async Task UntrackingARunningAdoptedAppIsNotBlocked()
    {
        string dir = Path.Combine(ToolsDir, "app");
        Directory.CreateDirectory(dir);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(dir, "app.exe"));
        await Adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest { FolderPath = dir, Version = "1.0" });
        using var running = await RunningProcess.StartAsync(Path.Combine(dir, "app.exe"));

        Assert.True((await Runtime.UninstallAsync("app")).Succeeded);

        Assert.True(File.Exists(Path.Combine(dir, "app.exe")));
    }

    [Fact]
    public async Task AutoInferredShimLaunchesTheApp()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0")));

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Paths.GetShimExePath("sleeper"),
            Arguments = "/c exit 7",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await process.WaitForExitAsync();

        Assert.Equal(7, process.ExitCode);
    }

    [Fact]
    public async Task UpgradeOfAnAppStartedThroughItsShimIsDeferred()
    {
        var shim = new ShimDefinition("sleeper", "sleeper.exe");
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0"), shim));
        using var running = await RunningProcess.StartAsync(Paths.GetShimExePath("sleeper"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "2.0", CreateRunnableZip("2.0"), shim));

        Assert.True(result.Succeeded);
        Assert.True(result.DeferredSwap);
        Assert.Equal("1.0", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("lockapp"), "ver.txt")));
        Assert.Empty(Directory.EnumerateFiles(Paths.ShimsDirectory, "*.tmp"));
    }

    [Fact]
    public async Task RunningShimIsReplacedByANewerLauncherBinary()
    {
        var shim = new ShimDefinition("sleeper", "sleeper.exe");
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0"), shim));
        string shimExe = Paths.GetShimExePath("sleeper");
        string templates = Path.Combine(TempRoot, "templates");
        Directory.CreateDirectory(templates);
        byte[] newer = [.. File.ReadAllBytes(shimExe), 0];
        File.WriteAllBytes(Path.Combine(templates, "hangar-shim-cli.exe"), newer);
        var runtime = CreateRuntime(templates);

        using (await RunningProcess.StartAsync(shimExe))
        {
            Assert.True((await runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "2.0", CreateRunnableZip("2.0"), shim))).DeferredSwap);
            Assert.Equal(newer, File.ReadAllBytes(shimExe));
        }

        await runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "2.0", Path.Combine(TempRoot, "lockapp-2.0.zip"), shim));
        Assert.Equal(["sleeper.exe", "sleeper.shim"], Directory.EnumerateFiles(Paths.ShimsDirectory).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ForceCloseSwapsOnceTheAppIsClosed()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0")));
        using var running = await RunningProcess.StartAsync(Path.Combine(Paths.GetAppCurrentJunction("lockapp"), "sleeper.exe"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(
            Payload("lockapp", "2.0", CreateRunnableZip("2.0")) with { ForceCloseLockingProcesses = true });

        Assert.True(result.Succeeded);
        Assert.False(result.DeferredSwap);
        Assert.True(running.Process.HasExited);
        Assert.Equal("2.0", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("lockapp"), "ver.txt")));
    }

    [Fact]
    public async Task ForceCloseStillDefersWhenAnotherProcessOfTheAppRemains()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("lockapp", "1.0", CreateRunnableZip("1.0")));
        string exe = Path.Combine(Paths.GetAppCurrentJunction("lockapp"), "sleeper.exe");
        using var first = await RunningProcess.StartAsync(exe);
        RunningProcess? second = null;
        try
        {
            // "locks" is reported after the locking processes were listed and before they are closed.
            var progress = new SyncProgress(p =>
            {
                if (p.Stage == "locks")
                {
                    second ??= RunningProcess.StartAsync(exe).GetAwaiter().GetResult();
                }
            });

            var result = await Runtime.InstallOrUpgradeFromArchiveAsync(
                Payload("lockapp", "2.0", CreateRunnableZip("2.0")) with { ForceCloseLockingProcesses = true }, progress);

            Assert.True(result.DeferredSwap);
            Assert.False(second!.Process.HasExited);
            Assert.Equal("1.0", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("lockapp"), "ver.txt")));
        }
        finally
        {
            second?.Dispose();
        }
    }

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
