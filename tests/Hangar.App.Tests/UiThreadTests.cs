using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>Provider work off the UI thread, and lists that survive the results arriving later.</summary>
public sealed class UiThreadTests : AppTestBase
{
    [Fact]
    public void NoCommandCallsAProviderOnTheUiThread() => UiThread.Run(async () =>
    {
        Dialogs.Answer = true;
        WinGet.Install("Git.Git");
        WinGet.Found = [new(PackageProviderKind.WinGet, "Vim.Vim", "Vim", "winget", "2.0")];
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "Git.Git")];

        var catalog = Get<CatalogViewModel>();
        catalog.SearchQuery = "vim";
        await catalog.SearchCommand.ExecuteAsync(null);
        await catalog.InstallPackageCommand.ExecuteAsync(catalog.Results[0]);
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        await updates.UpgradeSingleCommand.ExecuteAsync(updates.Updates[0]);
        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);
        await installed.UninstallCommand.ExecuteAsync(installed.FilteredPackages[0]);
        var portable = Get<PortableViewModel>();
        await portable.InspectReleaseCommand.ExecuteAsync(null);
        await portable.InstallPortableCommand.ExecuteAsync(null);
        var machine = Get<RehydrationViewModel>();
        await machine.ExportCurrentMachineCommand.ExecuteAsync(null);
        machine.ManifestToml = "[[scoop]]\nname = \"jq\"\n";
        await machine.ComputeDiffCommand.ExecuteAsync(null);
        await machine.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Single(WinGet.InstallRequests);
        Assert.Single(WinGet.UpgradeRequests);
        Assert.Single(WinGet.UninstallRequests);
        Assert.Single(Portable.InstallRequests);
        Assert.Single(Scoop.InstallRequests);
        Assert.DoesNotContain(
            Environment.CurrentManagedThreadId,
            WinGet.CallThreads.Concat(Scoop.CallThreads).Concat(Portable.CallThreads));
    });

    [Fact]
    public void RefreshKeepsTheSelectedPackageAndItsHistory() => UiThread.Run(async () =>
    {
        WinGet.Install("A");
        WinGet.Install("B");
        await AddHistoryAsync("A", "0.9");
        await AddHistoryAsync("B", "0.8");
        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);
        installed.SelectedPackage = installed.FilteredPackages[1];
        installed.FilteredPackages.CollectionChanged += (_, _) =>
        {
            // The list view drops its selection when its items are replaced.
            if (installed.FilteredPackages.Count == 0)
            {
                installed.SelectedPackage = null;
            }
        };

        WinGet.Install("B", "1.1");
        await installed.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("1.1", installed.SelectedPackage?.CurrentVersion);
        Assert.Equal("0.8", Assert.Single(installed.SelectedVersionHistory).Record.Version);

        installed.FilterText = "A";
        Assert.Null(installed.SelectedPackage);
        Assert.Empty(installed.SelectedVersionHistory);
    });

    [Fact]
    public void AVersionOfAnotherPackageIsNotActivated() => UiThread.Run(async () =>
    {
        Portable.Install("a");
        Portable.Install("b");
        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);
        installed.SelectedPackage = installed.FilteredPackages[1];
        string status = installed.StatusText;

        await installed.RollbackVersionCommand.ExecuteAsync(
            new PackageVersionRecord { InstalledPackageId = Portable.Installed["a"].Id, Version = "0.9", InstallPath = TempRoot });

        Assert.Equal(status, installed.StatusText);
    });

    private async Task AddHistoryAsync(string id, string version)
    {
        await Repository.UpsertInstalledPackageAsync(WinGet.Installed[id]);
        await Repository.RecordVersionAsync(
            new PackageVersionRecord { InstalledPackageId = WinGet.Installed[id].Id, Version = version, InstallPath = TempRoot }, markAsActive: false);
    }
}
