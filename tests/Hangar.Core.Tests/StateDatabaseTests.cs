using System.Diagnostics;
using System.Globalization;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace Hangar.Core.Tests;

public sealed class StateDatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"hangar-state-db-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task ReaderSeesThePreviousSnapshotWhileAnotherConnectionIsWriting()
    {
        await using var db = new HangarDatabase(Path.Combine(_dir, "hangar.db"));
        var repo = new HangarRepository(db);
        await repo.UpsertInstalledPackageAsync(Package("before"));

        await using var writer = await db.OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await writer.BeginTransactionAsync();
        await using var update = writer.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE installed_packages SET current_version = 'uncommitted';";
        Assert.Equal(1, await update.ExecuteNonQueryAsync());

        var sw = Stopwatch.StartNew();
        var packages = await repo.GetInstalledPackagesAsync();

        Assert.Equal("before", Assert.Single(packages).CurrentVersion);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Read waited {sw.Elapsed} for the writer.");
    }

    [Fact]
    public async Task EveryConnectionUsesNormalSynchronousMode()
    {
        await using var db = new HangarDatabase(Path.Combine(_dir, "hangar.db"));
        await using var first = await db.OpenConnectionAsync();
        await using var second = await db.OpenConnectionAsync();

        Assert.Equal((1L, 1L), (await ScalarAsync(first, "PRAGMA synchronous;"), await ScalarAsync(second, "PRAGMA synchronous;")));
    }

    [Fact]
    public async Task ConcurrentFirstRunsApplyEachMigrationOnce()
    {
        for (int round = 0; round < 10; round++)
        {
            string path = Path.Combine(_dir, $"race-{round}.db");
            var databases = Enumerable.Range(0, 8).Select(_ => new HangarDatabase(path)).ToArray();
            using var start = new Barrier(databases.Length);

            await Task.WhenAll(databases.Select(db => Task.Factory.StartNew(
                () =>
                {
                    start.SignalAndWait();
                    return db.InitializeAsync();
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap()));

            await using (var conn = await databases[0].OpenConnectionAsync())
            {
                Assert.Equal(1L, await ScalarAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 1;"));
            }

            foreach (var db in databases)
            {
                await db.DisposeAsync();
            }
        }
    }

    private static async Task<long> ScalarAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static InstalledPackageRecord Package(string version) => new()
    {
        Id = PackageKey.Create(PackageProviderKind.Portable, "fd", "github"),
        Provider = PackageProviderKind.Portable,
        PackageId = "fd",
        DisplayName = "fd",
        Source = "github",
        CurrentVersion = version
    };

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }
}
