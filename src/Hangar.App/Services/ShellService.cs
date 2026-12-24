using Hangar.App.ViewModels;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.App.Services;

public sealed class ShellService : IShellService
{
    public bool IsElevated => PrivilegeService.IsCurrentProcessElevated();

    public ElevationLaunchResult? RestartAsAdministrator(string pageTag, bool autoUpgradeWinGet) =>
        App.MainWindowInstance?.TryRestartAsAdministrator(pageTag, autoUpgradeWinGet);

    public void RestartForSelfUpdate() => App.MainWindowInstance?.RequestRestartForSelfUpdate();

    public bool EnsureShimsInUserPath() => UserPathManager.EnsureShimsDirectoryInUserPath();
}

public sealed class CredentialTokenStore(CredentialVaultService vault) : ITokenStore
{
    public bool Contains(string targetName) => vault.HasSecret(targetName);

    public void Store(string targetName, string token) => vault.StoreSecret(targetName, token);

    public void Delete(string targetName) => vault.DeleteSecret(targetName);
}
