using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class PortableRuntimeIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-rt-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task AtomicInstallUpgradeRollbackPersistAndReparseSafeUninstall()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        var extractor = new ArchiveExtractor();
        var shimManager = new ShimManager(paths, repo);
        var shellLinks = new ShellLinkService(paths);
        var restartManager = new RestartManagerService();
        var runtime = new PortableRuntimeService(paths, repo, audit, extractor, shimManager, shellLinks, restartManager);

        string shortcutDir = Path.Combine(_tempRoot, "start-menu");
        string zipV1 = Path.Combine(_tempRoot, "demo-1.0.0-win64.zip");
        string tarGzV2 = Path.Combine(_tempRoot, "demo-2.0.0-win64.tar.gz");
        CreateSampleZip(zipV1, "demo-1.0.0-win64", "v1");
        CreateSampleTarGz(tarGzV2, "demo-2.0.0-win64", "v2");

        // 1. Install v1.0.0
        var r1 = await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = "demo-tool",
            DisplayName = "Demo Tool",
            Version = "1.0.0",
            ArchiveFilePath = zipV1,
            PersistPaths = ["config", "settings.ini"],
            Shims = [new ShimDefinition("demo", "demo.exe")],
            Shortcuts = [new ShortcutDefinition("Demo Tool", "demo.exe", "--gui")],
            ShortcutDirectoryOverride = shortcutDir
        });

        Assert.True(r1.Succeeded);
        string currentDir = paths.GetAppCurrentJunction("demo-tool");
        Assert.True(ReparsePointManager.IsReparsePoint(currentDir));
        Assert.Equal("v1", await File.ReadAllTextAsync(Path.Combine(currentDir, "version.txt")));

        // Verify Start Menu .lnk points to current\demo.exe (upgrade-proof).
        string lnkPath = Path.Combine(shortcutDir, "Demo Tool.lnk");
        Assert.True(File.Exists(lnkPath));
        var (lnkTarget, lnkArgs, _) = shellLinks.ReadShortcut(lnkPath);
        Assert.Equal(Path.Combine(currentDir, "demo.exe"), lnkTarget, ignoreCase: true);
        Assert.Equal("--gui", lnkArgs);

        // Write user data into persisted directory (junction) and persisted file (hardlink).
        await File.WriteAllTextAsync(Path.Combine(currentDir, "config", "user.json"), "{\"theme\":\"dark\"}");
        await File.WriteAllTextAsync(Path.Combine(currentDir, "settings.ini"), "mode=pro");

        // 2. Atomic upgrade to v2.0.0 (.tar.gz)
        var r2 = await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = "demo-tool",
            DisplayName = "Demo Tool",
            Version = "2.0.0",
            ArchiveFilePath = tarGzV2,
            PersistPaths = ["config", "settings.ini"],
            Shims = [new ShimDefinition("demo", "demo.exe")],
            Shortcuts = [new ShortcutDefinition("Demo Tool", "demo.exe", "--gui")],
            ShortcutDirectoryOverride = shortcutDir
        });

        Assert.True(r2.Succeeded);
        Assert.Equal("v2", await File.ReadAllTextAsync(Path.Combine(currentDir, "version.txt")));
        Assert.Equal("{\"theme\":\"dark\"}", await File.ReadAllTextAsync(Path.Combine(currentDir, "config", "user.json")));
        Assert.Equal("mode=pro", await File.ReadAllTextAsync(Path.Combine(currentDir, "settings.ini")));

        // 3. Instant rollback back to 1.0.0
        var rb = await runtime.RollbackAsync("demo-tool", "1.0.0");
        Assert.True(rb.Succeeded);
        Assert.Equal("v1", await File.ReadAllTextAsync(Path.Combine(currentDir, "version.txt")));
        Assert.Equal("{\"theme\":\"dark\"}", await File.ReadAllTextAsync(Path.Combine(currentDir, "config", "user.json")));

        // 4. Reparse-safe uninstall MUST delete apps\demo-tool\ WITHOUT touching persist\demo-tool\!
        var un = await runtime.UninstallAsync("demo-tool", purgePersistData: false);
        Assert.True(un.Succeeded);
        Assert.False(Directory.Exists(paths.GetAppRoot("demo-tool")));
        Assert.False(File.Exists(paths.GetShimExePath("demo")));
        Assert.False(File.Exists(lnkPath));

        string persistDir = paths.GetAppPersistDir("demo-tool");
        Assert.True(File.Exists(Path.Combine(persistDir, "config", "user.json")));
        Assert.Equal("{\"theme\":\"dark\"}", await File.ReadAllTextAsync(Path.Combine(persistDir, "config", "user.json")));
        Assert.Equal("mode=pro", await File.ReadAllTextAsync(Path.Combine(persistDir, "settings.ini")));
    }

    [Fact]
    public async Task RestartManagerDetectsLockingProcessAndDefersAtomicSwap()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        var runtime = new PortableRuntimeService(
            paths,
            repo,
            audit,
            new ArchiveExtractor(),
            new ShimManager(paths, repo),
            new ShellLinkService(paths),
            new RestartManagerService());

        // Package a real runnable executable (cmd.exe copied as sleeper.exe) into v1 and v2 zips.
        string cmdSource = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string zipV1 = Path.Combine(_tempRoot, "lockapp-1.0.zip");
        string zipV2 = Path.Combine(_tempRoot, "lockapp-2.0.zip");
        CreateExecutableZip(zipV1, "lockapp-1.0", cmdSource, "1.0");
        CreateExecutableZip(zipV2, "lockapp-2.0", cmdSource, "2.0");

        var r1 = await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = "lockapp",
            DisplayName = "Lock App",
            Version = "1.0",
            ArchiveFilePath = zipV1
        });
        Assert.True(r1.Succeeded);

        string activeExe = Path.Combine(paths.GetAppCurrentJunction("lockapp"), "sleeper.exe");
        using var lockProc = Process.Start(new ProcessStartInfo
        {
            FileName = activeExe,
            Arguments = "/c ping -n 30 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(lockProc);

        try
        {
            await Task.Delay(300);

            var r2 = await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
            {
                AppId = "lockapp",
                DisplayName = "Lock App",
                Version = "2.0",
                ArchiveFilePath = zipV2,
                DeferSwapIfLocked = true
            });

            Assert.True(r2.Succeeded);
            Assert.True(r2.DeferredSwap);
            Assert.NotNull(r2.LockingProcesses);
            Assert.NotEmpty(r2.LockingProcesses);
            // Current junction must remain on 1.0 until unlocked.
            Assert.Equal("1.0", await File.ReadAllTextAsync(Path.Combine(paths.GetAppCurrentJunction("lockapp"), "ver.txt")));
        }
        finally
        {
            if (!lockProc.HasExited)
            {
                lockProc.Kill(entireProcessTree: true);
                await lockProc.WaitForExitAsync();
            }
        }
    }

    private static void CreateSampleZip(string zipPath, string rootFolder, string versionMarker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        WriteZipEntry(zip, $"{rootFolder}/demo.exe", "MZ-DEMO-" + versionMarker);
        WriteZipEntry(zip, $"{rootFolder}/version.txt", versionMarker);
        WriteZipEntry(zip, $"{rootFolder}/config/default.json", "{\"default\":true}");
        WriteZipEntry(zip, $"{rootFolder}/settings.ini", "mode=default");
    }

    private static void CreateExecutableZip(string zipPath, string rootFolder, string realExePath, string versionMarker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(realExePath, $"{rootFolder}/sleeper.exe");
        WriteZipEntry(zip, $"{rootFolder}/ver.txt", versionMarker);
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void CreateSampleTarGz(string tarGzPath, string rootFolder, string versionMarker)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tarGzPath)!);
        using var fs = File.Create(tarGzPath);
        using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);

        AddTarFile(tar, $"{rootFolder}/demo.exe", "MZ-DEMO-" + versionMarker);
        AddTarFile(tar, $"{rootFolder}/version.txt", versionMarker);
        AddTarFile(tar, $"{rootFolder}/config/default.json", "{\"default\":true}");
        AddTarFile(tar, $"{rootFolder}/settings.ini", "mode=default");
    }

    private static void AddTarFile(TarWriter writer, string name, string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes)
        };
        writer.WriteEntry(entry);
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
