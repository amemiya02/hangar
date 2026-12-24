using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.Cli;

/// <param name="NotCompleted">Failed upgrades and those that wait for the app to be closed.</param>
public sealed record BatchUpgradeSummary(int Upgraded, int NotCompleted, int Pinned);

/// <summary>Upgrades every package that has an update, one after the other.</summary>
public static class BatchUpgrade
{
    /// <param name="options">The request sent for each package; its package id and source are replaced.</param>
    public static async Task<BatchUpgradeSummary> RunAsync(
        PackageOrchestrator orchestrator,
        IReadOnlyList<PackageUpdateInfo> updates,
        PackageUpgradeRequest options,
        TextWriter output,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(output);

        int upgraded = 0;
        int notCompleted = 0;
        foreach (var update in updates.Where(u => !u.IsPinned))
        {
            string message;
            try
            {
                var result = await orchestrator.UpgradeAsync(
                    update.Provider,
                    options with { PackageId = update.PackageId, Source = update.Source },
                    progress,
                    cancellationToken);
                bool completed = result.Succeeded && !result.DeferredSwap;
                upgraded += completed ? 1 : 0;
                notCompleted += completed ? 0 : 1;
                message = result.Message ?? HangarLocalizer.Get(completed ? "Cli.UpgradeDone" : "Cli.UpgradeFailed");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notCompleted++;
                message = ex.Message;
            }

            await output.WriteLineAsync($"{update.Provider}:{update.PackageId}: {message}");
        }

        var summary = new BatchUpgradeSummary(upgraded, notCompleted, updates.Count(u => u.IsPinned));
        await output.WriteLineAsync(HangarLocalizer.Format("Cli.UpgradeAllSummary", summary.Upgraded, summary.NotCompleted, summary.Pinned));
        return summary;
    }
}
