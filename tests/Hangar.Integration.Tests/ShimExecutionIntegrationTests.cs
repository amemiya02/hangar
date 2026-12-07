using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class ShimExecutionIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-shim-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task NativeCpp23CliShimForwardsArgsWorkingDirectoryStdoutAndExactExitCode()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var shimManager = new ShimManager(paths, repo);

        string pkgId = PackageKey.Create(PackageProviderKind.Portable, "cmdprobe", "direct");
        await repo.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = pkgId,
            Provider = PackageProviderKind.Portable,
            PackageId = "cmdprobe",
            DisplayName = "Cmd Probe",
            Source = "direct",
            CurrentVersion = "1.0.0"
        });

        // Copy system cmd.exe into an isolated portable current directory so relative shim path works end-to-end.
        string versionDir = paths.GetAppVersionDir("cmdprobe", "1.0.0");
        Directory.CreateDirectory(versionDir);
        string localCmd = Path.Combine(versionDir, "probe-cmd.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), localCmd, overwrite: true);
        ReparsePointManager.CreateOrSwapJunction(paths.GetAppCurrentJunction("cmdprobe"), versionDir);

        var reg = await shimManager.CreateOrUpdateShimAsync(
            pkgId,
            "cmdprobe",
            new ShimDefinition("probe", "probe-cmd.exe", "/c", ShimSubsystem.Cli));

        Assert.True(File.Exists(reg.ShimExePath));
        Assert.True(File.Exists(reg.ShimManifestPath));

        // Verify lean native PE size (< 30 KB) and CUI subsystem (3).
        byte[] pe = await File.ReadAllBytesAsync(reg.ShimExePath);
        Assert.InRange(pe.Length, 4096, 30 * 1024);
        int peOffset = BitConverter.ToInt32(pe, 0x3C);
        ushort subsystem = BitConverter.ToUInt16(pe, peOffset + 24 + 68);
        Assert.Equal(3, subsystem); // IMAGE_SUBSYSTEM_WINDOWS_CUI

        string expectedWorkDir = Path.Combine(_tempRoot, "caller-cwd");
        Directory.CreateDirectory(expectedWorkDir);

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = reg.ShimExePath,
                Arguments = "echo HANGAR_OK & cd & exit 42",
                WorkingDirectory = expectedWorkDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.Equal(42, proc.ExitCode);
        Assert.Contains("HANGAR_OK", stdout, StringComparison.Ordinal);
        Assert.Contains(expectedWorkDir, stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public async Task NativeCpp23GuiShimUsesWindowsGuiSubsystem()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var shimManager = new ShimManager(paths, repo);

        string pkgId = PackageKey.Create(PackageProviderKind.Portable, "guiapp", "direct");
        await repo.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = pkgId,
            Provider = PackageProviderKind.Portable,
            PackageId = "guiapp",
            DisplayName = "GUI App",
            Source = "direct",
            CurrentVersion = "1.0.0"
        });

        var reg = await shimManager.CreateOrUpdateShimAsync(
            pkgId,
            "guiapp",
            new ShimDefinition("guiapp", "guiapp.exe", null, ShimSubsystem.Gui));

        byte[] pe = await File.ReadAllBytesAsync(reg.ShimExePath);
        Assert.InRange(pe.Length, 4096, 30 * 1024);
        int peOffset = BitConverter.ToInt32(pe, 0x3C);
        ushort subsystem = BitConverter.ToUInt16(pe, peOffset + 24 + 68);
        Assert.Equal(2, subsystem); // IMAGE_SUBSYSTEM_WINDOWS_GUI
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                ReparsePointManager.SafeDeleteDirectory(_tempRoot);
            }
        }
        catch
        {
            // Best effort
        }
    }
}
