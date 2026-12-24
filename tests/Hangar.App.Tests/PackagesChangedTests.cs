using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>A change made on one page is visible on the others.</summary>
public sealed class PackagesChangedTests : AppTestBase
{
    private static PackageSearchResult Found(string id) => new(PackageProviderKind.WinGet, id, id, "main", "2.0");

    private static async Task ShowAsync(InstalledViewModel page)
    {
        page.OnShown();
        await WhenIdleAsync(page);
    }

    private static async Task WhenIdleAsync(PageViewModel page)
    {
        for (int i = 0; i < 500 && page.IsBusy; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(page.IsBusy);
    }

    [Fact]
    public void InstalledShowsWhatAnotherPageInstalled() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var installed = Get<InstalledViewModel>();
        await ShowAsync(installed);
        installed.SelectedPackage = installed.FilteredPackages[0];
        installed.OnHidden();

        Dialogs.Answer = true;
        await Get<CatalogViewModel>().InstallPackageCommand.ExecuteAsync(Found("Vim.Vim"));
        await ShowAsync(installed);

        Assert.Equal(["Git.Git", "Vim.Vim"], installed.FilteredPackages.Select(p => p.PackageId));
        Assert.Equal("Git.Git", installed.SelectedPackage?.PackageId);
    });

    [Fact]
    public void AVisibleListFollowsAnOperationThatEndsLater() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var installed = Get<InstalledViewModel>();
        await ShowAsync(installed);

        Dialogs.Answer = true;
        await Get<CatalogViewModel>().InstallPackageCommand.ExecuteAsync(Found("Vim.Vim"));
        await WhenIdleAsync(installed);

        Assert.Equal(2, installed.FilteredPackages.Count);
    });

    [Fact]
    public void ShowingInstalledAgainDoesNotReadEverythingAgain() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var installed = Get<InstalledViewModel>();
        await ShowAsync(installed);
        installed.FilterText = "matches nothing";
        installed.OnHidden();

        await ShowAsync(installed);

        Assert.Equal(1, WinGet.GetInstalledCalls);
    });

    [Fact]
    public void AnUninstalledPackageLeavesUpdatesAndTheCatalogBadge() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        WinGet.Install("Vim.Vim");
        WinGet.Found = [Found("Git.Git"), Found("Vim.Vim")];
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "Git.Git"), FakeProvider.Update(PackageProviderKind.WinGet, "Vim.Vim")];
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        var catalog = Get<CatalogViewModel>();
        catalog.SearchQuery = "i";
        await catalog.SearchCommand.ExecuteAsync(null);
        Assert.All(catalog.Results, r => Assert.True(r.IsInstalled));
        var installed = Get<InstalledViewModel>();
        await ShowAsync(installed);

        Dialogs.Answer = true;
        await installed.UninstallCommand.ExecuteAsync(WinGet.Installed["Git.Git"]);
        catalog.OnShown();
        await WhenIdleAsync(catalog);

        Assert.Equal("Vim.Vim", Assert.Single(updates.Updates).Info.PackageId);
        Assert.Equal([false, true], catalog.Results.Select(r => r.IsInstalled));
    });

    [Fact]
    public void ACheckThatRanDuringTheUninstallDoesNotBringThePackageBack() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "Git.Git")];
        var updates = Get<UpdatesViewModel>();
        Dialogs.Answer = true;

        // The check ends while the page still waits for the user interface thread.
        var check = updates.CheckUpdatesCommand.ExecuteAsync(null);
        Get<PackageOperations>().ReportChange(new PackageChange(PackageProviderKind.WinGet, "git.git", InstalledVersion: null));
        await check;

        Assert.Empty(updates.Updates);
    });
}
