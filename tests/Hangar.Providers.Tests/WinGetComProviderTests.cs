using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Providers.WinGet;

namespace Hangar.Providers.Tests;

public sealed class WinGetComProviderTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-winget-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task WinGetComProviderConnectsViaOfficialComApiWithoutCliScraping()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        bool ok = WinGetComFactory.TryCreatePackageManager(out _, out string? comError);
        var provider = new WinGetPackageProvider(repo, audit);
        bool available = await provider.IsAvailableAsync();
        Assert.True(available, $"WinGet COM API failed (TryCreate={ok}): {comError}");

        var installed = await provider.GetInstalledAsync();
        Assert.NotNull(installed);
        Assert.NotEmpty(installed);
        Assert.All(installed, p => Assert.Equal(PackageProviderKind.WinGet, p.Provider));

        // Programs that a source knows are listed under their catalog id.
        Assert.Contains(installed, p => !IsLocalId(p.PackageId));

        var known = installed.First(p => !IsLocalId(p.PackageId));
        var (target, problem) = await provider.ResolveUninstallTargetAsync(known.PackageId);
        Assert.True(target is not null || problem!.Contains("matches", StringComparison.Ordinal), problem);
        if (target is not null)
        {
            Assert.True(IsLocalId(target.LocalId), target.LocalId);
            Assert.Equal(target.LocalId, (await provider.ResolveUninstallTargetAsync(target.LocalId)).Target?.LocalId);
        }

        var (missing, reason) = await provider.ResolveUninstallTargetAsync($"Hangar.Test.{Guid.NewGuid():N}");
        Assert.Null(missing);
        Assert.Contains("not installed", reason, StringComparison.Ordinal);
    }

    private static bool IsLocalId(string id) =>
        id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort
        }
    }
}
