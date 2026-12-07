using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Tests;

public sealed class HangarDatabaseRepositoryTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly HangarPaths _paths;

    public HangarDatabaseRepositoryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-db-test-{Guid.NewGuid():N}");
        _paths = new HangarPaths(_tempRoot);
    }

    [Fact]
    public async Task EnablesWalModeAndForeignKeyCascadeAcrossAllTables()
    {
        await using var db = new HangarDatabase(_paths.DatabasePath);
        await db.InitializeAsync();
        await db.InitializeAsync(); // Idempotent re-initialization

        await using (var conn = await db.OpenConnectionAsync())
        {
            await using var walCmd = conn.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode;";
            string? mode = (await walCmd.ExecuteScalarAsync())?.ToString();
            Assert.Equal("wal", mode, ignoreCase: true);

            await using var fkCmd = conn.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            long fkEnabled = Convert.ToInt64(await fkCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(1L, fkEnabled);
        }

        var repo = new HangarRepository(db);
        string pkgId = PackageKey.Create(PackageProviderKind.Portable, "ripgrep", "github");

        await repo.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = pkgId,
            Provider = PackageProviderKind.Portable,
            PackageId = "ripgrep",
            DisplayName = "ripgrep",
            Source = "github",
            CurrentVersion = "14.1.0",
            RepoUrl = "BurntSushi/ripgrep"
        });

        await repo.RecordVersionAsync(new PackageVersionRecord
        {
            InstalledPackageId = pkgId,
            Version = "14.1.0",
            InstallPath = @"C:\apps\ripgrep\14.1.0",
            Sha256 = "abc123",
            AuthenticodeStatus = AuthenticodeStatus.Trusted,
            AuthenticodePublisher = "CN=BurntSushi",
            MotwCleared = true,
            IsActive = true
        }, markAsActive: true);

        await repo.ReplacePersistMappingsAsync(pkgId,
        [
            new PersistMappingRecord
            {
                InstalledPackageId = pkgId,
                RelativePath = "config",
                PersistTarget = "config",
                LinkKind = PersistLinkKind.Junction
            }
        ]);

        await repo.UpsertShimAsync(new ShimRegistrationRecord
        {
            ShimName = "rg",
            InstalledPackageId = pkgId,
            TargetRelativePath = "rg.exe",
            ShimExePath = _paths.GetShimExePath("rg"),
            ShimManifestPath = _paths.GetShimManifestPath("rg")
        });

        await repo.UpsertETagCacheAsync(new ETagCacheEntry
        {
            CacheKey = "github:BurntSushi/ripgrep:latest",
            ETag = "\"etag-123\"",
            ResponseJson = "{\"tag_name\":\"14.1.1\"}"
        });

        await repo.SetProviderSettingAsync("github", "mirror_prefix", "https://mirror.local/");
        Assert.Equal("https://mirror.local/", await repo.GetProviderSettingAsync("github", "mirror_prefix"));

        var cached = await repo.GetETagCacheAsync("github:BurntSushi/ripgrep:latest");
        Assert.NotNull(cached);
        Assert.Equal("\"etag-123\"", cached.ETag);

        using (var audit = new AuditLogger(_paths, repo))
        {
            await audit.RecordAsync("install", AuditOutcome.Success, PackageProviderKind.Portable, "ripgrep", null, "14.1.0");
        }

        var logs = await repo.GetRecentAuditLogsAsync(10);
        Assert.Single(logs);
        Assert.Equal("install", logs[0].Operation);
        Assert.NotEmpty(Directory.GetFiles(_paths.LogsDirectory, "hangar-*.jsonl"));

        // Deleting parent installed_packages row must cascade-delete child history, persist, and shim rows.
        await repo.DeleteInstalledPackageAsync(pkgId);
        Assert.Empty(await repo.GetVersionHistoryAsync(pkgId));
        Assert.Empty(await repo.GetPersistMappingsAsync(pkgId));
        Assert.Empty(await repo.GetShimsAsync(pkgId));
    }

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
            // Best-effort temp cleanup
        }
    }
}
