using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;

namespace Hangar.App.ViewModels;

public sealed partial class RehydrationViewModel : PageViewModel
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly RehydrationEngine _rehydrationEngine;
    private readonly IDialogService _dialogService;
    private string _loadedToml = string.Empty;

    [ObservableProperty] public partial string ManifestPath { get; set; }
    [ObservableProperty] public partial string ManifestToml { get; set; } = string.Empty;
    [ObservableProperty] public partial double ProgressPercent { get; set; }

    public ObservableCollection<RehydrationAction> PlannedActions { get; } = [];
    public ObservableCollection<string> ExecutionLog { get; } = [];

    public RehydrationViewModel(
        PackageOrchestrator orchestrator,
        RehydrationEngine rehydrationEngine,
        HangarPaths paths,
        IDialogService dialogService,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _orchestrator = orchestrator;
        _rehydrationEngine = rehydrationEngine;
        _dialogService = dialogService;
        ManifestPath = paths.DefaultManifestPath;
        StatusText = HangarLocalizer.Get("Rehydration.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy && PlannedActions.Count == 0 && ExecutionLog.Count == 0)
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusInitial");
            }
        };
    }

    [RelayCommand]
    private Task ExportCurrentMachineAsync() => RunAsync("Rehydration.StatusExportFailed", async () =>
    {
        StatusText = HangarLocalizer.Get("Rehydration.StatusExporting");
        WarningText = string.Empty;
        string path = ManifestPath;
        string? oldText = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        var oldManifest = oldText is null ? null : ParseReplaced(path, oldText);
        var export = await Task.Run(() => _orchestrator.ExportManifestDetailedAsync(
            includeLiveExternalProviders: true,
            replacedManifest: oldManifest));

        if (!await ConfirmReplacingAsync(path, oldText, oldManifest, export.Manifest))
        {
            StatusText = HangarLocalizer.Get("Rehydration.StatusExportCancelled");
            return;
        }

        await HangarTomlSerializer.WriteFileAsync(path, export.Manifest);
        await LoadFileAsync(path);

        var warnings = new List<string>();
        if (export.Failures.Count > 0)
        {
            warnings.Add(Describe(export.Failures));
        }

        if (export.LocalOnlyPackages.Count > 0)
        {
            warnings.Add(HangarLocalizer.Format("Cli.ExportLocalOnly", string.Join(", ", export.LocalOnlyPackages.Select(p => p.PackageId))));
        }

        WarningText = string.Join(Environment.NewLine, warnings);
        StatusText = HangarLocalizer.Format("Rehydration.StatusExported", path);
    });

    private static HangarManifest ParseReplaced(string path, string text)
    {
        try
        {
            return HangarTomlSerializer.Parse(text);
        }
        catch (Exception ex)
        {
            throw new FormatException(HangarLocalizer.Format("Rehydration.ManifestUnreadable", path, ex.Message), ex);
        }
    }

    /// <summary>True when the export changes neither the file nor text that exists only in the editor, or the user agrees.</summary>
    private async Task<bool> ConfirmReplacingAsync(string path, string? oldText, HangarManifest? oldManifest, HangarManifest exported)
    {
        // Writing keeps these two parts of the old file.
        string newText = HangarTomlSerializer.Serialize(
            oldManifest is null ? exported : exported with { Settings = oldManifest.Settings, Dsc = oldManifest.Dsc });

        var losses = new List<string>();
        if (oldText is not null && !IsSameText(oldText, newText))
        {
            losses.Add(HangarLocalizer.Get("Dialog.OverwriteFile"));
        }

        if (!string.IsNullOrWhiteSpace(ManifestToml) &&
            !IsSameText(ManifestToml, _loadedToml) &&
            !IsSameText(ManifestToml, oldText ?? string.Empty) &&
            !IsSameText(ManifestToml, newText))
        {
            losses.Add(HangarLocalizer.Get("Dialog.OverwriteEditor"));
        }

        return losses.Count == 0 ||
            await _dialogService.ConfirmOverwriteAsync(path, string.Join(Environment.NewLine + Environment.NewLine, losses));
    }

    private async Task LoadFileAsync(string path)
    {
        _loadedToml = await File.ReadAllTextAsync(path);
        ManifestToml = _loadedToml;
    }

    // The text box uses its own line breaks.
    private static bool IsSameText(string left, string right) =>
        string.Equals(left.ReplaceLineEndings(), right.ReplaceLineEndings(), StringComparison.Ordinal);

    [RelayCommand]
    private Task ComputeDiffAsync() => RunAsync("Rehydration.StatusDiffFailed", async () =>
    {
        if (await ReadManifestAsync() is { } manifest)
        {
            await PlanAsync(manifest);
        }
    });

    [RelayCommand]
    private Task ApplyManifestAsync() => RunOperationAsync("Rehydration.StatusError", async () =>
    {
        if (await ReadManifestAsync() is not { } manifest)
        {
            return;
        }

        var plan = await PlanAsync(manifest);
        if (!plan.HasChanges ||
            !await _dialogService.ConfirmApplyPlanAsync(DescribeChanges(plan), plan.Actions.Count(a => a.Kind == RehydrationActionKind.Remove)))
        {
            return;
        }

        ProgressPercent = 0;
        ExecutionLog.Clear();
        var progress = new Progress<RehydrationProgress>(p =>
        {
            ProgressPercent = p.TotalCount > 0 ? (double)p.CompletedCount / p.TotalCount * 100.0 : 100.0;
            StatusText = $"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}";
            ExecutionLog.Add($"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}: {p.StatusMessage}");
        });

        var summary = await Task.Run(() => _rehydrationEngine.ApplyPlanAsync(
            manifest,
            plan,
            confirmedMotwRemoval: true,
            progress: progress));

        foreach (var action in summary.Results.Where(r => r.Succeeded).Select(r => r.Action))
        {
            bool isRemoved = action.Kind == RehydrationActionKind.Remove;
            Operations.ReportChange(isRemoved || action.TargetVersion is not null
                ? new PackageChange(action.Provider, action.PackageId, isRemoved ? null : action.TargetVersion)
                : null);
        }

        ProgressPercent = 100;
        StatusText = HangarLocalizer.Format(
            HasWarning ? "Rehydration.StatusCompleteWithWarning" : "Rehydration.StatusComplete",
            summary.TotalDuration.TotalSeconds,
            summary.SucceededCount,
            summary.FailedCount);
    });

    /// <summary>The manifest in the editor, or in the file when the editor is empty; null when there is neither.</summary>
    private async Task<HangarManifest?> ReadManifestAsync()
    {
        WarningText = string.Empty;
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            if (!File.Exists(ManifestPath))
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusEmptyEditor");
                return null;
            }

            await LoadFileAsync(ManifestPath);
        }

        return HangarTomlSerializer.Parse(ManifestToml) with
        {
            BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(ManifestPath))
        };
    }

    private async Task<RehydrationPlan> PlanAsync(HangarManifest manifest)
    {
        PlannedActions.Clear();
        var plan = await Task.Run(() => _rehydrationEngine.PlanAsync(manifest, includeLiveExternalProviders: true));
        foreach (var action in plan.Actions)
        {
            PlannedActions.Add(action);
        }

        IEnumerable<string> warnings = plan.Warnings;
        if (manifest.UnknownKeys.Count > 0)
        {
            warnings = warnings.Prepend(HangarLocalizer.Format("Cli.ManifestUnknownKeys", string.Join(", ", manifest.UnknownKeys)));
        }

        WarningText = string.Join(Environment.NewLine, warnings);
        StatusText = plan.HasChanges
            ? HangarLocalizer.Format("Rehydration.StatusDiffChanges", plan.Actions.Count, plan.UnchangedPackageKeys.Count)
            : HangarLocalizer.Format("Rehydration.StatusDiffConverged", plan.UnchangedPackageKeys.Count);
        return plan;
    }

    private static string DescribeChanges(RehydrationPlan plan)
    {
        var lines = new List<string>();
        AddCount(RehydrationActionKind.Install, "Dialog.ApplyInstall");
        AddCount(RehydrationActionKind.ChangeVersion, "Dialog.ApplyChangeVersion");
        AddCount(RehydrationActionKind.SyncPortableMetadata, "Dialog.ApplySync");
        AddCount(RehydrationActionKind.ApplyDsc, "Dialog.ApplyDsc");
        AddCount(RehydrationActionKind.Remove, "Dialog.ApplyRemove");
        lines.AddRange(plan.Actions
            .Where(a => a.Kind == RehydrationActionKind.Remove)
            .Select(a => $"• {a.PackageId} ({a.Provider})"));

        if (plan.Actions.Any(a => a.Kind is RehydrationActionKind.Install or RehydrationActionKind.ChangeVersion))
        {
            lines.Add(string.Empty);
            lines.Add(HangarLocalizer.Get("Dialog.ApplyVerification"));
        }

        return string.Join(Environment.NewLine, lines);

        void AddCount(RehydrationActionKind kind, string key)
        {
            int count = plan.Actions.Count(a => a.Kind == kind);
            if (count > 0)
            {
                lines.Add(HangarLocalizer.Format(key, count));
            }
        }
    }
}
