using System.Collections.Concurrent;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class StateRehydrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-state-test-{Guid.NewGuid():N}");
    private readonly string _stubPath;
    private readonly HangarPaths _paths;
    private readonly HangarDatabase _db;
    private readonly HangarRepository _repo;
    private readonly AuditLogger _audit;

    public StateRehydrationTests()
    {
        _paths = new HangarPaths(Path.Combine(_root, "hangar"));
        _db = new HangarDatabase(_paths.DatabasePath);
        _repo = new HangarRepository(_db);
        _audit = new AuditLogger(_paths, _repo);
        _stubPath = Path.Combine(_root, "winget-stub.cmd");
    }

    [Fact]
    public async Task DscStepWithLargeOutputCompletes()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "big.txt"), string.Concat(Enumerable.Repeat(new string('x', 1022) + "\r\n", 1024)));
        await WriteStubAsync("""@type "%~dp0big.txt" """);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var summary = await Engine().ApplyAsync(await ManifestWithDscAsync(Path.Combine(_root, "base.yaml")), maxRetries: 0, cancellationToken: timeout.Token);

        Assert.True(summary.AllSucceeded);
    }

    [Fact]
    public async Task DscFailureReportsWhatWinGetPrintedToStandardOutput()
    {
        await WriteStubAsync("@echo Unit WindowsFeature failed to apply\r\n@exit /b 7");

        var summary = await Engine().ApplyAsync(await ManifestWithDscAsync(Path.Combine(_root, "base.yaml")), maxRetries: 0);

        string message = Assert.Single(summary.Results).Message;
        Assert.Contains("exit 7", message, StringComparison.Ordinal);
        Assert.Contains("Unit WindowsFeature failed to apply", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingADscStepStopsTheWholeProcessTree()
    {
        // Heartbeat loop, bounded so that nothing outlives a failing run for long.
        await WriteStubAsync("""
            @for /L %%i in (1,1,12) do @(echo beat>>"%~dp0beat.txt" & ping -n 2 127.0.0.1 >nul)
            """);
        string beat = Path.Combine(_root, "beat.txt");
        using var cts = new CancellationTokenSource();
        var apply = Engine().ApplyAsync(await ManifestWithDscAsync(Path.Combine(_root, "base.yaml")), maxRetries: 0, cancellationToken: cts.Token);
        while (!File.Exists(beat))
        {
            Assert.False(apply.IsCompleted);
            await Task.Delay(50);
        }

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);

        await Task.Delay(500);
        long size = new FileInfo(beat).Length;
        await Task.Delay(3000);
        Assert.Equal(size, new FileInfo(beat).Length);
    }

    [Fact]
    public async Task RelativeDscPathResolvesAgainstTheManifestDirectoryThenTheWorkingDirectory()
    {
        await WriteStubAsync("""@echo %* >>"%~dp0args.txt" """);
        var manifest = await ManifestWithDscAsync(@"configs\beside.dsc.yaml");
        string besideManifest = Path.Combine(_root, "configs", "beside.dsc.yaml");

        var summary = await Engine().ApplyAsync(manifest, maxRetries: 0);
        Assert.True(summary.AllSucceeded, summary.Results[0].Message);
        Assert.Contains(besideManifest, await File.ReadAllTextAsync(Path.Combine(_root, "args.txt")), StringComparison.OrdinalIgnoreCase);

        string relativeToCwd = Path.GetRelativePath(Environment.CurrentDirectory, besideManifest);
        var fromCwd = manifest with
        {
            BaseDirectory = Path.Combine(_root, "elsewhere"),
            Dsc = [new DscConfigurationEntry { Name = "cwd", ConfigurationFile = relativeToCwd }]
        };
        Assert.True((await Engine().ApplyAsync(fromCwd, maxRetries: 0)).AllSucceeded);
    }

    [Fact]
    public async Task ProviderTimeoutIsAFailedItemNotACancelledApply()
    {
        var winget = new FakeProvider(PackageProviderKind.WinGet, _repo, timeoutFor: "Slow.App");
        var manifest = new HangarManifest
        {
            WinGet = [new WinGetManifestPackage { Id = "Slow.App" }, new WinGetManifestPackage { Id = "Good.App" }]
        };

        var summary = await Engine(winget).ApplyAsync(manifest, maxRetries: 1);

        Assert.True(summary.Results.Single(r => r.Action.PackageId == "Good.App").Succeeded);
        var slow = summary.Results.Single(r => r.Action.PackageId == "Slow.App");
        Assert.False(slow.Succeeded);
        Assert.Equal(2, slow.Attempts);
        Assert.Contains("timed out", slow.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PruningKeepsTheFilesOfDeclaredScoopAppsAndLocalOnlyApps()
    {
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Scoop, "jq", "main"));
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "scoop-jq", "main"));
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "my-tool", "local"));
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Scoop, "unwanted", "main"));
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "scoop-unwanted", "main"));
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.WinGet, @"ARP\Machine\X64\Driver", "winget"));
        var providers = Enum.GetValues<PackageProviderKind>().Select(k => new FakeProvider(k, _repo)).ToArray();
        var manifest = new HangarManifest
        {
            Settings = new HangarManifestSettings { PruneUnmanagedPackages = true },
            Scoop = [new ScoopManifestPackage { Name = "jq" }]
        };

        var summary = await Engine(providers).ApplyAsync(manifest, maxRetries: 0);

        Assert.True(summary.AllSucceeded);
        Assert.Equal(["Scoop:unwanted"], providers.SelectMany(p => p.Uninstalled));
    }

    [Fact]
    public async Task ApplyReportsIgnoredManifestKeys()
    {
        var progress = new RecordingProgress();

        await Engine().ApplyAsync(HangarTomlSerializer.Parse("[[Winget]]\nid = \"Git.Git\""), progress: progress);

        Assert.Contains("Winget", Assert.Single(progress.Reports).StatusMessage, StringComparison.Ordinal);
    }

    private RehydrationEngine Engine(params IPackageProvider[] providers) => new(
        new PackageOrchestrator(providers, _repo),
        new MachineStateDiffEngine(),
        _paths,
        _repo,
        _audit,
        new ShimManager(_paths, _repo),
        new ShellLinkService(_paths),
        _stubPath);

    private Task WriteStubAsync(string script) => File.WriteAllTextAsync(_stubPath, script.TrimEnd() + "\r\n");

    private async Task<HangarManifest> ManifestWithDscAsync(string configurationFile)
    {
        string configPath = Path.Combine(_root, configurationFile);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        await File.WriteAllTextAsync(configPath, "properties: {}");
        return new HangarManifest
        {
            BaseDirectory = _root,
            Dsc = [new DscConfigurationEntry { Name = "base", ConfigurationFile = configurationFile }]
        };
    }

    private static InstalledPackageRecord Package(PackageProviderKind provider, string id, string source) => new()
    {
        Id = PackageKey.Create(provider, id, source),
        Provider = provider,
        PackageId = id,
        DisplayName = id,
        Source = source,
        CurrentVersion = "1.0.0"
    };

    public void Dispose()
    {
        _audit.Dispose();
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class RecordingProgress : IProgress<RehydrationProgress>
    {
        public List<RehydrationProgress> Reports { get; } = [];
        public void Report(RehydrationProgress value) => Reports.Add(value);
    }

    private sealed class FakeProvider(PackageProviderKind kind, HangarRepository repository, string? timeoutFor = null) : IPackageProvider
    {
        public ConcurrentQueue<string> Uninstalled { get; } = [];
        public PackageProviderKind Kind => kind;
        public string Name => "Fake";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageSearchResult>>([]);
        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default) =>
            repository.GetInstalledPackagesAsync(kind, cancellationToken);
        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageUpdateInfo>>([]);

        public Task<PackageOperationResult> InstallAsync(PackageInstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            request.PackageId == timeoutFor
                ? Task.FromException<PackageOperationResult>(new TaskCanceledException("A task was canceled.", new TimeoutException()))
                : Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));

        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));

        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Uninstalled.Enqueue($"{kind}:{request.PackageId}");
            return Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));
        }
    }
}
