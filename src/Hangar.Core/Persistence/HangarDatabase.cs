using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Hangar.Core.Persistence;

/// <summary>
/// Manages SQLite connections (WAL mode, strict foreign keys, busy timeout)
/// and idempotent transactional schema migrations.
/// </summary>
public sealed class HangarDatabase : IAsyncDisposable, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private bool _initialized;

    public HangarDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);

        string? parent = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
            DefaultTimeout = 30
        };

        _connectionString = builder.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _migrationGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken);

            // Configure persistent WAL mode and optimal durability pragmas.
            await ExecuteNonQueryAsync(conn, null, "PRAGMA journal_mode = WAL;", cancellationToken);
            await ExecuteNonQueryAsync(conn, null, "PRAGMA synchronous = NORMAL;", cancellationToken);
            await ExecuteNonQueryAsync(conn, null, "PRAGMA foreign_keys = ON;", cancellationToken);
            await ExecuteNonQueryAsync(conn, null, "PRAGMA busy_timeout = 15000;", cancellationToken);

            await ExecuteNonQueryAsync(
                conn,
                null,
                """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    applied_at_utc TEXT NOT NULL
                );
                """,
                cancellationToken);

            var applied = await GetAppliedVersionsAsync(conn, cancellationToken);
            var migrations = LoadEmbeddedMigrations();

            foreach (var (version, name, sql) in migrations)
            {
                if (applied.Contains(version))
                {
                    continue;
                }

                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
                try
                {
                    await ExecuteNonQueryAsync(conn, tx, sql, cancellationToken);

                    await using var insertCmd = conn.CreateCommand();
                    insertCmd.Transaction = tx;
                    insertCmd.CommandText =
                        "INSERT INTO schema_migrations (version, name, applied_at_utc) VALUES ($v, $n, $ts);";
                    insertCmd.Parameters.AddWithValue("$v", version);
                    insertCmd.Parameters.AddWithValue("$n", name);
                    insertCmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    await insertCmd.ExecuteNonQueryAsync(cancellationToken);

                    await tx.CommitAsync(cancellationToken);
                }
                catch
                {
                    await tx.RollbackAsync(cancellationToken);
                    throw;
                }
            }

            _initialized = true;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken);
        }

        return await OpenConfiguredConnectionAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenConfiguredConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 15000;";
        await pragmaCmd.ExecuteNonQueryAsync(cancellationToken);

        return connection;
    }

    private static async Task<HashSet<int>> GetAppliedVersionsAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var set = new HashSet<int>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT version FROM schema_migrations;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            set.Add(reader.GetInt32(0));
        }

        return set;
    }

    private static List<(int Version, string Name, string Sql)> LoadEmbeddedMigrations()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var results = new List<(int Version, string Name, string Sql)>();

        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.Contains(".Persistence.Migrations.", StringComparison.OrdinalIgnoreCase) ||
                !resourceName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fileName = resourceName[(resourceName.LastIndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..];
            int underscoreIndex = fileName.IndexOf('_', StringComparison.Ordinal);
            if (underscoreIndex <= 0 || !int.TryParse(fileName[..underscoreIndex], CultureInfo.InvariantCulture, out int version))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' could not be opened.");
            using var reader = new StreamReader(stream);
            string sql = reader.ReadToEnd();
            results.Add((version, fileName, sql));
        }

        results.Sort((a, b) => a.Version.CompareTo(b.Version));
        return results;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public void Dispose()
    {
        _migrationGate.Dispose();
        SqliteConnection.ClearAllPools();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
