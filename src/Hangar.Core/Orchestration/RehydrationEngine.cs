using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Core.Orchestration;

public sealed record RehydrationItemResult(
    RehydrationAction Action,
    bool Succeeded,
    int Attempts,
    TimeSpan Duration,
    string Message);

public sealed record RehydrationProgress(
    int CompletedCount,
    int TotalCount,
    string CurrentItem,
    string StatusMessage);

public sealed record RehydrationSummary(
    RehydrationPlan Plan,
    IReadOnlyList<RehydrationItemResult> Results,
    TimeSpan TotalDuration)
{
    public int SucceededCount => Results.Count(r => r.Succeeded);
    public int FailedCount => Results.Count(r => !r.Succeeded);
    public bool AllSucceeded => FailedCount == 0;
}

/// <summary>
/// Concurrent, idempotent hangar.toml rehydration orchestrator:
/// - Computes Desired State (hangar.toml) - Actual State (SQLite + Live Providers)
/// - Executes installs/upgrades/metadata syncs with bounded parallelism &amp; exponential-backoff retries
/// - Optionally delegates OS-level [[dsc]] blocks to `winget configure`
/// </summary>
public sealed class RehydrationEngine(
    PackageOrchestrator orchestrator,
    MachineStateDiffEngine diffEngine,
    HangarPaths paths,
    HangarRepository repository,
    AuditLogger auditLogger,
    ShimManager shimManager,
    ShellLinkService shellLinkService,
    string wingetExecutable = "winget.exe")
{
    public async Task<RehydrationPlan> PlanAsync(
        HangarManifest desired,
        bool includeLiveExternalProviders = true,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await orchestrator.CaptureMachineStateSnapshotAsync(includeLiveExternalProviders, cancellationToken);
        PackageOrchestrator.ThrowIfIncomplete(snapshot.Failures.Where(f => desired.Declares(f.Provider)));

        var plan = diffEngine.ComputeDiff(desired, snapshot);
        return plan with
        {
            Warnings = [.. snapshot.Failures.Select(f => $"{f.Provider} packages were not compared: {f.Message}"), .. plan.Warnings]
        };
    }

    public async Task<RehydrationSummary> ApplyAsync(
        HangarManifest desired,
        bool confirmedMotwRemoval = false,
        bool includeLiveExternalProviders = true,
        int maxRetries = 2,
        IProgress<RehydrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desired);
        var plan = await PlanAsync(desired, includeLiveExternalProviders, cancellationToken);
        return await ApplyPlanAsync(desired, plan, confirmedMotwRemoval, maxRetries, progress, cancellationToken);
    }

    /// <summary>Carries out exactly the actions of <paramref name="plan"/>, which the user has seen and confirmed.</summary>
    public async Task<RehydrationSummary> ApplyPlanAsync(
        HangarManifest desired,
        RehydrationPlan plan,
        bool confirmedMotwRemoval = false,
        int maxRetries = 2,
        IProgress<RehydrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(plan);
        var totalSw = Stopwatch.StartNew();
        if (desired.UnknownKeys.Count > 0)
        {
            progress?.Report(new RehydrationProgress(
                0,
                plan.Actions.Count,
                "hangar.toml",
                $"Ignored unknown keys: {string.Join(", ", desired.UnknownKeys)}"));
        }

        if (!plan.HasChanges)
        {
            await auditLogger.RecordAsync(
                "rehydrate",
                AuditOutcome.Success,
                details: new Dictionary<string, string> { ["actions"] = "0", ["status"] = "already_converged" },
                cancellationToken: cancellationToken);
            return new RehydrationSummary(plan, [], totalSw.Elapsed);
        }

        int maxConcurrency = Math.Clamp(desired.Settings.MaxConcurrency, 1, 16);
        var results = new ConcurrentBag<RehydrationItemResult>();
        int completed = 0;
        int total = plan.Actions.Count;

        // Partition package actions (parallelizable with bounded concurrency) vs DSC actions (sequential at end).
        var packageActions = plan.Actions.Where(a => a.Kind != RehydrationActionKind.ApplyDsc).ToList();
        var dscActions = plan.Actions.Where(a => a.Kind == RehydrationActionKind.ApplyDsc).ToList();

        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = packageActions.Select(async action =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var itemResult = await ExecuteActionWithRetryAsync(
                    action,
                    desired,
                    confirmedMotwRemoval,
                    maxRetries,
                    cancellationToken);
                results.Add(itemResult);

                int done = Interlocked.Increment(ref completed);
                progress?.Report(new RehydrationProgress(
                    done,
                    total,
                    $"{action.Provider}:{action.PackageId}",
                    itemResult.Message));
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        // Execute OS-level DSC blocks sequentially after packages are installed.
        foreach (var dscAction in dscActions)
        {
            var itemResult = await ExecuteActionWithRetryAsync(
                dscAction,
                desired,
                confirmedMotwRemoval,
                maxRetries: 1,
                cancellationToken);
            results.Add(itemResult);

            int done = Interlocked.Increment(ref completed);
            progress?.Report(new RehydrationProgress(
                done,
                total,
                $"dsc:{dscAction.PackageId}",
                itemResult.Message));
        }

        totalSw.Stop();
        var orderedResults = results
            .OrderBy(r => r.Action.Provider)
            .ThenBy(r => r.Action.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var summary = new RehydrationSummary(plan, orderedResults, totalSw.Elapsed);

        await auditLogger.RecordAsync(
            "rehydrate",
            summary.AllSucceeded ? AuditOutcome.Success : AuditOutcome.Failed,
            details: new Dictionary<string, string>
            {
                ["total"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["succeeded"] = summary.SucceededCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["failed"] = summary.FailedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
            },
            errorMessage: summary.AllSucceeded
                ? null
                : string.Join("; ", orderedResults.Where(r => !r.Succeeded).Select(r => $"{r.Action.PackageId}: {r.Message}")),
            cancellationToken: cancellationToken);

        return summary;
    }

    private async Task<RehydrationItemResult> ExecuteActionWithRetryAsync(
        RehydrationAction action,
        HangarManifest desired,
        bool confirmedMotwRemoval,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        int maxAttempts = Math.Max(1, maxRetries + 1);
        string lastMessage = string.Empty;
        bool isPermanent = false;
        int attempt = 0;

        while (attempt < maxAttempts && !isPermanent)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1)), cancellationToken);
            }

            attempt++;
            try
            {
                var outcome = await ExecuteSingleActionAsync(action, desired, confirmedMotwRemoval, cancellationToken);
                if (outcome.Succeeded && IsOtherVersionThanPinned(action, outcome.Version))
                {
                    lastMessage = $"hangar.toml pins version {action.TargetVersion}, but {outcome.Version} was installed.";
                    isPermanent = true;
                }
                else if (outcome.Succeeded)
                {
                    sw.Stop();
                    return new RehydrationItemResult(action, true, attempt, sw.Elapsed, outcome.Message ?? "Succeeded.");
                }
                else
                {
                    lastMessage = outcome.Message ?? "Operation returned failure.";
                    isPermanent = outcome.IsPermanentFailure;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // Not requested by the caller: typically an HttpClient timeout, so it fails this item only.
                lastMessage = $"Operation timed out or was aborted: {ex.Message}";
            }
            catch (Exception ex)
            {
                lastMessage = ex.Message;
                isPermanent = ex is DownloadException { IsTransient: false };
            }
        }

        sw.Stop();
        return new RehydrationItemResult(action, false, attempt, sw.Elapsed, lastMessage);
    }

    private static bool IsOtherVersionThanPinned(RehydrationAction action, string? installedVersion) =>
        action.Kind is RehydrationActionKind.Install or RehydrationActionKind.ChangeVersion &&
        !string.IsNullOrWhiteSpace(action.TargetVersion) &&
        !string.IsNullOrWhiteSpace(installedVersion) &&
        !MachineStateDiffEngine.VersionsEqual(action.TargetVersion, installedVersion);

    private async Task<PackageOperationResult> ExecuteSingleActionAsync(
        RehydrationAction action,
        HangarManifest desired,
        bool confirmedMotwRemoval,
        CancellationToken cancellationToken)
    {
        var settings = desired.Settings;
        switch (action.Kind)
        {
            case RehydrationActionKind.Install:
                return await ExecuteInstallAsync(action, settings, confirmedMotwRemoval, cancellationToken);

            case RehydrationActionKind.ChangeVersion:
                if (action.Provider == PackageProviderKind.Portable && action.PortableSpec is not null)
                {
                    return await ExecuteInstallAsync(action, settings, confirmedMotwRemoval, cancellationToken);
                }

                return await orchestrator.UpgradeAsync(
                    action.Provider,
                    new PackageUpgradeRequest
                    {
                        PackageId = action.PackageId,
                        Source = action.Source,
                        TargetVersion = action.TargetVersion,
                        RunDefenderScan = settings.RunDefenderScan,
                        RequireChecksumVerification = settings.RequireChecksumVerification,
                        ConfirmedMotwRemoval = confirmedMotwRemoval
                    },
                    cancellationToken: cancellationToken);

            case RehydrationActionKind.SyncPortableMetadata:
                return await SyncPortableMetadataAsync(action, cancellationToken);

            case RehydrationActionKind.Remove:
                return await orchestrator.UninstallAsync(
                    action.Provider,
                    new PackageUninstallRequest
                    {
                        PackageId = action.PackageId,
                        Source = action.Source,
                        PurgePersistData = false
                    },
                    cancellationToken: cancellationToken);

            case RehydrationActionKind.ApplyDsc:
                return await ExecuteWinGetConfigureAsync(action.DscSpec!, desired.BaseDirectory, cancellationToken);

            default:
                return new PackageOperationResult(false, action.PackageId, action.Provider, Message: $"Unsupported action kind '{action.Kind}'.");
        }
    }

    private Task<PackageOperationResult> ExecuteInstallAsync(
        RehydrationAction action,
        HangarManifestSettings settings,
        bool confirmedMotwRemoval,
        CancellationToken cancellationToken)
    {
        PackageInstallRequest request = action.Provider switch
        {
            PackageProviderKind.WinGet => new PackageInstallRequest
            {
                PackageId = action.WinGetSpec!.Id,
                Source = action.WinGetSpec.Source,
                Version = action.WinGetSpec.Version,
                Scope = action.WinGetSpec.Scope,
                CustomArgs = action.WinGetSpec.CustomArgs,
                OverrideArgs = action.WinGetSpec.OverrideArgs,
                RunDefenderScan = settings.RunDefenderScan,
                RequireChecksumVerification = settings.RequireChecksumVerification,
                ConfirmedMotwRemoval = confirmedMotwRemoval
            },
            PackageProviderKind.Scoop => new PackageInstallRequest
            {
                PackageId = action.ScoopSpec!.Name,
                Source = action.ScoopSpec.Bucket,
                Version = action.ScoopSpec.Version,
                RunDefenderScan = settings.RunDefenderScan,
                RequireChecksumVerification = settings.RequireChecksumVerification,
                ConfirmedMotwRemoval = confirmedMotwRemoval
            },
            PackageProviderKind.Portable => new PackageInstallRequest
            {
                PackageId = action.PortableSpec!.Id,
                Source = action.PortableSpec.Source,
                RepoUrl = action.PortableSpec.Repo,
                Version = action.PortableSpec.Version,
                AssetMatchRule = action.PortableSpec.AssetMatch,
                AssetMatchMode = action.PortableSpec.AssetMatchMode,
                StripRoot = action.PortableSpec.StripRoot,
                Shims = action.PortableSpec.Shims,
                PersistPaths = action.PortableSpec.Persist,
                Shortcuts = action.PortableSpec.Shortcuts,
                RunDefenderScan = settings.RunDefenderScan,
                RequireChecksumVerification = settings.RequireChecksumVerification,
                ConfirmedMotwRemoval = confirmedMotwRemoval
            },
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        return orchestrator.InstallAsync(action.Provider, request, cancellationToken: cancellationToken);
    }

    private async Task<PackageOperationResult> SyncPortableMetadataAsync(
        RehydrationAction action,
        CancellationToken cancellationToken)
    {
        PortableManifestPackage spec = action.PortableSpec!;
        string sanitizedId = PackageKey.SanitizePortableAppId(spec.Id);
        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, sanitizedId, spec.Source);
        var pkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken)
                  ?? (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
                  .FirstOrDefault(p => string.Equals(p.PackageId, sanitizedId, StringComparison.OrdinalIgnoreCase));

        if (pkg is null)
        {
            return new PackageOperationResult(false, spec.Id, PackageProviderKind.Portable, Message: "Cannot sync metadata: portable package not installed.");
        }

        await repository.UpsertInstalledPackageAsync(pkg with
        {
            AssetMatchRule = spec.AssetMatch,
            AssetMatchMode = spec.AssetMatchMode,
            StripRoot = spec.StripRoot ?? pkg.StripRoot,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

        var history = await repository.GetVersionHistoryAsync(pkg.Id, cancellationToken);
        string? adoptedFolder = PackageOrchestrator.IsAdopted(pkg, history) ? pkg.InstallDir : null;
        await shimManager.RemoveShimsForPackageAsync(pkg.Id, cancellationToken);
        foreach (var shim in spec.Shims)
        {
            await shimManager.CreateOrUpdateShimAsync(pkg.Id, sanitizedId, shim, adoptedFolder, cancellationToken);
        }

        var existingShortcuts = await repository.GetShortcutsAsync(pkg.Id, cancellationToken);
        foreach (var oldSc in existingShortcuts)
        {
            shellLinkService.RemoveShortcut(oldSc.ShortcutPath);
            await repository.DeleteShortcutAsync(oldSc.ShortcutPath, cancellationToken);
        }

        string baseDirectory = adoptedFolder ?? paths.GetAppCurrentJunction(sanitizedId);
        foreach (var sc in spec.Shortcuts)
        {
            string target = Path.Combine(baseDirectory, sc.TargetRelativePath.Replace('/', '\\').TrimStart('\\'));
            string? icon = string.IsNullOrWhiteSpace(sc.IconRelativePath)
                ? null
                : Path.Combine(baseDirectory, sc.IconRelativePath.Replace('/', '\\').TrimStart('\\'));
            string lnkPath = shellLinkService.CreateShortcut(
                sc.Name,
                target,
                sc.Arguments,
                baseDirectory,
                icon,
                $"{pkg.DisplayName} (managed by Hangar)");
            await repository.UpsertShortcutAsync(new ShortcutRegistrationRecord
            {
                InstalledPackageId = pkg.Id,
                ShortcutName = sc.Name,
                ShortcutPath = lnkPath,
                TargetRelativePath = sc.TargetRelativePath,
                Arguments = sc.Arguments,
                IconRelativePath = sc.IconRelativePath
            }, cancellationToken);
        }

        string message = "Synchronized shims, shortcuts, and match rules.";
        return new PackageOperationResult(
            true,
            spec.Id,
            PackageProviderKind.Portable,
            pkg.CurrentVersion,
            action.Warning is null ? message : $"{message} {action.Warning}");
    }

    /// <summary>Adopted apps run from their own folder and have no "current" junction; the runtime records that folder as install path.</summary>
    private async Task<PackageOperationResult> ExecuteWinGetConfigureAsync(
        DscConfigurationEntry dsc,
        string? manifestDirectory,
        CancellationToken cancellationToken)
    {
        string configurationFile = Path.GetFullPath(dsc.ConfigurationFile, manifestDirectory ?? Environment.CurrentDirectory);
        if (!File.Exists(configurationFile))
        {
            configurationFile = Path.GetFullPath(dsc.ConfigurationFile);
        }

        if (!File.Exists(configurationFile))
        {
            return new PackageOperationResult(false, dsc.Name, PackageProviderKind.WinGet, Message: $"DSC configuration file not found: '{dsc.ConfigurationFile}'.");
        }

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = wingetExecutable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.StartInfo.ArgumentList.Add("configure");
        proc.StartInfo.ArgumentList.Add("--file");
        proc.StartInfo.ArgumentList.Add(configurationFile);
        proc.StartInfo.ArgumentList.Add("--disable-interactivity");
        if (dsc.AcceptAgreements)
        {
            proc.StartInfo.ArgumentList.Add("--accept-configuration-agreements");
        }

        proc.Start();
        string stdout;
        string stderr;
        try
        {
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            stdout = (await stdoutTask).Trim();
            stderr = (await stderrTask).Trim();
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is Win32Exception or AggregateException or InvalidOperationException)
            {
                // Already exiting, or an elevated child this process may not stop.
            }

            throw;
        }

        // Diagnostics can be on either stream; keep only the end of a long stdout for the message and audit log.
        string detail = stderr.Length > 0 ? stderr : stdout[Math.Max(0, stdout.Length - 2000)..];
        return proc.ExitCode == 0
            ? new PackageOperationResult(true, dsc.Name, PackageProviderKind.WinGet, Message: $"Applied DSC configuration '{dsc.Name}'.")
            : new PackageOperationResult(false, dsc.Name, PackageProviderKind.WinGet, Message: $"winget configure failed (exit {proc.ExitCode}): {detail}");
    }
}
