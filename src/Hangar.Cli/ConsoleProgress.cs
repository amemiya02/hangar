using Hangar.Core.Domain;
using Hangar.Core.Orchestration;

namespace Hangar.Cli;

/// <summary>
/// Writes progress lines before Report returns, unlike <see cref="Progress{T}"/>, which posts them to the thread pool
/// and can print them out of order or after the result. Frequent reports are reduced to steps.
/// </summary>
public sealed class ConsoleProgress(TextWriter output) : IProgress<OperationProgress>, IProgress<RehydrationProgress>
{
    private const int PercentStep = 10;
    private const long BytesStep = 10 * 1024 * 1024;

    private readonly Lock _gate = new();
    private string? _stage;
    private string? _lastLine;
    private long _lastStep;

    public void Report(OperationProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            long? step = value.Percentage is { } percentage
                ? (long)(percentage / PercentStep)
                : value.BytesReceived / BytesStep;
            bool isNewStage = !string.Equals(_stage, value.Stage, StringComparison.Ordinal);
            if (!isNewStage && step is not null && step <= _lastStep)
            {
                return;
            }

            _stage = value.Stage;
            _lastStep = step ?? -1;
            Write($"[{value.Stage}] {value.Message}");
        }
    }

    public void Report(RehydrationProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            Write($"[{value.CompletedCount}/{value.TotalCount}] {value.CurrentItem}: {value.StatusMessage}");
        }
    }

    private void Write(string line)
    {
        if (!string.Equals(line, _lastLine, StringComparison.Ordinal))
        {
            _lastLine = line;
            output.WriteLine(line);
        }
    }
}
