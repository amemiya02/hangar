using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>Installed offers only what can work: activating a kept version, finishing an update that waits.</summary>
public sealed class InstalledDetailsTests : AppTestBase
{
    private async Task<InstalledViewModel> SelectAsync(bool versionFolders)
    {
        string root = Path.Combine(TempRoot, "Tools", "tool");
        var pkg = FakeProvider.Record(PackageProviderKind.Portable, "tool", "1.2") with { InstallDir = root };
        Portable.Installed["tool"] = pkg;
        await Repository.UpsertInstalledPackageAsync(pkg);
        foreach (string version in new[] { "1.0", "1.1", "1.2" })
        {
            await Repository.RecordVersionAsync(
                new PackageVersionRecord
                {
                    InstalledPackageId = pkg.Id,
                    Version = version,
                    InstallPath = versionFolders ? Path.Combine(root, version) : root,
                    Retained = version != "1.0"
                },
                markAsActive: version == "1.2");
        }

        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);
        installed.SelectedPackage = installed.FilteredPackages.Single();
        return installed;
    }

    [Fact]
    public void OnlyAKeptInactiveVersionCanBeActivated() => UiThread.Run(async () =>
    {
        var installed = await SelectAsync(versionFolders: true);

        Assert.Equal("1.1", Assert.Single(installed.SelectedVersionHistory, v => v.CanActivate).Record.Version);
        Assert.Equal("1.2", Assert.Single(installed.SelectedVersionHistory, v => v.Record.IsActive).Record.Version);
    });

    [Fact]
    public void NoVersionOfAnAdoptedAppCanBeActivated() => UiThread.Run(async () =>
    {
        var installed = await SelectAsync(versionFolders: false);

        Assert.Equal(3, installed.SelectedVersionHistory.Count);
        Assert.DoesNotContain(installed.SelectedVersionHistory, v => v.CanActivate);
    });

    [Fact]
    public void AWaitingUpdateIsFinishedByUpgradingAgain() => UiThread.Run(async () =>
    {
        Portable.Installed["tool"] = FakeProvider.Record(PackageProviderKind.Portable, "tool") with { Status = PackageInstallStatus.PendingSwap };
        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);

        await installed.FinishUpdateCommand.ExecuteAsync(installed.FilteredPackages.Single());

        var request = Assert.Single(Portable.UpgradeRequests);
        Assert.Equal(("tool", "main"), (request.PackageId, request.Source));
        Assert.Equal("2.0", installed.FilteredPackages.Single().CurrentVersion);
        Assert.Equal(PackageInstallStatus.Installed, installed.FilteredPackages.Single().Status);
    });
}
