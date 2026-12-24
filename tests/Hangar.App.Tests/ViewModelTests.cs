using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Security;

namespace Hangar.App.Tests;

/// <summary>The main command of every page.</summary>
public sealed class ViewModelTests : AppTestBase
{
    [Fact]
    public void CatalogSearchMarksInstalledPackagesAndInstallsAfterConfirmation() => UiThread.Run(async () =>
    {
        WinGet.Found = [new(PackageProviderKind.WinGet, "Git.Git", "Git", "winget", "2.0")];
        Scoop.Found = [new(PackageProviderKind.Scoop, "jq", "jq", "main", "2.0")];
        Scoop.Install("jq");
        var catalog = Get<CatalogViewModel>();
        catalog.SearchQuery = "tool";

        await catalog.SearchCommand.ExecuteAsync(null);

        Assert.Equal([false, true], catalog.Results.Select(r => r.IsInstalled));
        Assert.True(catalog.Results[1].HasUpdateAvailable);

        await catalog.InstallPackageCommand.ExecuteAsync(catalog.Results[0]);
        Assert.Empty(WinGet.InstallRequests);

        Dialogs.Answer = true;
        await catalog.InstallPackageCommand.ExecuteAsync(catalog.Results[0]);
        Assert.Equal("Git.Git", Assert.Single(WinGet.InstallRequests).PackageId);
        Assert.True(catalog.Results[0].IsInstalled);
        Assert.False(catalog.IsBusy);
    });

    [Fact]
    public void InstalledPageLoadsFiltersAndShowsTheHistoryOfTheSelection() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        Scoop.Install("jq");
        await Repository.UpsertInstalledPackageAsync(Scoop.Installed["jq"]);
        await Repository.RecordVersionAsync(
            new PackageVersionRecord { InstalledPackageId = Scoop.Installed["jq"].Id, Version = "1.0", InstallPath = TempRoot }, markAsActive: true);
        var installed = Get<InstalledViewModel>();

        await installed.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(["Git.Git", "jq"], installed.FilteredPackages.Select(p => p.PackageId));

        installed.FilterText = "JQ";
        installed.SelectedPackage = Assert.Single(installed.FilteredPackages);
        Assert.Single(installed.SelectedVersionHistory);
    });

    [Fact]
    public void AnUpgradedPackageLeavesTheUpdatesPage() => UiThread.Run(async () =>
    {
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "Git.Git"), FakeProvider.Update(PackageProviderKind.WinGet, "Vim.Vim")];
        var updates = Get<UpdatesViewModel>();
        int count = -1;
        updates.UpdateCountChanged += c => count = c;

        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        await updates.UpgradeSingleCommand.ExecuteAsync(updates.Updates[0]);

        Assert.Equal("Git.Git", Assert.Single(WinGet.UpgradeRequests).PackageId);
        Assert.Single(updates.Updates);
        Assert.Equal(1, count);
    });

    [Fact]
    public void PortablePageRanksAssetsAndSendsTheForm() => UiThread.Run(async () =>
    {
        Dialogs.Answer = true;
        var portable = Get<PortableViewModel>();
        portable.RepoOrUrl = "owner/tool";
        portable.ShimsSpec = "tool=bin/tool.exe";
        portable.PersistSpec = "config, data";

        await portable.InspectReleaseCommand.ExecuteAsync(null);
        Assert.Equal("tool-x86_64-pc-windows-msvc.zip", portable.ScoredAssets[0].Asset.Name);

        await portable.InstallPortableCommand.ExecuteAsync(null);
        var request = Assert.Single(Portable.InstallRequests);
        Assert.Equal("owner/tool", request.RepoUrl);
        Assert.Equal(new ShimDefinition("tool", "bin/tool.exe"), Assert.Single(request.Shims));
        Assert.Equal(["config", "data"], request.PersistPaths);
    });

    [Fact]
    public void MachineStatePageShowsThePlanOfTheEditorText() => UiThread.Run(async () =>
    {
        var page = Get<RehydrationViewModel>();
        page.ManifestToml = "[[winget]]\rid = \"Git.Git\"\r";

        await page.ComputeDiffCommand.ExecuteAsync(null);

        Assert.Equal("Git.Git", Assert.Single(page.PlannedActions).PackageId);
    });

    [Fact]
    public void SettingsKeepTokensInTheTokenStoreOnly() => UiThread.Run(async () =>
    {
        var settings = Get<SettingsViewModel>();
        settings.GitHubTokenInput = " secret ";

        await settings.SaveGitHubTokenCommand.ExecuteAsync(null);

        Assert.Equal("secret", Tokens.Stored[CredentialVaultService.GitHubTargetName]);
        Assert.Empty(settings.GitHubTokenInput);
        await settings.DeleteGitHubTokenCommand.ExecuteAsync(null);
        Assert.Empty(Tokens.Stored);
    });
}
