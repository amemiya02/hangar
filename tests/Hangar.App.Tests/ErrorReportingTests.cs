using System.ComponentModel;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>An exception that leaves a command closes the app.</summary>
public sealed class ErrorReportingTests : AppTestBase
{
    [Fact]
    public void AnUnusablePortableDirectoryIsRefusedAndNothingChanges() => UiThread.Run(async () =>
    {
        string file = Path.Combine(TempRoot, "file.txt");
        await File.WriteAllTextAsync(file, "x");
        string before = Paths.AppsDirectory;
        var settings = Get<SettingsViewModel>();
        settings.CustomPortableDirInput = Path.Combine(file, "Apps");

        await settings.SavePortableDirectoryCommand.ExecuteAsync(null);

        Assert.Contains("file.txt", settings.StatusText, StringComparison.Ordinal);
        Assert.Equal(before, Paths.AppsDirectory);
        Assert.Null(await Repository.GetProviderSettingAsync(HangarPaths.SettingsProviderKey, HangarPaths.SettingsAppsDirectoryKey));
    });

    [Fact]
    public void ALockedManifestIsReported() => UiThread.Run(async () =>
    {
        var page = Get<RehydrationViewModel>();
        page.ManifestPath = Path.Combine(TempRoot, "hangar.toml");
        await using var locked = new FileStream(page.ManifestPath, FileMode.Create, FileAccess.Write, FileShare.None);

        await page.ComputeDiffCommand.ExecuteAsync(null);

        Assert.StartsWith("TOML parse/diff failed", page.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AScanFolderThatCannotBeReadIsReported() => UiThread.Run(async () =>
    {
        var portable = Get<PortableViewModel>();
        portable.ScanDirectoryPath = "C:\\bad\0name";

        await portable.ScanLocalFoldersCommand.ExecuteAsync(null);

        Assert.NotEmpty(portable.AdoptStatusText);
    });

    [Fact]
    public void ATokenThatCannotBeStoredIsReported() => UiThread.Run(async () =>
    {
        Tokens.Error = new Win32Exception(5, "Access is denied.");
        var settings = Get<SettingsViewModel>();
        settings.GitHubTokenInput = "secret";

        await settings.SaveGitHubTokenCommand.ExecuteAsync(null);

        Assert.Contains("Access is denied.", settings.StatusText, StringComparison.Ordinal);
        Assert.Equal("secret", settings.GitHubTokenInput);
    });

    [Fact]
    public void ErrorsDoNotShowProxyCredentials() => UiThread.Run(async () =>
    {
        Portable.Error = "The proxy tunnel request to proxy 'http://me:pass%20word@proxy.example:8080/' failed with status code '407'.";
        var portable = Get<PortableViewModel>();

        await portable.InspectReleaseCommand.ExecuteAsync(null);

        Assert.Contains("http://proxy.example:8080/", portable.StatusText, StringComparison.Ordinal);
    });
}
