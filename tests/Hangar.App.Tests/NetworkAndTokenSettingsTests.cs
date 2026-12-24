using Hangar.App.ViewModels;
using Hangar.Core.Localization;
using Hangar.Core.Networking;
using Hangar.Core.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Hangar.App.Tests;

/// <summary>Settings saves only values that Hangar can use, and says to which server a token goes.</summary>
public sealed class NetworkAndTokenSettingsTests : AppTestBase
{
    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton(new NetworkOptions { MaxRetries = 0, IgnoredSettings = [NetworkSettings.ProxyUrlKey] });

    private Task<string?> SavedAsync(string key) => Repository.GetProviderSettingAsync(NetworkSettings.ProviderKey, key);

    [Theory]
    [InlineData("127.0.0.1:7890", "")]
    [InlineData("ftp://user:secret@proxy.example.com", "")]
    [InlineData("", "mirror.example.com")]
    [InlineData("http://127.0.0.1:7890", "socks5://mirror.example.com")]
    public void AnUnusableValueIsRefusedAndNothingIsSaved(string proxy, string mirror) => UiThread.Run(async () =>
    {
        var settings = Get<SettingsViewModel>();
        settings.ProxyUrl = proxy;
        settings.MirrorPrefix = mirror;

        await settings.SaveNetworkSettingsCommand.ExecuteAsync(null);

        Assert.True(settings.HasNetworkError);
        Assert.DoesNotContain("secret", settings.NetworkError + settings.StatusText, StringComparison.Ordinal);
        Assert.Null(await SavedAsync(NetworkSettings.ProxyUrlKey));
        Assert.Null(await SavedAsync(NetworkSettings.MirrorPrefixKey));
    });

    [Fact]
    public void SavedValuesAreAnnouncedForTheNextStart() => UiThread.Run(async () =>
    {
        var settings = Get<SettingsViewModel>();
        Assert.Contains("proxy", settings.WarningText, StringComparison.OrdinalIgnoreCase);
        settings.ProxyUrl = " socks5://127.0.0.1:1080 ";
        settings.MirrorPrefix = string.Empty;

        await settings.SaveNetworkSettingsCommand.ExecuteAsync(null);

        Assert.Equal("socks5://127.0.0.1:1080", await SavedAsync(NetworkSettings.ProxyUrlKey));
        Assert.False(settings.HasNetworkError);
        Assert.False(settings.HasWarning);
        Assert.Contains("restart", settings.StatusText, StringComparison.OrdinalIgnoreCase);
    });

    [Theory]
    [InlineData("", CredentialVaultService.GitLabTargetName)]
    [InlineData("gitlab.com", CredentialVaultService.GitLabTargetName)]
    [InlineData(" GitLab.Example.com ", "Hangar:Token:gitlab.example.com")]
    [InlineData("https://gitlab.example.com:8443/group/app", "Hangar:Token:gitlab.example.com")]
    public void AGitLabTokenIsStoredForItsServer(string host, string target) => UiThread.Run(async () =>
    {
        var settings = Get<SettingsViewModel>();
        settings.GitLabHost = host;
        settings.GitLabTokenInput = "secret";

        await settings.SaveGitLabTokenCommand.ExecuteAsync(null);

        Assert.Equal(target, Assert.Single(Tokens.Stored).Key);
        Assert.Contains(target == CredentialVaultService.GitLabTargetName ? "gitlab.com" : "gitlab.example.com", settings.GitLabTokenStatus, StringComparison.Ordinal);
        await settings.DeleteGitLabTokenCommand.ExecuteAsync(null);
        Assert.Empty(Tokens.Stored);
    });

    [Theory]
    [InlineData("github.com")]
    [InlineData("http://gitlab.example.com")]
    [InlineData("not a host")]
    public void ATokenIsNotStoredForAServerThatNeverGetsIt(string host) => UiThread.Run(async () =>
    {
        var settings = Get<SettingsViewModel>();
        settings.GitLabHost = host;
        settings.GitLabTokenInput = "secret";

        await settings.SaveGitLabTokenCommand.ExecuteAsync(null);

        Assert.Empty(Tokens.Stored);
        Assert.Equal("secret", settings.GitLabTokenInput);
        Assert.Equal(HangarLocalizer.Get("Settings.GitLabHostInvalid"), settings.StatusText);
    });
}
