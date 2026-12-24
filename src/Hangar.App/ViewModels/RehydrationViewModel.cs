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
        var manifest = await Task.Run(() => _orchestrator.ExportManifestAsync(includeLiveExternalProviders: true));
        ManifestToml = HangarTomlSerializer.Serialize(manifest);
        await HangarTomlSerializer.WriteFileAsync(ManifestPath, manifest);
        StatusText = HangarLocalizer.Format("Rehydration.StatusExported", ManifestPath);
    });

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

            ManifestToml = await File.ReadAllTextAsync(ManifestPath);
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
