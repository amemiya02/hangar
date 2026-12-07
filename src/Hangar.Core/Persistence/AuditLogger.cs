using System.Text.Json;
using Hangar.Core.Domain;
using Serilog;
using Serilog.Formatting.Compact;

namespace Hangar.Core.Persistence;

/// <summary>
/// Dual observability sink: writes rotating structured compact-JSON logs via Serilog
/// and records transactional audit trails into SQLite audit_logs.
/// </summary>
public sealed class AuditLogger : IDisposable
{
    private readonly HangarRepository _repository;
    private readonly Serilog.Core.Logger _logger;

    public AuditLogger(HangarPaths paths, HangarRepository repository)
    {
        _repository = repository;
        paths.EnsureDirectoriesExist();

        string logPath = Path.Combine(paths.LogsDirectory, "hangar-.jsonl");
        _logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.WithProperty("Application", "Hangar")
            .WriteTo.File(
                formatter: new CompactJsonFormatter(),
                path: logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                fileSizeLimitBytes: 25 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true)
            .CreateLogger();
    }

    public ILogger Logger => _logger;

    public async Task RecordAsync(
        string operation,
        AuditOutcome outcome,
        PackageProviderKind? provider = null,
        string? packageId = null,
        string? fromVersion = null,
        string? toVersion = null,
        Dictionary<string, string>? details = null,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        string? detailsJson = details is { Count: > 0 }
            ? JsonSerializer.Serialize(details, HangarJsonContext.Default.DictionaryStringString)
            : null;

        var record = new AuditLogRecord
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Operation = operation,
            Provider = provider?.ToDbValue(),
            PackageId = packageId,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            Outcome = outcome,
            DetailsJson = detailsJson,
            ErrorMessage = errorMessage
        };

        if (outcome is AuditOutcome.Failed or AuditOutcome.Aborted)
        {
            _logger.Warning(
                "Hangar audit {Operation} {Outcome} provider={Provider} package={PackageId} from={FromVersion} to={ToVersion} error={Error}",
                operation, outcome, record.Provider, packageId, fromVersion, toVersion, errorMessage);
        }
        else
        {
            _logger.Information(
                "Hangar audit {Operation} {Outcome} provider={Provider} package={PackageId} from={FromVersion} to={ToVersion}",
                operation, outcome, record.Provider, packageId, fromVersion, toVersion);
        }

        await _repository.AppendAuditLogAsync(record, cancellationToken);
    }

    public void Dispose() => _logger.Dispose();
}
