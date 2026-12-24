using System.IO.Compression;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

/// <summary>Real runtime services on a throw-away root, with adopted apps living in a sibling "Tools" folder.</summary>
#pragma warning disable CA1001 // xUnit disposes the fields through IAsyncLifetime.DisposeAsync
public abstract class RuntimeTestBase : IAsyncLifetime
#pragma warning restore CA1001
{
    protected string TempRoot { get; } = Path.Combine(Path.GetTempPath(), $"hangar-runtime-{Guid.NewGuid():N}");
    protected string ToolsDir => Path.Combine(TempRoot, "Tools");
    protected HangarPaths Paths { get; private set; } = null!;
    protected HangarRepository Repo { get; private set; } = null!;
    protected PortableAdoptionService Adoption { get; private set; } = null!;
    protected PortableRuntimeService Runtime { get; private set; } = null!;

    private HangarDatabase _db = null!;
    private AuditLogger _audit = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(ToolsDir);
        Paths = new HangarPaths(Path.Combine(TempRoot, "root"));
        _db = new HangarDatabase(Paths.DatabasePath);
        await _db.InitializeAsync();
        Repo = new HangarRepository(_db);
        _audit = new AuditLogger(Paths, Repo);
        Adoption = new PortableAdoptionService(Paths, Repo, new ShimManager(Paths, Repo), _audit);
        Runtime = CreateRuntime();
    }

    public async Task DisposeAsync()
    {
        _audit.Dispose();
        await _db.DisposeAsync();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(TempRoot);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    protected PortableRuntimeService CreateRuntime(string? shimTemplates = null) => new(
        Paths,
        Repo,
        _audit,
        new ArchiveExtractor(),
        new ShimManager(Paths, Repo, shimTemplates),
        new ShellLinkService(Paths),
        new RestartManagerService());

    protected string CreateZip(string name, params (string Path, string Content)[] files)
    {
        string zipPath = Path.Combine(TempRoot, name);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (path, content) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        return zipPath;
    }

    /// <summary>Zip with a runnable copy of cmd.exe as sleeper.exe and a ver.txt marker.</summary>
    protected string CreateRunnableZip(string version)
    {
        string zipPath = CreateZip($"lockapp-{version}.zip", ("ver.txt", version));
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Update);
        zip.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "sleeper.exe");
        return zipPath;
    }

    /// <summary>Creates Tools\&lt;name&gt; from the given files and adopts it as version 1.0.0.</summary>
    protected async Task<string> AdoptFolderAsync(string name, string[] persistPaths, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(ToolsDir, name);
        WriteFiles(dir, files);
        var result = await Adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest
        {
            FolderPath = dir,
            RepoUrl = $"owner/{name}",
            Version = "1.0.0",
            PersistPaths = persistPaths
        });
        Assert.True(result.Succeeded, result.Message);
        return dir;
    }

    protected static void WriteFiles(string dir, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    protected static PortableInstallPayload Payload(string appId, string version, string archive, params ShimDefinition[] shims) => new()
    {
        AppId = appId,
        DisplayName = appId,
        Version = version,
        ArchiveFilePath = archive,
        Shims = shims
    };

    protected async Task<InstalledPackageRecord> GetPackageAsync(string appId) =>
        Assert.Single(await Repo.GetInstalledPackagesAsync(PackageProviderKind.Portable), p => p.PackageId == appId);

    protected sealed class SyncProgress(Action<OperationProgress> onReport) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => onReport(value);
    }
}

public sealed class RuntimeUninstallTests : RuntimeTestBase
{
    [Fact]
    public async Task AdoptedFolderWithItsOwnCurrentSubfolderIsOnlyUntracked()
    {
        string dir = await AdoptFolderAsync("pdf-x", [], ("pdf-x.exe", "v1"), ("notes.txt", "mine"), (@"current\pdf-x.exe", "v1"));

        var result = await Runtime.UninstallAsync("pdf-x");

        Assert.True(result.Succeeded);
        Assert.True(File.Exists(Path.Combine(dir, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "current", "pdf-x.exe")));
        Assert.Empty(await Repo.GetInstalledPackagesAsync(PackageProviderKind.Portable));
    }

    [Fact]
    public async Task UntrackedFolderInCustomAppsDirectoryIsReportedAsNotInstalled()
    {
        Paths.SetCustomAppsDirectory(ToolsDir);
        WriteFiles(Path.Combine(ToolsDir, "foo"), ("x.txt", "mine"));

        var result = await Runtime.UninstallAsync("foo");

        Assert.False(result.Succeeded);
        Assert.True(File.Exists(Path.Combine(ToolsDir, "foo", "x.txt")));
    }

    [Fact]
    public async Task UninstallingAnAdoptedAppTwiceNeverDeletesTheFolder()
    {
        Paths.SetCustomAppsDirectory(ToolsDir);
        string dir = await AdoptFolderAsync("pdf-x", [], ("pdf-x.exe", "v1"));

        Assert.True((await Runtime.UninstallAsync("pdf-x")).Succeeded);
        Assert.False((await Runtime.UninstallAsync("pdf-x")).Succeeded);

        Assert.True(File.Exists(Path.Combine(dir, "pdf-x.exe")));
    }

    [Fact]
    public async Task PurgePersistStillCleansUpAfterAnEarlierUninstall()
    {
        WriteFiles(Paths.GetAppPersistDir("foo"), ("settings.ini", "x"));

        var result = await Runtime.UninstallAsync("foo", purgePersistData: true);

        Assert.True(result.Succeeded);
        Assert.False(Directory.Exists(Paths.GetAppPersistDir("foo")));
        Assert.False((await Runtime.UninstallAsync("foo", purgePersistData: true)).Succeeded);
    }

    [Fact]
    public async Task ManagedUninstallLeavesFilesHangarDidNotCreate()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", CreateZip("a.zip", ("demo.exe", "v1"))));
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "2.0", CreateZip("b.zip", ("demo.exe", "v2"))));
        string root = Paths.GetAppRoot("demo");
        WriteFiles(root, ("my-notes.txt", "mine"), (@"my-folder\a.txt", "mine"));

        var result = await Runtime.UninstallAsync("demo");

        Assert.True(result.Succeeded);
        Assert.Equal(
            ["my-folder", "my-notes.txt"],
            Directory.EnumerateFileSystemEntries(root).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
        Assert.Contains(root, result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshInstallRefusesAnUntrackedFolderInTheCustomAppsDirectory()
    {
        Paths.SetCustomAppsDirectory(ToolsDir);
        string dir = Path.Combine(ToolsDir, "demo");
        WriteFiles(dir, ("mine.txt", "mine"));
        string zip = CreateZip("a.zip", ("demo.exe", "v1"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", zip));

        Assert.False(result.Succeeded);
        Assert.Contains("hangar adopt", result.Message, StringComparison.Ordinal);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(dir).Select(p => Path.GetFileName(p)));
        Assert.Empty(await Repo.GetInstalledPackagesAsync(PackageProviderKind.Portable));
    }

    [Fact]
    public async Task TrackedAppInTheCustomAppsDirectoryCanStillBeUpgraded()
    {
        Paths.SetCustomAppsDirectory(ToolsDir);
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", CreateZip("a.zip", ("demo.exe", "v1"))));
        WriteFiles(Path.Combine(ToolsDir, "demo"), ("mine.txt", "mine"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "2.0", CreateZip("b.zip", ("demo.exe", "v2"))));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(ToolsDir, "demo", "current", "demo.exe")));
    }

    [Fact]
    public async Task UninstallWithAnOpenFileChangesNothing()
    {
        string zip = CreateZip("a.zip", ("demo.exe", "v1"), ("aaa.txt", "a"), ("state.json", "{}"));
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", zip, new ShimDefinition("demo", "demo.exe")));
        string current = Paths.GetAppCurrentJunction("demo");

        using (File.Open(Path.Combine(current, "state.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await Runtime.UninstallAsync("demo");

            Assert.False(result.Succeeded);
            Assert.True(File.Exists(Path.Combine(current, "demo.exe")));
            Assert.True(File.Exists(Path.Combine(current, "aaa.txt")));
            Assert.True(File.Exists(Paths.GetShimExePath("demo")));
            await GetPackageAsync("demo");
        }

        Assert.True((await Runtime.UninstallAsync("demo")).Succeeded);
        Assert.False(Directory.Exists(Paths.GetAppRoot("demo")));
    }
}

public sealed class RuntimeInPlaceUpgradeTests : RuntimeTestBase
{
    [Fact]
    public async Task UndeclaredUserFilesSurviveAnInPlaceUpgrade()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"), ("settings.ini", "mine"), (@"data\user.db", "db"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));

        Assert.True(result.Succeeded);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(dir, "app.exe")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "settings.ini")));
        Assert.Equal("db", File.ReadAllText(Path.Combine(dir, "data", "user.db")));
        Assert.Contains("2 file(s)", result.Message, StringComparison.Ordinal);
        Assert.Equal(["app"], Directory.EnumerateDirectories(ToolsDir).Select(p => Path.GetFileName(p)));
    }

    [Fact]
    public async Task PreviousFolderIsKeptAndReportedWhenSomethingWasNotCarriedOver()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"), ("config.ini", "edited"), (@"plugins\mine.dll", "plugin"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(
            Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"), ("config.ini", "shipped"))));

        Assert.True(result.Succeeded);
        Assert.Equal("shipped", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.False(File.Exists(Path.Combine(dir, "plugins", "mine.dll")));
        string kept = Assert.Single(Directory.EnumerateDirectories(ToolsDir), d => d != dir);
        Assert.Contains(".__hangar_", kept, StringComparison.Ordinal);
        Assert.False(kept.EndsWith(".__hangar_prev", StringComparison.Ordinal));
        Assert.Contains(kept, result.Message, StringComparison.Ordinal);
        Assert.Equal("edited", File.ReadAllText(Path.Combine(kept, "config.ini")));
        Assert.Equal("plugin", File.ReadAllText(Path.Combine(kept, "plugins", "mine.dll")));

        // The next upgrade neither deletes the kept folder nor offers it for adoption.
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "3.0.0", CreateZip("v3.zip", ("app.exe", "v3"), ("config.ini", "shipped"))));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(kept, "config.ini")));
        Assert.Equal(dir, Assert.Single(Adoption.ScanDirectory(ToolsDir, [])).FolderPath);
    }

    [Fact]
    public async Task PersistPathsDeclaredAtAdoptionWinOverShippedFilesOnEveryUpgrade()
    {
        string dir = await AdoptFolderAsync("app", ["config", "app.ini"], ("app.exe", "v1"), ("app.ini", "mine"), (@"config\user.json", "mine"));
        string id = (await GetPackageAsync("app")).Id;
        Assert.Equal(["app.ini", "config"], (await Repo.GetPersistMappingsAsync(id)).Select(m => m.RelativePath));

        foreach (string version in new[] { "2.0.0", "3.0.0" })
        {
            string zip = CreateZip($"{version}.zip", ("app.exe", version), ("app.ini", "shipped"), ("config/user.json", "shipped"));
            Assert.True((await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", version, zip))).Succeeded);

            Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "app.ini")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "config", "user.json")));
            Assert.Equal(["app.ini", "config"], (await Repo.GetPersistMappingsAsync(id)).Select(m => m.RelativePath));
        }

        Assert.Equal(["app"], Directory.EnumerateDirectories(ToolsDir).Select(p => Path.GetFileName(p)));
    }

    [Fact]
    public async Task AdoptionRejectsPersistPathsOutsideTheFolder()
    {
        string dir = Path.Combine(ToolsDir, "app");
        WriteFiles(dir, ("app.exe", "v1"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest
        {
            FolderPath = dir,
            PersistPaths = [@"..\other"]
        }));
        Assert.Empty(await Repo.GetInstalledPackagesAsync(PackageProviderKind.Portable));
    }

    [Fact]
    public async Task JunctionsInTheAdoptedFolderAreRecreated()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"));
        string outside = Path.Combine(TempRoot, "outside");
        WriteFiles(outside, ("profile.json", "mine"));
        ReparsePointManager.CreateOrSwapJunction(Path.Combine(dir, "profile"), outside);

        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));

        Assert.Equal(outside, ReparsePointManager.GetJunctionTarget(Path.Combine(dir, "profile")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "profile.json")));
        Assert.Equal(["app"], Directory.EnumerateDirectories(ToolsDir).Select(p => Path.GetFileName(p)));
    }

    [Fact]
    public async Task AdoptedFolderWithItsOwnCurrentSubfolderIsUpgradedInPlace()
    {
        string dir = await AdoptFolderAsync("app", [], (@"current\app.exe", "v1"));

        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));

        Assert.Equal("v2", File.ReadAllText(Path.Combine(dir, "app.exe")));
        Assert.Equal(dir, (await GetPackageAsync("app")).InstallDir);
        Assert.False(Directory.Exists(Paths.GetAppRoot("app")));
    }

    [Fact]
    public async Task InterruptedSwapIsRestoredBeforeTheNextUpgrade()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"), ("user.json", "mine"));
        Directory.Move(dir, dir + ".__hangar_prev");

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));

        Assert.True(result.Succeeded);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(dir, "app.exe")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "user.json")));
        Assert.Equal(dir, (await GetPackageAsync("app")).InstallDir);
        Assert.False(Directory.Exists(dir + ".__hangar_prev"));
        Assert.Contains(await Repo.GetRecentAuditLogsAsync(), l => l.Operation == "recovered");
    }

    [Fact]
    public async Task UntrackingAfterAnInterruptedSwapRestoresTheUsersFolder()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"));
        Directory.Move(dir, dir + ".__hangar_prev");

        Assert.True((await Runtime.UninstallAsync("app")).Succeeded);

        Assert.True(File.Exists(Path.Combine(dir, "app.exe")));
    }

    [Fact]
    public async Task LeftoverBackupNextToARecreatedFolderIsNeverDeleted()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"), ("user.json", "mine"));
        Directory.Move(dir, dir + ".__hangar_prev");
        WriteFiles(dir, ("app.exe", "v1"));

        var result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));

        Assert.True(result.Succeeded);
        string kept = Assert.Single(Directory.EnumerateDirectories(ToolsDir), d => d != dir);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(kept, "user.json")));
        Assert.Contains(kept, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RollbackOfAnAdoptedAppIsRefused()
    {
        Paths.SetCustomAppsDirectory(ToolsDir);
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "v1"));
        string id = (await GetPackageAsync("app")).Id;

        // Active version (UI "Activate" on the only row).
        Assert.False((await Runtime.RollbackAsync("app", "1.0.0")).Succeeded);
        Assert.False(Path.Exists(Path.Combine(dir, "current")));

        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "v2"))));
        var superseded = Assert.Single(await Repo.GetVersionHistoryAsync(id), v => v.Version == "1.0.0");
        Assert.False(superseded.Retained);

        // Databases written by 0.1.2 still say the superseded version is retained.
        await Repo.RecordVersionAsync(superseded with { Retained = true }, markAsActive: false);
        Assert.False((await Runtime.RollbackAsync("app", "1.0.0")).Succeeded);
        Assert.False(Path.Exists(Path.Combine(dir, "current")));
        Assert.Equal("2.0.0", (await GetPackageAsync("app")).CurrentVersion);

        Assert.True((await Runtime.UninstallAsync("app")).Succeeded);
        Assert.True(File.Exists(Path.Combine(dir, "app.exe")));
    }

    [Fact]
    public async Task CancellingAnInPlaceUpgradeAtTheSwapKeepsDiskAndDatabaseInAgreement()
    {
        string dir = await AdoptFolderAsync("app", [], ("app.exe", "1.0.0"));
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Stage == "swap") { cts.Cancel(); } });

        await Record.ExceptionAsync(() => Runtime.InstallOrUpgradeFromArchiveAsync(
            Payload("app", "2.0.0", CreateZip("v2.zip", ("app.exe", "2.0.0"))), progress, cts.Token));

        Assert.Equal((await GetPackageAsync("app")).CurrentVersion, File.ReadAllText(Path.Combine(dir, "app.exe")));
        Assert.Equal(["app"], Directory.EnumerateDirectories(ToolsDir).Select(p => Path.GetFileName(p)));
    }
}

public sealed class RuntimeManagedInstallTests : RuntimeTestBase
{
    [Fact]
    public async Task AutoInferredShimPointsAtTheInstalledExecutable()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("jq", "1.7", CreateZip("jq.zip", ("bin/jq.exe", "v1"), ("README.md", "x"))));

        var shim = Assert.Single(await Repo.GetShimsAsync());
        Assert.Equal(@"bin\jq.exe", shim.TargetRelativePath);
        Assert.True(File.Exists(ResolveShimTarget("jq")));
    }

    [Fact]
    public async Task UpgradeHealsAStoredShimThatPointsAtTheStagingFolder()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("jq", "1.7", CreateZip("v1.zip", ("jq.exe", "v1"))));

        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload(
            "jq", "1.8", CreateZip("v2.zip", ("jq.exe", "v2")), new ShimDefinition("jq", @"..\1.7.staging\jq.exe", "--color")));

        var shim = Assert.Single(await Repo.GetShimsAsync());
        Assert.Equal("jq.exe", shim.TargetRelativePath);
        Assert.Equal("--color", shim.DefaultArgs);
        Assert.Equal("v2", File.ReadAllText(ResolveShimTarget("jq")));
    }

    [Fact]
    public async Task FailedReinstallKeepsTheLiveVersionIntact()
    {
        string zip = CreateZip("a.zip", ("demo.exe", "original"), ("notes.json", "{}"), ("version.txt", "original"));
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", zip));
        string current = Paths.GetAppCurrentJunction("demo");
        string again = CreateZip("b.zip", ("demo.exe", "new"), ("notes.json", "{}"), ("version.txt", "new"));

        using (File.Open(Path.Combine(current, "notes.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            PackageOperationResult? result = null;
            var error = await Record.ExceptionAsync(async () => result = await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", again)));

            Assert.True(error is not null || result is { Succeeded: false });
            Assert.Equal("original", File.ReadAllText(Path.Combine(current, "demo.exe")));
            Assert.Equal("original", File.ReadAllText(Path.Combine(current, "version.txt")));
        }

        Assert.True((await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", again))).Succeeded);
        Assert.Equal("new", File.ReadAllText(Path.Combine(current, "version.txt")));
        Assert.Equal(["1.0", "current"], Directory.EnumerateDirectories(Paths.GetAppRoot("demo")).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReinstallInterruptedBetweenTheRenamesIsRestoredOnTheNextRun()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", CreateZip("a.zip", ("demo.exe", "original"))));
        string versionDir = Paths.GetAppVersionDir("demo", "1.0");
        Directory.Move(versionDir, versionDir + ".replaced");
        string corrupt = Path.Combine(TempRoot, "corrupt.zip");
        File.WriteAllText(corrupt, "not a zip");

        await Assert.ThrowsAnyAsync<Exception>(() => Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", corrupt)));

        Assert.Equal("original", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("demo"), "demo.exe")));
        Assert.False(Directory.Exists(versionDir + ".replaced"));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("2.0")]
    public async Task CancellingAtTheSwapKeepsJunctionAndDatabaseInAgreement(string newVersion)
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", CreateZip("a.zip", ("demo.exe", "original"))));
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Stage == "swap") { cts.Cancel(); } });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runtime.InstallOrUpgradeFromArchiveAsync(
            Payload("demo", newVersion, CreateZip("b.zip", ("demo.exe", "new"))), progress, cts.Token));

        Assert.Equal("1.0", (await GetPackageAsync("demo")).CurrentVersion);
        Assert.Equal("original", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("demo"), "demo.exe")));
        Assert.Equal(["1.0", "current"], Directory.EnumerateDirectories(Paths.GetAppRoot("demo")).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RollbackRepairsAManagedAppWhoseCurrentJunctionIsMissing()
    {
        await Runtime.InstallOrUpgradeFromArchiveAsync(Payload("demo", "1.0", CreateZip("a.zip", ("demo.exe", "v1"))));
        ReparsePointManager.RemoveReparsePointOnly(Paths.GetAppCurrentJunction("demo"));

        Assert.True((await Runtime.RollbackAsync("demo", "1.0")).Succeeded);

        Assert.Equal("v1", File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("demo"), "demo.exe")));
    }

    private string ResolveShimTarget(string name)
    {
        string line = File.ReadLines(Paths.GetShimManifestPath(name)).First(l => l.StartsWith("path = ", StringComparison.Ordinal));
        return Path.GetFullPath(Path.Combine(Paths.ShimsDirectory, line["path = ".Length..]));
    }
}
