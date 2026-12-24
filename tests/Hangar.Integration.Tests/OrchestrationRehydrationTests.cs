using System.Collections.Concurrent;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class OrchestrationRehydrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-orch-test-{Guid.NewGuid():N}");
    private readonly HangarPaths _paths;
    private readonly HangarDatabase _db;
    private readonly HangarRepository _repo;
    private readonly AuditLogger _audit;

    public OrchestrationRehydrationTests()
    {
        _paths = new HangarPaths(Path.Combine(_root, "hangar"));
        _db = new HangarDatabase(_paths.DatabasePath);
        _repo = new HangarRepository(_db);
        _audit = new AuditLogger(_paths, _repo);
    }

    [Fact]
    public async Task PermanentFailuresAreNotRetriedAndAttemptsAreCounted()
    {
        var winget = new RecordingProvider(PackageProviderKind.WinGet)
        {
            OnInstall = r => r.PackageId switch
            {
                "Bad.Checksum" => new PackageOperationResult(false, r.PackageId, PackageProviderKind.WinGet, Message: "Checksum mismatch.", IsPermanentFailure: true),
                "Gone.Asset" => throw new DownloadException("404 for https://example.test/a.zip", isTransient: false, new HttpRequestException("404")),
                _ => new PackageOperationResult(false, r.PackageId, PackageProviderKind.WinGet, Message: "Busy.")
            }
        };
        var manifest = new HangarManifest
        {
            WinGet =
            [
                new WinGetManifestPackage { Id = "Bad.Checksum" },
                new WinGetManifestPackage { Id = "Gone.Asset" },
                new WinGetManifestPackage { Id = "Busy.App" }
            ]
        };

        var summary = await Engine(winget).ApplyAsync(manifest, maxRetries: 1);

        Assert.Equal(3, summary.FailedCount);
        Assert.Equal(1, summary.Results.Single(r => r.Action.PackageId == "Bad.Checksum").Attempts);
        Assert.Equal(1, summary.Results.Single(r => r.Action.PackageId == "Gone.Asset").Attempts);
        Assert.Equal(2, summary.Results.Single(r => r.Action.PackageId == "Busy.App").Attempts);
        Assert.Equal(4, winget.Installs.Count);
    }

    [Fact]
    public async Task InstallingAnotherVersionThanThePinnedOneIsAFailure()
    {
        var scoop = new RecordingProvider(PackageProviderKind.Scoop)
        {
            OnInstall = r => new PackageOperationResult(true, r.PackageId, PackageProviderKind.Scoop, r.PackageId == "jq" ? "1.8" : "v2.0")
        };
        var manifest = new HangarManifest
        {
            Scoop = [new ScoopManifestPackage { Name = "jq", Version = "1.7.1" }, new ScoopManifestPackage { Name = "fd", Version = "2.0" }]
        };

        var summary = await Engine(scoop).ApplyAsync(manifest, maxRetries: 2);

        Assert.True(summary.Results.Single(r => r.Action.PackageId == "fd").Succeeded);
        var jq = summary.Results.Single(r => r.Action.PackageId == "jq");
        Assert.False(jq.Succeeded);
        Assert.Equal(1, jq.Attempts);
        Assert.Contains("1.7.1", jq.Message, StringComparison.Ordinal);
        Assert.Contains("1.8", jq.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScoopVersionChangeKeepsTheChecksumAndDefenderPolicyOfTheManifest()
    {
        var scoop = new RecordingProvider(PackageProviderKind.Scoop) { Installed = [Package(PackageProviderKind.Scoop, "jq", "main")] };
        var manifest = new HangarManifest
        {
            Settings = new HangarManifestSettings { RequireChecksumVerification = true, RunDefenderScan = true },
            Scoop = [new ScoopManifestPackage { Name = "jq", Version = "2.0.0" }]
        };

        await Engine(scoop).ApplyAsync(manifest, maxRetries: 0);

        var request = Assert.Single(scoop.Upgrades);
        Assert.Equal("2.0.0", request.TargetVersion);
        Assert.True(request.RequireChecksumVerification);
        Assert.True(request.RunDefenderScan);
    }

    [Fact]
    public async Task WinGetOverrideArgumentsAreNotPassedAsAdditionalArguments()
    {
        var winget = new RecordingProvider(PackageProviderKind.WinGet);
        var manifest = new HangarManifest
        {
            WinGet =
            [
                new WinGetManifestPackage { Id = "Only.Override", OverrideArgs = @"/S /D=C:\X" },
                new WinGetManifestPackage { Id = "Both.Args", CustomArgs = "/LOG", OverrideArgs = "/Q" }
            ]
        };

        await Engine(winget).ApplyAsync(manifest, maxRetries: 0);

        var onlyOverride = winget.Installs.Single(r => r.PackageId == "Only.Override");
        Assert.Null(onlyOverride.CustomArgs);
        Assert.Equal(@"/S /D=C:\X", onlyOverride.OverrideArgs);
        var both = winget.Installs.Single(r => r.PackageId == "Both.Args");
        Assert.Equal(("/LOG", "/Q"), (both.CustomArgs, both.OverrideArgs));
    }

    [Fact]
    public async Task RemovingAShortcutFromTheManifestConverges()
    {
        var pkg = Package(PackageProviderKind.Portable, "tool", "github") with { RepoUrl = "owner/tool" };
        await _repo.UpsertInstalledPackageAsync(pkg);
        string link = Path.Combine(_root, "Tool.lnk");
        string otherLink = Path.Combine(_root, "Other.lnk");
        await File.WriteAllTextAsync(link, "lnk");
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "other", "github"));
        await SeedShortcutAsync(pkg.Id, "Tool", link);
        string otherId = PackageKey.Create(PackageProviderKind.Portable, "other", "github");
        await SeedShortcutAsync(otherId, "Other", otherLink);
        var manifest = new HangarManifest { Portable = [new PortableManifestPackage { Id = "tool", Repo = "owner/tool" }] };

        var summary = await Engine().ApplyAsync(manifest, maxRetries: 0);

        Assert.True(summary.AllSucceeded, Assert.Single(summary.Results).Message);
        Assert.False(File.Exists(link));
        Assert.Single(await _repo.GetShortcutsAsync(otherId));
        Assert.False((await Engine().PlanAsync(manifest)).HasChanges);
    }

    [Fact]
    public async Task ShimsOfAnAdoptedAppKeepPointingIntoItsOwnFolder()
    {
        string appFolder = Path.Combine(_root, "Tools", "Foo");
        Directory.CreateDirectory(appFolder);
        await File.WriteAllTextAsync(Path.Combine(appFolder, "foo.exe"), "MZ");
        var pkg = Package(PackageProviderKind.Portable, "foo", "github") with { RepoUrl = "owner/foo", InstallDir = appFolder };
        await _repo.UpsertInstalledPackageAsync(pkg);
        await _repo.RecordVersionAsync(new PackageVersionRecord
        {
            InstalledPackageId = pkg.Id,
            Version = pkg.CurrentVersion,
            InstallPath = appFolder,
            IsActive = true
        }, markAsActive: true);
        var manifest = new HangarManifest
        {
            Portable = [new PortableManifestPackage { Id = "foo", Repo = "owner/foo", Shims = [new ShimDefinition("foo", "foo.exe")] }]
        };

        var summary = await Engine().ApplyAsync(manifest, maxRetries: 0);

        Assert.True(summary.AllSucceeded, Assert.Single(summary.Results).Message);
        string target = (await File.ReadAllLinesAsync(_paths.GetShimManifestPath("foo")))[0]["path = ".Length..];
        Assert.Equal(Path.Combine(appFolder, "foo.exe"), Path.GetFullPath(target, _paths.ShimsDirectory), ignoreCase: true);
        Assert.False((await Engine().PlanAsync(manifest)).HasChanges);
    }

    [Fact]
    public async Task ChangedPersistListIsReportedAsNotApplied()
    {
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "tool", "github") with { RepoUrl = "owner/tool" });
        var manifest = new HangarManifest
        {
            Portable = [new PortableManifestPackage { Id = "tool", Repo = "owner/tool", Persist = ["config"], AssetMatch = "x64" }]
        };
        var progress = new RecordingProgress();

        var summary = await Engine().ApplyAsync(manifest, maxRetries: 0, progress: progress);

        Assert.True(summary.AllSucceeded);
        Assert.Contains("NOT applied", Assert.Single(summary.Results).Message, StringComparison.Ordinal);
        Assert.Contains("'tool'", Assert.Single(summary.Plan.Warnings), StringComparison.Ordinal);
        Assert.Equal("x64", (await _repo.GetInstalledPackagesAsync())[0].AssetMatchRule);

        var second = await Engine().PlanAsync(manifest);
        Assert.True(second.HasChanges);
        Assert.Contains("NOT applied", Assert.Single(second.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingAShortcutRowLeavesTheOthers()
    {
        string pkgId = PackageKey.Create(PackageProviderKind.Portable, "tool", "github");
        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.Portable, "tool", "github"));
        await SeedShortcutAsync(pkgId, "One", @"X:\One.lnk");
        await SeedShortcutAsync(pkgId, "Two", @"X:\Two.lnk");

        await _repo.DeleteShortcutAsync(@"X:\One.lnk");

        Assert.Equal("Two", Assert.Single(await _repo.GetShortcutsAsync(pkgId)).ShortcutName);
    }

    private Task SeedShortcutAsync(string packageId, string name, string path) => _repo.UpsertShortcutAsync(new ShortcutRegistrationRecord
    {
        InstalledPackageId = packageId,
        ShortcutName = name,
        ShortcutPath = path,
        TargetRelativePath = "tool.exe"
    });

    private RehydrationEngine Engine(params IPackageProvider[] providers) => new(
        new PackageOrchestrator(providers, _repo),
        new MachineStateDiffEngine(),
        _paths,
        _repo,
        _audit,
        new ShimManager(_paths, _repo),
        new ShellLinkService(_paths));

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

    private sealed class RecordingProvider(PackageProviderKind kind) : IPackageProvider
    {
        public ConcurrentQueue<PackageInstallRequest> Installs { get; } = [];
        public ConcurrentQueue<PackageUpgradeRequest> Upgrades { get; } = [];
        public IReadOnlyList<InstalledPackageRecord> Installed { get; init; } = [];
        public Func<PackageInstallRequest, PackageOperationResult>? OnInstall { get; init; }
        public PackageProviderKind Kind => kind;
        public string Name => "Recording";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageSearchResult>>([]);
        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default) => Task.FromResult(Installed);
        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageUpdateInfo>>([]);

        public async Task<PackageOperationResult> InstallAsync(PackageInstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Installs.Enqueue(request);
            return OnInstall?.Invoke(request) ?? new PackageOperationResult(true, request.PackageId, kind);
        }

        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Upgrades.Enqueue(request);
            return Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));
        }

        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));
    }
}
