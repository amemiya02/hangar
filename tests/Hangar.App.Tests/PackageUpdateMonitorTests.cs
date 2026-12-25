using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.App.Tests;

public sealed class PackageUpdateMonitorTests : AppTestBase
{
    private readonly List<string> _notifications = [];
    private readonly List<ProviderResults<PackageUpdateInfo>> _discovered = [];
    private PackageUpdateMonitor? _monitor;

    private async Task<string[]> CheckAsync(bool userInitiated)
    {
        _monitor ??= new PackageUpdateMonitor(
            Get<PackageOrchestrator>(),
            _discovered.Add,
            (title, message) => _notifications.Add($"{title}|{message}"));
        _notifications.Clear();
        await _monitor.CheckAsync(userInitiated);
        return [.. _notifications];
    }

    private static string Text(string key, params object[] args) => HangarLocalizer.Format(key, args);

    [Fact]
    public async Task ACheckTheUserAskedForAlwaysAnswers()
    {
        string checking = "Hangar|" + Text("Updates.StatusChecking");
        Assert.Equal([checking, "Hangar|" + Text("Updates.StatusUpToDate")], await CheckAsync(userInitiated: true));

        WinGet.Error = "COM is not available";
        Assert.Equal([checking, "Hangar|" + Text("Updates.StatusCheckFailed", "WinGet: COM is not available")], await CheckAsync(userInitiated: true));

        Scoop.Updates = [FakeProvider.Update(PackageProviderKind.Scoop, "jq")];
        Assert.Equal([checking, Text("Updates.StatusIncomplete", 1) + "|jq"], await CheckAsync(userInitiated: true));

        // Asked again: the same list is announced again.
        WinGet.Error = null;
        Assert.Equal([checking, Text("Tray.PkgUpdatesBalloonTitle", 1) + "|jq"], await CheckAsync(userInitiated: true));
    }

    [Fact]
    public async Task ABackgroundCheckSpeaksOnlyAboutNewUpdates()
    {
        Assert.Empty(await CheckAsync(userInitiated: false));

        WinGet.Error = "offline";
        Assert.Empty(await CheckAsync(userInitiated: false));

        WinGet.Error = null;
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A"), FakeProvider.Update(PackageProviderKind.WinGet, "B")];
        Assert.Equal([Text("Tray.PkgUpdatesBalloonTitle", 2) + "|A, B"], await CheckAsync(userInitiated: false));
        Assert.Empty(await CheckAsync(userInitiated: false));

        // The user upgraded B.
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A")];
        Assert.Empty(await CheckAsync(userInitiated: false));

        // One check without WinGet does not make A new again.
        WinGet.Error = "offline";
        Assert.Empty(await CheckAsync(userInitiated: false));
        WinGet.Error = null;
        Assert.Empty(await CheckAsync(userInitiated: false));

        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A") with { AvailableVersion = "3.0" }];
        Assert.Single(await CheckAsync(userInitiated: false));
    }

    [Fact]
    public async Task ReasonsDoNotShowTheProxyPassword()
    {
        WinGet.Error = "http://user:secret@127.0.0.1:7890 refused the connection";

        string text = string.Concat(await CheckAsync(userInitiated: true));

        Assert.Contains("127.0.0.1:7890 refused", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUpdatesPageShowsWhatTheTrayFound() => UiThread.Run(async () =>
    {
        WinGet.Updates = [FakeProvider.Update(PackageProviderKind.WinGet, "A"), FakeProvider.Update(PackageProviderKind.WinGet, "B")];
        Scoop.Updates = [FakeProvider.Update(PackageProviderKind.Scoop, "jq")];
        Portable.UpdateFailures = [new ProviderFailure(PackageProviderKind.Portable, "rate limit exceeded", "ripgrep")];
        var updates = Get<UpdatesViewModel>();
        int badge = 0;
        updates.UpdateCountChanged += count => badge = count;

        await CheckAsync(userInitiated: false);
        updates.ApplyDiscoveredUpdates(Assert.Single(_discovered));

        Assert.Equal(["A", "B", "jq"], updates.Updates.Select(u => u.Info.PackageId));
        Assert.Equal(3, badge);
        Assert.Contains("ripgrep: rate limit exceeded", updates.WarningText, StringComparison.Ordinal);
    });

    [Fact]
    public void AFailedSourceKeepsTheUpdatesItHadFound()
    {
        PackageUpdateInfo[] shown =
        [
            FakeProvider.Update(PackageProviderKind.WinGet, "A"),
            FakeProvider.Update(PackageProviderKind.Scoop, "jq"),
            FakeProvider.Update(PackageProviderKind.Portable, "ripgrep"),
            FakeProvider.Update(PackageProviderKind.Portable, "fd")
        ];
        var scoopUpdate = FakeProvider.Update(PackageProviderKind.Scoop, "git");
        var found = new ProviderResults<PackageUpdateInfo>(
            [scoopUpdate],
            [new ProviderFailure(PackageProviderKind.WinGet, "offline"), new ProviderFailure(PackageProviderKind.Portable, "rate limit exceeded", "ripgrep")]);

        var merged = PackageUpdateMonitor.KeepUnchecked(found, shown);

        // Scoop answered, so jq is up to date; fd was checked, ripgrep was not.
        Assert.Equal([scoopUpdate, shown[0], shown[2]], merged.Items);
        Assert.Equal(found.Failures, merged.Failures);
    }
}
