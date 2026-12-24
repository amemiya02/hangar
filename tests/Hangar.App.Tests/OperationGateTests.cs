using System.Collections.Concurrent;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>One package operation at a time, whichever page it is started from.</summary>
public sealed class OperationGateTests : AppTestBase
{
    private readonly TaskCompletionSource _finish = new();
    private readonly ConcurrentQueue<CancellationToken> _tokens = new();

    private void HoldUpgrades() => WinGet.OnUpgrade = async (request, token) =>
    {
        _tokens.Enqueue(token);
        await _finish.Task.WaitAsync(token);
        return new PackageOperationResult(true, request.PackageId, PackageProviderKind.WinGet, "2.0");
    };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    [Fact]
    public void ASecondUpgradeClickNeitherCancelsTheFirstNorStartsAnother() => UiThread.Run(async () =>
    {
        HoldUpgrades();
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A"), FakeProvider.Update(PackageProviderKind.WinGet, "B")];
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        var second = updates.Updates[1];

        updates.UpgradeSingleCommand.Execute(updates.Updates[0]);
        await WaitForAsync(() => _tokens.Count == 1);
        updates.UpgradeSingleCommand.Execute(second);
        await Task.Delay(50);

        Assert.False(_tokens.Single().IsCancellationRequested);
        _finish.SetResult();
        await WaitForAsync(() => !updates.IsBusy);
        Assert.Equal("A", Assert.Single(WinGet.UpgradeRequests).PackageId);
        Assert.Same(second, Assert.Single(updates.Updates));
    });

    [Fact]
    public void NoOtherPageStartsAnOperationMeanwhile() => UiThread.Run(async () =>
    {
        HoldUpgrades();
        Dialogs.Answer = true;
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A")];
        WinGet.Install("B");
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        updates.UpgradeSingleCommand.Execute(updates.Updates[0]);
        await WaitForAsync(() => _tokens.Count == 1);

        var machine = Get<RehydrationViewModel>();
        machine.ManifestToml = "[[winget]]\nid = \"C\"\n";
        await Task.WhenAll(
            Get<CatalogViewModel>().InstallPackageCommand.ExecuteAsync(new PackageSearchResult(PackageProviderKind.WinGet, "C", "C", "winget", "1.0")),
            Get<InstalledViewModel>().UninstallCommand.ExecuteAsync(WinGet.Installed["B"]),
            Get<PortableViewModel>().InstallPortableCommand.ExecuteAsync(null),
            machine.ApplyManifestCommand.ExecuteAsync(null));

        Assert.Empty(Dialogs.Asked);
        Assert.Empty(WinGet.InstallRequests);
        Assert.Empty(WinGet.UninstallRequests);
        Assert.Empty(Portable.InstallRequests);
        _finish.SetResult();
        await WaitForAsync(() => !updates.IsBusy);
    });

    [Fact]
    public void HangarDoesNotRestartDuringAnOperation() => UiThread.Run(async () =>
    {
        HoldUpgrades();
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A")];
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        updates.UpgradeSingleCommand.Execute(updates.Updates[0]);
        await WaitForAsync(() => _tokens.Count == 1);

        updates.RestartAsAdminCommand.Execute(null);
        Get<SettingsViewModel>().RestartAsAdminCommand.Execute(null);

        Assert.Empty(Shell.Restarts);
        _finish.SetResult();
        await WaitForAsync(() => !updates.IsBusy);
        updates.RestartAsAdminCommand.Execute(null);
        Assert.Single(Shell.Restarts);
    });

    [Fact]
    public void AnUpgradeThatThrowsIsReported() => UiThread.Run(async () =>
    {
        WinGet.OnUpgrade = (_, _) => throw new HttpRequestException("connection refused");
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A")];
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);

        await updates.UpgradeSingleCommand.ExecuteAsync(updates.Updates[0]);

        Assert.Contains("connection refused", updates.StatusText, StringComparison.Ordinal);
        Assert.Single(updates.Updates);
        Assert.False(updates.IsBusy);
    });
}
