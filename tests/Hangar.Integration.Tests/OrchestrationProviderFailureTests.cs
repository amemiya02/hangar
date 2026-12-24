using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class OrchestrationProviderFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-fail-test-{Guid.NewGuid():N}");
    private readonly HangarPaths _paths;
    private readonly HangarDatabase _db;
    private readonly HangarRepository _repo;
    private readonly AuditLogger _audit;

    public OrchestrationProviderFailureTests()
    {
        _paths = new HangarPaths(Path.Combine(_root, "hangar"));
        _db = new HangarDatabase(_paths.DatabasePath);
        _repo = new HangarRepository(_db);
        _audit = new AuditLogger(_paths, _repo);
    }

    [Fact]
    public async Task AFailingProviderIsReportedAndDoesNotHideTheOthers()
    {
        var orchestrator = new PackageOrchestrator(
            [new FakeProvider(PackageProviderKind.WinGet) { Error = "Catalog 'winget' failed." }, new FakeProvider(PackageProviderKind.Scoop)],
            _repo);

        var search = await orchestrator.SearchAllDetailedAsync("jq");
        var installed = await orchestrator.GetAllInstalledDetailedAsync();
        var updates = await orchestrator.CheckAllUpdatesDetailedAsync();

        Assert.Single(search.Items);
        Assert.Single(installed.Items);
        Assert.Single(updates.Items);
        Assert.All([search.Failures, installed.Failures, updates.Failures], failures =>
        {
            var failure = Assert.Single(failures);
            Assert.Equal((PackageProviderKind.WinGet, "Catalog 'winget' failed."), (failure.Provider, failure.Message));
        });
    }

    [Fact]
    public async Task FailedPackagesOfAnUpdateCheckAreForwarded()
    {
        var failure = new ProviderFailure(PackageProviderKind.Portable, "rate limited", "fd");
        var portable = new FakeProvider(PackageProviderKind.Portable) { UpdateFailures = [failure] };

        var updates = await new PackageOrchestrator([portable], _repo).CheckAllUpdatesDetailedAsync();

        Assert.Single(updates.Items);
        Assert.Equal([failure], updates.Failures);
    }

    [Fact]
    public async Task AnUnavailableProviderIsAFailureOnlyWhereItIsExpected()
    {
        var orchestrator = new PackageOrchestrator(
            [new FakeProvider(PackageProviderKind.WinGet) { Available = false, UnavailableIsFailure = true }, new FakeProvider(PackageProviderKind.Scoop) { Available = false }],
            _repo);

        var updates = await orchestrator.CheckAllUpdatesDetailedAsync();

        Assert.Equal(PackageProviderKind.WinGet, Assert.Single(updates.Failures).Provider);
    }

    [Fact]
    public async Task CancellationIsNotTurnedIntoAnEmptyResult()
    {
        using var cts = new CancellationTokenSource();
        var orchestrator = new PackageOrchestrator([new FakeProvider(PackageProviderKind.Scoop) { OnCall = cts.Cancel }], _repo);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.SearchAllAsync("jq", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task ExportRefusesWhenAnAvailableProviderCannotBeRead()
    {
        var orchestrator = new PackageOrchestrator([new FakeProvider(PackageProviderKind.WinGet) { Error = "COM broke" }], _repo);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ExportManifestAsync());

        Assert.Contains("COM broke", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--db-only", ex.Message, StringComparison.Ordinal);
        Assert.Empty((await orchestrator.ExportManifestAsync(includeLiveExternalProviders: false)).WinGet);
    }

    [Fact]
    public async Task ExportWithoutWinGetIsRefusedOnlyWhereWinGetPackagesAreInUse()
    {
        var orchestrator = new PackageOrchestrator(
            [new FakeProvider(PackageProviderKind.WinGet) { Available = false, UnavailableIsFailure = true }, new FakeProvider(PackageProviderKind.Scoop)],
            _repo);

        var export = await orchestrator.ExportManifestDetailedAsync();
        Assert.Single(export.Manifest.Scoop);
        Assert.Equal(PackageProviderKind.WinGet, Assert.Single(export.Failures).Provider);

        var replaced = new HangarManifest { WinGet = [new WinGetManifestPackage { Id = "Git.Git" }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ExportManifestDetailedAsync(replacedManifest: replaced));

        await _repo.UpsertInstalledPackageAsync(Package(PackageProviderKind.WinGet, "Git.Git"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ExportManifestAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyRefusesWhenADeclaredProviderCannotBeRead(bool available)
    {
        var winget = new FakeProvider(PackageProviderKind.WinGet) { Available = available, UnavailableIsFailure = true, Error = "COM broke" };
        var engine = Engine(winget, new FakeProvider(PackageProviderKind.Scoop));
        var declaresWinGet = new HangarManifest { WinGet = [new WinGetManifestPackage { Id = "Git.Git" }] };

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ApplyAsync(declaresWinGet, maxRetries: 0));
        Assert.Equal(0, winget.InstallCount);
        Assert.Single((await engine.PlanAsync(declaresWinGet, includeLiveExternalProviders: false)).Actions);

        var plan = await engine.PlanAsync(new HangarManifest { Scoop = [new ScoopManifestPackage { Name = "tool" }] });
        Assert.False(plan.HasChanges);
        Assert.Contains("WinGet", Assert.Single(plan.Warnings), StringComparison.Ordinal);
    }

    private RehydrationEngine Engine(params IPackageProvider[] providers) => new(
        new PackageOrchestrator(providers, _repo),
        new MachineStateDiffEngine(),
        _paths,
        _repo,
        _audit,
        new ShimManager(_paths, _repo),
        new ShellLinkService(_paths));

    private static InstalledPackageRecord Package(PackageProviderKind provider, string id) => new()
    {
        Id = PackageKey.Create(provider, id, "main"),
        Provider = provider,
        PackageId = id,
        DisplayName = id,
        Source = "main",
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

    private sealed class FakeProvider(PackageProviderKind kind) : IPackageProvider
    {
        public bool Available { get; init; } = true;
        public bool UnavailableIsFailure { get; init; }
        public string? Error { get; init; }
        public Action? OnCall { get; init; }
        public IReadOnlyList<ProviderFailure> UpdateFailures { get; init; } = [];
        public int InstallCount { get; private set; }
        public PackageProviderKind Kind => kind;
        public string Name => $"Fake {kind}";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(Available);

        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) =>
            Answer(new PackageSearchResult(kind, "tool", "tool", "main", "2.0"), cancellationToken);

        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default) =>
            Answer(Package(kind, "tool"), cancellationToken);

        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) =>
            Answer(new PackageUpdateInfo(kind, "tool", "tool", "main", "1.0", "2.0", false), cancellationToken);

        public async Task<ProviderUpdateCheck> CheckUpdatesDetailedAsync(CancellationToken cancellationToken = default) =>
            new(await CheckUpdatesAsync(cancellationToken), UpdateFailures);

        public Task<PackageOperationResult> InstallAsync(PackageInstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            InstallCount++;
            return Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));
        }

        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        private Task<IReadOnlyList<T>> Answer<T>(T item, CancellationToken cancellationToken)
        {
            OnCall?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Error is null
                ? Task.FromResult<IReadOnlyList<T>>([item])
                : Task.FromException<IReadOnlyList<T>>(new InvalidOperationException(Error));
        }
    }
}
