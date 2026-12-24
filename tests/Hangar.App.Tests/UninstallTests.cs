using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

public sealed class UninstallTests : AppTestBase
{
    [Fact]
    public void NothingIsUninstalledWithoutAYes() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var installed = Get<InstalledViewModel>();
        await installed.RefreshCommand.ExecuteAsync(null);
        string status = installed.StatusText;

        await installed.UninstallCommand.ExecuteAsync(installed.FilteredPackages[0]);

        Assert.Equal("uninstall:Git.Git", Assert.Single(Dialogs.Asked));
        Assert.Contains("silently", Dialogs.LastDetails, StringComparison.Ordinal);
        Assert.Empty(WinGet.UninstallRequests);
        Assert.Equal(status, installed.StatusText);

        Dialogs.Answer = true;
        await installed.UninstallCommand.ExecuteAsync(installed.FilteredPackages[0]);
        Assert.Single(WinGet.UninstallRequests);
        Assert.Empty(installed.FilteredPackages);
    });

    [Fact]
    public void TheQuestionSaysWhatHappensToAPortableApp() => UiThread.Run(async () =>
    {
        var managed = await InstallPortableAsync("managed", versionFolders: true);
        var adopted = await InstallPortableAsync("adopted", versionFolders: false);
        var installed = Get<InstalledViewModel>();

        await installed.UninstallCommand.ExecuteAsync(managed);
        Assert.Contains("2 kept version(s)", Dialogs.LastDetails, StringComparison.Ordinal);

        await installed.UninstallCommand.ExecuteAsync(adopted);
        Assert.Contains($"{adopted.InstallDir} stays", Dialogs.LastDetails, StringComparison.Ordinal);
    });

    [Fact]
    public void TheQuestionDoesNotPromiseToRemoveAppsOfScoop() => UiThread.Run(async () =>
    {
        Scoop.Install("jq");

        await Get<InstalledViewModel>().UninstallCommand.ExecuteAsync(Scoop.Installed["jq"]);

        Assert.Contains("`scoop uninstall jq`", Dialogs.LastDetails, StringComparison.Ordinal);
    });

    private async Task<InstalledPackageRecord> InstallPortableAsync(string id, bool versionFolders)
    {
        string root = Path.Combine(TempRoot, "Tools", id);
        var pkg = FakeProvider.Record(PackageProviderKind.Portable, id, "1.2") with { InstallDir = root };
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

        return pkg;
    }
}
