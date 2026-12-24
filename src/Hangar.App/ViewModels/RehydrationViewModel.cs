using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.App.ViewModels;

public sealed partial class RehydrationViewModel : ObservableObject
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly RehydrationEngine _rehydrationEngine;
    private readonly DialogService _dialogService;

    [ObservableProperty] public partial string ManifestPath { get; set; }
    [ObservableProperty] public partial string ManifestToml { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public ObservableCollection<RehydrationAction> PlannedActions { get; } = [];
    public ObservableCollection<string> ExecutionLog { get; } = [];

    public RehydrationViewModel(
        PackageOrchestrator orchestrator,
        RehydrationEngine rehydrationEngine,
        HangarPaths paths,
        DialogService dialogService)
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
    private async Task ExportCurrentMachineAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = HangarLocalizer.Get("Rehydration.StatusExporting");
        try
        {
            var manifest = await _orchestrator.ExportManifestAsync(includeLiveExternalProviders: true, cancellationToken: cancellationToken);
            ManifestToml = HangarTomlSerializer.Serialize(manifest);
            await HangarTomlSerializer.WriteFileAsync(ManifestPath, manifest, cancellationToken);
            StatusText = HangarLocalizer.Format("Rehydration.StatusExported", ManifestPath);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusExportFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ComputeDiffAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            if (File.Exists(ManifestPath))
            {
                ManifestToml = await File.ReadAllTextAsync(ManifestPath, cancellationToken);
            }
            else
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusEmptyEditor");
                return;
            }
        }

        IsBusy = true;
        try
        {
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var plan = await _rehydrationEngine.PlanAsync(manifest, includeLiveExternalProviders: true, cancellationToken);

            PlannedActions.Clear();
            foreach (var action in plan.Actions)
            {
                PlannedActions.Add(action);
            }

            StatusText = plan.HasChanges
                ? HangarLocalizer.Format("Rehydration.StatusDiffChanges", plan.Actions.Count, plan.UnchangedPackageKeys.Count)
                : HangarLocalizer.Format("Rehydration.StatusDiffConverged", plan.UnchangedPackageKeys.Count);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusDiffFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyManifestAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            return;
        }

        bool confirmed = await _dialogService.ConfirmMotwRemovalAsync(
            HangarLocalizer.Get("Rehydration.ConfirmTarget"),
            ManifestPath);
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        ProgressPercent = 0;
        ExecutionLog.Clear();
        try
        {
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var progress = new Progress<RehydrationProgress>(p =>
            {
                ProgressPercent = p.TotalCount > 0 ? (double)p.CompletedCount / p.TotalCount * 100.0 : 100.0;
                StatusText = $"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}";
                ExecutionLog.Add($"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}: {p.StatusMessage}");
            });

            var summary = await _rehydrationEngine.ApplyAsync(
                manifest,
                confirmedMotwRemoval: true,
                includeLiveExternalProviders: true,
                progress: progress,
                cancellationToken: cancellationToken);

            ProgressPercent = 100;
            StatusText = HangarLocalizer.Format(
                "Rehydration.StatusComplete",
                summary.TotalDuration.TotalSeconds,
                summary.SucceededCount,
                summary.FailedCount);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusError", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
