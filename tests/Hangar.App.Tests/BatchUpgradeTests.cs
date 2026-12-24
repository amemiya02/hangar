using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>Upgrade All runs unattended: it tries every package, opens nothing and says at the end what is left.</summary>
public sealed class BatchUpgradeTests : AppTestBase
{
    private async Task<UpdatesViewModel> CheckedAsync()
    {
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "Good"), FakeProvider.Update(PackageProviderKind.WinGet, "Refused"), FakeProvider.Update(PackageProviderKind.WinGet, "Held", pinned: true)];
        Portable.Updates = [FakeProvider.Update(PackageProviderKind.Portable, "throws"), FakeProvider.Update(PackageProviderKind.Portable, "in-use")];
        WinGet.OnUpgrade = (request, _) => Task.FromResult(new PackageOperationResult(
            request.PackageId == "Good" || request.Interactive,
            request.PackageId,
            PackageProviderKind.WinGet,
            "2.0",
            request.PackageId == "Good" ? null : "installer exit code 1603"));
        Portable.OnUpgrade = (request, _) => request.PackageId == "throws"
            ? throw new HttpRequestException("connection refused")
            : Task.FromResult(new PackageOperationResult(true, "in-use", PackageProviderKind.Portable, "2.0", DeferredSwap: true, LockingProcesses: ["editor (12)"]));
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        return updates;
    }

    private static string NoteOf(UpdatesViewModel updates, string id) => updates.Updates.Single(u => u.Info.PackageId == id).Note;

    private void AssertSummary(UpdatesViewModel updates)
    {
        Assert.DoesNotContain(Dialogs.Asked, q => !q.StartsWith("elevate:", StringComparison.Ordinal));
        Assert.Equal(["Good", "Refused"], WinGet.UpgradeRequests.Select(r => r.PackageId));
        Assert.Equal(["in-use", "throws"], Portable.UpgradeRequests.Select(r => r.PackageId));
        Assert.Contains("1 upgraded, 1 waiting for a running app, 2 failed", updates.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(updates.Updates, u => u.Info.PackageId == "Good");
        Assert.Contains("1603", NoteOf(updates, "Refused"), StringComparison.Ordinal);
        Assert.Contains("connection refused", NoteOf(updates, "throws"), StringComparison.Ordinal);
        Assert.Contains("editor (12)", NoteOf(updates, "in-use"), StringComparison.Ordinal);
        Assert.Contains("Finish update", NoteOf(updates, "in-use"), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPackageIsTriedAndTheOutcomesAreKept() => UiThread.Run(async () =>
    {
        var updates = await CheckedAsync();

        await updates.UpgradeAllCommand.ExecuteAsync(null);

        AssertSummary(updates);
        Assert.False(updates.IsBusy);
        Assert.True(Get<PackageOperations>().IsIdle);
    });

    [Fact]
    public void TheBatchAfterElevationBehavesTheSame() => UiThread.Run(async () =>
    {
        var updates = await CheckedAsync();

        await updates.RunPostElevationUpgradeAllAsync();

        AssertSummary(updates);
        Assert.Empty(Dialogs.Asked);
    });

    [Fact]
    public void FailedWinGetPackagesAreRetriedInteractivelyOnRequest() => UiThread.Run(async () =>
    {
        var updates = await CheckedAsync();
        Assert.False(updates.CanRetryInteractively);
        await updates.UpgradeAllCommand.ExecuteAsync(null);
        Assert.True(updates.CanRetryInteractively);
        WinGet.UpgradeRequests.Clear();

        await updates.RetryInteractivelyCommand.ExecuteAsync(null);

        var retry = Assert.Single(WinGet.UpgradeRequests);
        Assert.Equal("Refused", retry.PackageId);
        Assert.True(retry.Interactive);
        Assert.False(updates.CanRetryInteractively);
        Assert.DoesNotContain(updates.Updates, u => u.Info.PackageId == "Refused");
    });

    [Fact]
    public void ALockedAppThatWasNotTouchedIsNotCalledUnpacked() => UiThread.Run(async () =>
    {
        Portable.Updates = [FakeProvider.Update(PackageProviderKind.Portable, "adopted")];
        Portable.OnUpgrade = (_, _) => Task.FromResult(
            new PackageOperationResult(false, "adopted", PackageProviderKind.Portable, "2.0", DeferredSwap: true, LockingProcesses: ["editor (12)"]));
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);

        await updates.UpgradeSingleCommand.ExecuteAsync(updates.Updates[0]);

        Assert.Equal("close:adopted", Assert.Single(Dialogs.Asked));
        Assert.Contains("was not changed", updates.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("unpacked", updates.StatusText, StringComparison.Ordinal);
    });
}
