using Hangar.Core.Domain;
using Hangar.Providers.WinGet;
using Microsoft.Management.Deployment;
using PackageInstallScope = Hangar.Core.Domain.PackageInstallScope;

namespace Hangar.Providers.Tests;

public sealed class WinGetDecisionTests
{
    [Theory]
    [InlineData(InstallResultStatus.Ok, null, true, "2.0")]
    [InlineData(InstallResultStatus.Ok, "1.0", true, "1.0")]
    [InlineData(InstallResultStatus.NoApplicableInstallers, null, false, null)]
    [InlineData(InstallResultStatus.NoApplicableInstallers, "1.0", false, null)]
    [InlineData(InstallResultStatus.InstallError, null, false, null)]
    public void InstallSucceedsOnlyWhenSomethingWasInstalled(InstallResultStatus status, string? requested, bool succeeded, string? version)
    {
        var outcome = WinGetDecisions.MapInstall(new WinGetInstallStatus(status), "Some.App", requested, "2.0", PackageInstallScope.User);

        Assert.Equal(succeeded, outcome.Succeeded);
        Assert.Equal(version, outcome.Version);
    }

    [Fact]
    public void MissingInstallerForTheScopeNamesTheOtherScope()
    {
        var status = new WinGetInstallStatus(InstallResultStatus.NoApplicableInstallers);

        var user = WinGetDecisions.MapInstall(status, "Some.App", null, "2.0", PackageInstallScope.User);
        Assert.Contains("--scope machine", user.Message, StringComparison.Ordinal);
        Assert.True(user.IsPermanentFailure);
        Assert.Contains("--scope user", WinGetDecisions.MapInstall(status, "Some.App", null, "2.0", PackageInstallScope.Machine).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(InstallResultStatus.Ok, null, "1.0", "2.0", true, true, "2.0")]
    [InlineData(InstallResultStatus.Ok, "1.5", "1.0", "2.0", true, true, "1.5")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, null, "2.0", "2.0", false, true, "2.0")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, null, "1.0", "2.0", true, false, "1.0")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, null, "1.0", "2.0", false, false, "1.0")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, null, "2.0", "2.0", true, false, "2.0")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, null, null, "2.0", false, false, null)]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, "1.0", "2.0", "2.0", false, false, "2.0")]
    [InlineData(InstallResultStatus.NoApplicableUpgrade, "2.0", "2.0", "2.0", false, true, "2.0")]
    [InlineData(InstallResultStatus.DownloadError, null, "1.0", "2.0", true, false, "1.0")]
    public void UpgradeReportsTheVersionThatIsReallyInstalled(
        InstallResultStatus status, string? target, string? installed, string available, bool updateAvailable, bool succeeded, string? version)
    {
        var outcome = WinGetDecisions.MapUpgrade(new WinGetInstallStatus(status), "Some.App", target, installed, available, updateAvailable);

        Assert.Equal(succeeded, outcome.Succeeded);
        Assert.Equal(version, outcome.Version);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
    }

    [Theory]
    [InlineData(InstallResultStatus.InstallError, 1223u, 0, true)]
    [InlineData(InstallResultStatus.InstallError, 1602u, 0, true)]
    [InlineData(InstallResultStatus.InstallError, 0u, unchecked((int)0x800704C7), true)]
    [InlineData(InstallResultStatus.InstallError, 0u, unchecked((int)0x8A15010C), true)]
    [InlineData(InstallResultStatus.BlockedByPolicy, 0u, 0, true)]
    [InlineData(InstallResultStatus.InstallError, 1618u, unchecked((int)0x8A150006), false)]
    [InlineData(InstallResultStatus.DownloadError, 0u, 0, false)]
    public void FailuresThatARetryCannotFixAreMarked(InstallResultStatus status, uint installerCode, int hresult, bool permanent)
    {
        var result = new WinGetInstallStatus(status, installerCode, hresult);

        foreach (var outcome in new[]
        {
            WinGetDecisions.MapInstall(result, "Some.App", null, "2.0", PackageInstallScope.User),
            WinGetDecisions.MapUpgrade(result, "Some.App", null, "1.0", "2.0", true)
        })
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(permanent, outcome.IsPermanentFailure);
            Assert.Contains(status.ToString(), outcome.Message, StringComparison.Ordinal);
            if (installerCode != 0)
            {
                Assert.Contains($"InstallerExitCode={installerCode}", outcome.Message, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("1.7.1", 2)]
    [InlineData("v1.8", 1)]
    [InlineData("2.0-BETA", 0)]
    [InlineData("1.7", null)]
    public void RequestedVersionHasToExist(string requested, int? expected)
    {
        string[] available = ["2.0-beta", "1.8", "1.7.1"];

        Assert.Equal(expected, WinGetDecisions.FindVersion(requested, available));
    }

    [Fact]
    public void MissingVersionMessageListsSomeAvailableOnes()
    {
        string message = WinGetDecisions.DescribeMissingVersion("Some.App", "9.9", [.. Enumerable.Range(1, 50).Select(i => $"1.{i}")]);

        Assert.Contains("9.9", message, StringComparison.Ordinal);
        Assert.Contains("1.1, 1.2", message, StringComparison.Ordinal);
        Assert.DoesNotContain("1.50", message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverrideArgumentsReplaceAndCustomArgumentsAdd()
    {
        var request = new PackageInstallRequest { PackageId = "Some.App", OverrideArgs = "/S", CustomArgs = "/D=C:\\X" };

        Assert.Equal(("/D=C:\\X", "/S"), WinGetDecisions.MapInstallerArguments(request));
        Assert.Equal((null, "/S"), WinGetDecisions.MapInstallerArguments(request with { CustomArgs = " " }));
        Assert.Equal(("/D=C:\\X", null), WinGetDecisions.MapInstallerArguments(request with { OverrideArgs = null }));
    }

    [Fact]
    public void AnIdTrackedUnderTwoSourcesUsesTheRowOfTheLiveSource()
    {
        var tracked = new[] { Row("Some.App", "mirror", "1.0"), Row("some.app", "winget", "2.0"), Row(@"ARP\Machine\X64\Old", "winget", "3.0") }
            .ToLookup(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("2.0", WinGetDecisions.FindTracked(tracked, "Some.App", null, "winget")?.PinnedVersion);
        Assert.Equal("1.0", WinGetDecisions.FindTracked(tracked, "Some.App", null, "mirror")?.PinnedVersion);
        Assert.NotNull(WinGetDecisions.FindTracked(tracked, "Some.App", null, "msstore"));
        Assert.Equal("3.0", WinGetDecisions.FindTracked(tracked, "Old.App", @"ARP\Machine\X64\Old", "winget")?.PinnedVersion);
        Assert.Null(WinGetDecisions.FindTracked(tracked, "Other.App", null, "winget"));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "2.0", "2.0")]
    [InlineData("1.0", null, "2.0")]
    public void UpgradeKeepsScopeAndArgumentsAndMovesThePin(string? pin, string? target, string? expectedPin)
    {
        var existing = Row("Some.App", "mirror", pin) with { InstallScope = PackageInstallScope.Machine, CustomArgs = "/D=X" };

        var merged = WinGetDecisions.MergeUpgrade(existing, "Some.App", "Some App", "winget", "2.0", target);

        Assert.Equal((PackageInstallScope.Machine, "/D=X", "2.0"), (merged.InstallScope, merged.CustomArgs, merged.CurrentVersion));
        Assert.Equal(expectedPin, merged.PinnedVersion);
        Assert.Equal((PackageKey.Create(PackageProviderKind.WinGet, "Some.App", "winget"), "winget"), (merged.Id, merged.Source));
        Assert.Equal(target, WinGetDecisions.MergeUpgrade(null, "Some.App", "Some App", "winget", "2.0", target).PinnedVersion);
    }

    [Fact]
    public void UninstallRefusesWhenSeveralProgramsMatch()
    {
        var x64 = new WinGetInstalledEntry("Vendor.Runtime", @"ARP\Machine\X64\R", "8.0.34");
        var x86 = new WinGetInstalledEntry("Vendor.Runtime", @"ARP\Machine\X86\R", "8.0.14");

        Assert.Equal((x64, null), WinGetDecisions.SelectUninstallTarget("vendor.runtime", [x64]));
        Assert.Equal((x86, null), WinGetDecisions.SelectUninstallTarget(@"arp\machine\x86\r", [x64, x86]));

        var (none, missing) = WinGetDecisions.SelectUninstallTarget("Vendor.Runtime", []);
        Assert.Null(none);
        Assert.Contains("not installed", missing, StringComparison.Ordinal);

        var (ambiguous, problem) = WinGetDecisions.SelectUninstallTarget("Vendor.Runtime", [x64, x86]);
        Assert.Null(ambiguous);
        Assert.Contains(x64.LocalId, problem, StringComparison.Ordinal);
        Assert.Contains(x86.LocalId, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedCatalogStatusIsAnErrorAndNotAnEmptyResult()
    {
        WinGetDecisions.EnsureConnected(ConnectResultStatus.Ok, 0, "catalog");
        WinGetDecisions.EnsureFound(FindPackagesResultStatus.Ok);

        var connect = Assert.Throws<InvalidOperationException>(() =>
            WinGetDecisions.EnsureConnected(ConnectResultStatus.CatalogError, unchecked((int)0x8A15000F), "catalog"));
        Assert.Contains("CatalogError", connect.Message, StringComparison.Ordinal);
        Assert.Contains("0x8A15000F", connect.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => WinGetDecisions.EnsureFound(FindPackagesResultStatus.InternalError));
    }

    private static InstalledPackageRecord Row(string id, string source, string? pin) => new()
    {
        Id = PackageKey.Create(PackageProviderKind.WinGet, id, source),
        Provider = PackageProviderKind.WinGet,
        PackageId = id,
        DisplayName = id,
        Source = source,
        CurrentVersion = "1.0",
        PinnedVersion = pin
    };
}
