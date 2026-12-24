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
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            if (!File.Exists(ManifestPath))
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusEmptyEditor");
                return;
            }

            ManifestToml = await File.ReadAllTextAsync(ManifestPath);
        }

        var manifest = HangarTomlSerializer.Parse(ManifestToml);
        var plan = await Task.Run(() => _rehydrationEngine.PlanAsync(manifest, includeLiveExternalProviders: true));

        PlannedActions.Clear();
        foreach (var action in plan.Actions)
        {
            PlannedActions.Add(action);
        }

        StatusText = plan.HasChanges
            ? HangarLocalizer.Format("Rehydration.StatusDiffChanges", plan.Actions.Count, plan.UnchangedPackageKeys.Count)
            : HangarLocalizer.Format("Rehydration.StatusDiffConverged", plan.UnchangedPackageKeys.Count);
    });

    [RelayCommand]
    private async Task ApplyManifestAsync()
    {
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            return;
        }

        await RunOperationAsync("Rehydration.StatusError", async () =>
        {
            if (!await _dialogService.ConfirmMotwRemovalAsync(HangarLocalizer.Get("Rehydration.ConfirmTarget"), ManifestPath))
            {
                return;
            }

            ProgressPercent = 0;
            ExecutionLog.Clear();
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var progress = new Progress<RehydrationProgress>(p =>
            {
                ProgressPercent = p.TotalCount > 0 ? (double)p.CompletedCount / p.TotalCount * 100.0 : 100.0;
                StatusText = $"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}";
                ExecutionLog.Add($"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}: {p.StatusMessage}");
            });

            var summary = await Task.Run(() => _rehydrationEngine.ApplyAsync(
                manifest,
                confirmedMotwRemoval: true,
                includeLiveExternalProviders: true,
                progress: progress));

            ProgressPercent = 100;
            StatusText = HangarLocalizer.Format(
                "Rehydration.StatusComplete",
                summary.TotalDuration.TotalSeconds,
                summary.SucceededCount,
                summary.FailedCount);
        });
    }
}
