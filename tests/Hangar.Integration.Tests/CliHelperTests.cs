using System.Globalization;
using Hangar.Cli;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;

namespace Hangar.Integration.Tests;

public sealed class CliHelperTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-cli-helper-{Guid.NewGuid():N}");

    [Fact]
    public void ProgressIsWrittenInOrderInFewLinesAndBeforeReportReturns()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var progress = new ConsoleProgress(output);

        progress.Report(new OperationProgress("resolve", "Fetching release"));
        for (int i = 0; i < 1000; i++)
        {
            double percent = i / 10.0;
            progress.Report(new OperationProgress("download", $"Downloading {percent:F1}%", percent, i, 1000));
        }

        progress.Report(new OperationProgress("swap", "Switching"));
        progress.Report(new OperationProgress("swap", "Switching"));

        string[] lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.InRange(lines.Length, 5, 12);
        Assert.Equal("[resolve] Fetching release", lines[0]);
        Assert.Equal("[download] Downloading 0.0%", lines[1]);
        Assert.Equal("[download] Downloading 90.0%", lines[^2]);
        Assert.Equal("[swap] Switching", lines[^1]);
    }

    [Fact]
    public void DownloadOfUnknownSizeIsReportedInSteps()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var progress = new ConsoleProgress(output);

        for (int megabytes = 0; megabytes < 100; megabytes++)
        {
            progress.Report(new OperationProgress("download", $"Downloading {megabytes} MB", null, megabytes * 1024L * 1024));
        }

        Assert.Equal(10, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Theory]
    [InlineData("ghp_abc\r\n", "ghp_abc")]
    [InlineData("\uFEFFghp_abc", "ghp_abc")]
    [InlineData("  \r\n", null)]
    [InlineData("", null)]
    public void PipedSecretIsTrimmed(string input, string? expected)
    {
        using var reader = new StringReader(input);
        Assert.Equal(expected, SecretInput.ReadPiped(reader));
    }

    [Fact]
    public void TypedSecretSupportsBackspaceAndEndsAtEnter()
    {
        var keys = new Queue<ConsoleKeyInfo>(
        [
            new('\b', ConsoleKey.Backspace, false, false, false),
            new('a', ConsoleKey.A, false, false, false),
            new('x', ConsoleKey.X, false, false, false),
            new('\b', ConsoleKey.Backspace, false, false, false),
            new('\0', ConsoleKey.LeftArrow, false, false, false),
            new('B', ConsoleKey.B, true, false, false),
            new('\r', ConsoleKey.Enter, false, false, false),
            new('z', ConsoleKey.Z, false, false, false)
        ]);

        Assert.Equal("aB", SecretInput.ReadTyped(keys.Dequeue));
        Assert.Single(keys);
        Assert.Null(SecretInput.ReadTyped(() => new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)));
    }

    [Fact]
    public async Task BatchUpgradeSkipsPinnedPackagesAndContinuesAfterFailures()
    {
        await using var db = new HangarDatabase(Path.Combine(_root, "hangar.db"));
        var scoop = new UpgradeProvider(PackageProviderKind.Scoop, r => r.PackageId switch
        {
            "throws" => throw new InvalidOperationException("broken manifest"),
            "fails" => new PackageOperationResult(false, r.PackageId, PackageProviderKind.Scoop, Message: "hash mismatch"),
            "locked" => new PackageOperationResult(true, r.PackageId, PackageProviderKind.Scoop, Message: "waits for restart", DeferredSwap: true),
            _ => new PackageOperationResult(true, r.PackageId, PackageProviderKind.Scoop)
        });
        var portable = new UpgradeProvider(PackageProviderKind.Portable, r => new PackageOperationResult(true, r.PackageId, PackageProviderKind.Portable));
        var orchestrator = new PackageOrchestrator([scoop, portable], new HangarRepository(db));
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        var summary = await BatchUpgrade.RunAsync(
            orchestrator,
            [
                Update(PackageProviderKind.Scoop, "throws"),
                Update(PackageProviderKind.Scoop, "pinned") with { IsPinned = true },
                Update(PackageProviderKind.Scoop, "fails"),
                Update(PackageProviderKind.Scoop, "locked"),
                Update(PackageProviderKind.Portable, "good") with { Source = "gitlab" }
            ],
            new PackageUpgradeRequest { PackageId = string.Empty, RequireChecksumVerification = true },
            output);

        Assert.Equal(new BatchUpgradeSummary(Upgraded: 1, NotCompleted: 3, Pinned: 1), summary);
        Assert.Equal(["throws", "fails", "locked"], scoop.Requests.Select(r => r.PackageId));
        var good = Assert.Single(portable.Requests);
        Assert.Equal(("good", "gitlab", true), (good.PackageId, good.Source, good.RequireChecksumVerification));
        Assert.Contains("broken manifest", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("hash mismatch", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pinned:", output.ToString(), StringComparison.Ordinal);
    }

    private static PackageUpdateInfo Update(PackageProviderKind provider, string id) => new(provider, id, id, "main", "1.0", "2.0", IsPinned: false);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class UpgradeProvider(PackageProviderKind kind, Func<PackageUpgradeRequest, PackageOperationResult> upgrade) : IPackageProvider
    {
        public List<PackageUpgradeRequest> Requests { get; } = [];
        public PackageProviderKind Kind => kind;
        public string Name => "Fake";
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PackageOperationResult> InstallAsync(PackageInstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(upgrade(request));
        }
    }
}
