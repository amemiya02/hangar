using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.App.Tests;

/// <summary>A source that could not be read is named; its absence from the list is not taken for an answer.</summary>
public sealed class ProviderFailureTests : AppTestBase
{
    [Fact]
    public void AFailedCheckIsNotUpToDate() => UiThread.Run(async () =>
    {
        WinGet.Error = "COM is not available";
        Portable.UpdateFailures = [new ProviderFailure(PackageProviderKind.Portable, "rate limit exceeded", "ripgrep")];
        var updates = Get<UpdatesViewModel>();

        await updates.CheckUpdatesCommand.ExecuteAsync(null);

        Assert.NotEqual(HangarLocalizer.Get("Updates.StatusUpToDate"), updates.StatusText);
        Assert.Contains("WinGet: COM is not available", updates.WarningText, StringComparison.Ordinal);
        Assert.Contains("ripgrep: rate limit exceeded", updates.WarningText, StringComparison.Ordinal);

        WinGet.Error = null;
        Portable.UpdateFailures = [];
        Scoop.Available = false;
        await updates.CheckUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(HangarLocalizer.Get("Updates.StatusUpToDate"), updates.StatusText);
        Assert.False(updates.HasWarning);
    });

    [Fact]
    public void AFailedSearchIsNotNothingFound() => UiThread.Run(async () =>
    {
        Portable.Error = "403 rate limit exceeded";
        var catalog = Get<CatalogViewModel>();
        catalog.SearchQuery = "tool";

        await catalog.SearchCommand.ExecuteAsync(null);

        Assert.NotEqual(HangarLocalizer.Format("Catalog.StatusFound", 0), catalog.StatusText);
        Assert.Equal("Portable: 403 rate limit exceeded", catalog.WarningText);
    });

    [Fact]
    public void AnIncompleteInstalledListSaysSo() => UiThread.Run(async () =>
    {
        WinGet.Available = false;
        Scoop.Install("jq");
        var installed = Get<InstalledViewModel>();

        await installed.RefreshCommand.ExecuteAsync(null);

        Assert.Single(installed.FilteredPackages);
        Assert.NotEqual(HangarLocalizer.Format("Installed.StatusLoaded", 1), installed.StatusText);
        Assert.StartsWith("WinGet: ", installed.WarningText, StringComparison.Ordinal);
    });

    [Fact]
    public void UpdatesFoundInTheBackgroundAreShownUnlessTheListIsInUse() => UiThread.Run(async () =>
    {
        var updates = Get<UpdatesViewModel>();
        var found = new ProviderResults<PackageUpdateInfo>(
            [FakeProvider.Update(PackageProviderKind.WinGet, "A")],
            [new ProviderFailure(PackageProviderKind.Scoop, "bucket is damaged")]);

        Assert.True(Get<PackageOperations>().TryBegin());
        updates.ApplyDiscoveredUpdates(found);
        Assert.Empty(updates.Updates);

        Get<PackageOperations>().End();
        updates.ApplyDiscoveredUpdates(found);
        Assert.Single(updates.Updates);
        Assert.Contains("bucket is damaged", updates.WarningText, StringComparison.Ordinal);
        await Task.CompletedTask;
    });
}
