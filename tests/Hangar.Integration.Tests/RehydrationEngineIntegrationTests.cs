using System.Collections.Concurrent;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class RehydrationEngineIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-rehyd-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task RehydrationEngineRespectsBoundedConcurrencyRetriesTransientsAndIsIdempotent()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        var fakeWinGet = new ConcurrencyTrackingProvider(PackageProviderKind.WinGet, repo, failFirstAttemptFor: "App.Flaky");
        var orchestrator = new PackageOrchestrator([fakeWinGet], repo);
        var engine = new RehydrationEngine(
            orchestrator,
            new MachineStateDiffEngine(),
            paths,
            repo,
            audit,
            new ShimManager(paths, repo),
            new ShellLinkService(paths));

        var manifest = new HangarManifest
        {
            Settings = new HangarManifestSettings { MaxConcurrency = 2 },
            WinGet =
            [
                new WinGetManifestPackage { Id = "App.One", Version = "1.0.0" },
                new WinGetManifestPackage { Id = "App.Two", Version = "2.0.0" },
                new WinGetManifestPackage { Id = "App.Three", Version = "3.0.0" },
                new WinGetManifestPackage { Id = "App.Flaky", Version = "4.0.0" }
            ]
        };

        var summary1 = await engine.ApplyAsync(manifest, includeLiveExternalProviders: true, maxRetries: 2);

        Assert.True(summary1.AllSucceeded);
        Assert.Equal(4, summary1.SucceededCount);
        Assert.InRange(fakeWinGet.MaxObservedConcurrency, 1, 2);

        var flakyResult = summary1.Results.Single(r => r.Action.PackageId == "App.Flaky");
        Assert.Equal(2, flakyResult.Attempts);

        // Second apply on converged state MUST be a pure zero-action no-op (idempotent)!
        var summary2 = await engine.ApplyAsync(manifest, includeLiveExternalProviders: true, maxRetries: 2);
        Assert.True(summary2.AllSucceeded);
        Assert.False(summary2.Plan.HasChanges);
        Assert.Empty(summary2.Results);

        var logs = await repo.GetRecentAuditLogsAsync(10);
        Assert.Contains(logs, l => l.Operation == "rehydrate" && l.Outcome == AuditOutcome.Success);
    }

    private sealed class ConcurrencyTrackingProvider(
        PackageProviderKind kind,
        HangarRepository repository,
        string failFirstAttemptFor) : IPackageProvider
    {
        private int _inFlight;
        private int _maxObserved;
        private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);

        public int MaxObservedConcurrency => Volatile.Read(ref _maxObserved);
        public PackageProviderKind Kind => kind;
        public string Name => "MockProvider";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageSearchResult>>([]);
        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default) =>
            repository.GetInstalledPackagesAsync(kind, cancellationToken);
        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PackageUpdateInfo>>([]);

        public async Task<PackageOperationResult> InstallAsync(
            PackageInstallRequest request,
            IProgress<OperationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            int active = Interlocked.Increment(ref _inFlight);
            UpdateMax(active);
            try
            {
                await Task.Delay(80, cancellationToken);
                int attempt = _attempts.AddOrUpdate(request.PackageId, 1, (_, prev) => prev + 1);
                if (string.Equals(request.PackageId, failFirstAttemptFor, StringComparison.OrdinalIgnoreCase) && attempt == 1)
                {
                    throw new HttpRequestException("Simulated transient 503 error");
                }

                await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
                {
                    Id = PackageKey.Create(kind, request.PackageId, request.Source ?? "winget"),
                    Provider = kind,
                    PackageId = request.PackageId,
                    DisplayName = request.PackageId,
                    Source = request.Source ?? "winget",
                    CurrentVersion = request.Version ?? "1.0.0",
                    PinnedVersion = request.Version
                }, cancellationToken);

                return new PackageOperationResult(true, request.PackageId, kind, request.Version ?? "1.0.0", "Installed");
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageOperationResult(true, request.PackageId, kind, request.TargetVersion, "Upgraded"));

        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageOperationResult(true, request.PackageId, kind, Message: "Uninstalled"));

        private void UpdateMax(int current)
        {
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxObserved);
                if (current <= observed)
                {
                    return;
                }
            } while (Interlocked.CompareExchange(ref _maxObserved, current, observed) != observed);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort
        }
    }
}
