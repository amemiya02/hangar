using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class RuntimeLongPathCliTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-long-{Guid.NewGuid():N}");

    /// <summary>hangar.exe has no longPathAware manifest, unlike the test host, so raw Win32 calls see the MAX_PATH limit.</summary>
    [Fact]
    public async Task CliUninstallsAnAppWhosePathsExceedMaxPath()
    {
        var paths = new HangarPaths(_tempRoot);
        string archive = Path.Combine(_tempRoot, "demo.exe");
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(archive, "MZ");
        await using (var db = new HangarDatabase(paths.DatabasePath))
        {
            await db.InitializeAsync();
            var repo = new HangarRepository(db);
            using var audit = new AuditLogger(paths, repo);
            var runtime = new PortableRuntimeService(
                paths, repo, audit, new ArchiveExtractor(), new ShimManager(paths, repo), new ShellLinkService(paths), new RestartManagerService());
            await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
            {
                AppId = "demo",
                DisplayName = "demo",
                Version = "1.0",
                ArchiveFilePath = archive
            });
        }

        string leaf = paths.GetAppVersionDir("demo", "1.0");
        while (leaf.Length < 340)
        {
            leaf = Path.Combine(leaf, "node_modules_segment_for_length");
        }

        Directory.CreateDirectory(leaf);
        await File.WriteAllTextAsync(Path.Combine(leaf, "index.js"), "x");

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(AppContext.BaseDirectory, "hangar.exe"),
            ArgumentList = { "uninstall", "demo", "--root", _tempRoot, "--lang", "en-US" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, await stdout + stderr);
        Assert.False(Directory.Exists(paths.GetAppRoot("demo")));
    }

    public void Dispose()
    {
        try
        {
            ReparsePointManager.SafeDeleteDirectory(_tempRoot);
        }
        catch
        {
            // Best effort
        }
    }
}
