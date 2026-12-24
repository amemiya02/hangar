using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace Hangar.App.Tests;

/// <summary>Apply asks about the plan it is going to carry out, above all about removals.</summary>
public sealed class MachineStateApplyTests : AppTestBase
{
    private const string PruneEverything = "[settings]\nprune_unmanaged_packages = true\n";

    // Stands in for winget.exe, so that no [[dsc]] block can change this computer.
    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<RehydrationEngine>(sp, "where.exe"));

    private RehydrationViewModel CreatePage(string toml)
    {
        var page = Get<RehydrationViewModel>();
        page.ManifestPath = Path.Combine(TempRoot, "hangar.toml");
        page.ManifestToml = toml;
        return page;
    }

    [Fact]
    public void RemovalsAreNamedAndNothingRunsWithoutAYes() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        WinGet.Install("Vim.Vim");
        var page = CreatePage(PruneEverything);

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Equal("apply:2", Assert.Single(Dialogs.Asked));
        Assert.Contains("Git.Git", Dialogs.LastDetails, StringComparison.Ordinal);
        Assert.Contains("Vim.Vim", Dialogs.LastDetails, StringComparison.Ordinal);
        Assert.Equal(2, page.PlannedActions.Count);
        Assert.Empty(WinGet.UninstallRequests);
    });

    [Fact]
    public void OnlyTheConfirmedPlanIsCarriedOut() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var page = CreatePage(PruneEverything);
        Dialogs.Answer = true;
        Dialogs.OnAsked = () => WinGet.Install("Vim.Vim");

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Equal("Git.Git", Assert.Single(WinGet.UninstallRequests).PackageId);
    });

    [Fact]
    public void WithoutChangesThereIsNothingToConfirm() => UiThread.Run(async () =>
    {
        WinGet.Install("Git.Git");
        var page = CreatePage("[[winget]]\nid = \"Git.Git\"\n");

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Empty(Dialogs.Asked);
        Assert.Equal(HangarLocalizer.Format("Rehydration.StatusDiffConverged", 1), page.StatusText);
    });

    [Fact]
    public void AnEmptyEditorLoadsTheFileOrSaysThatThereIsNone() => UiThread.Run(async () =>
    {
        var page = CreatePage(string.Empty);

        await page.ApplyManifestCommand.ExecuteAsync(null);
        Assert.Equal(HangarLocalizer.Get("Rehydration.StatusEmptyEditor"), page.StatusText);

        await File.WriteAllTextAsync(page.ManifestPath, "[[winget]]\nid = \"Git.Git\"\n");
        await page.ApplyManifestCommand.ExecuteAsync(null);
        Assert.Contains("Git.Git", page.ManifestToml, StringComparison.Ordinal);
        Assert.Equal("apply:0", Assert.Single(Dialogs.Asked));
    });

    [Fact]
    public void RelativeDscFilesAreFoundNextToTheManifest() => UiThread.Run(async () =>
    {
        var page = CreatePage("[[dsc]]\nname = \"base\"\nconfiguration_file = \"base.dsc.yaml\"\n");
        await File.WriteAllTextAsync(Path.Combine(TempRoot, "base.dsc.yaml"), "properties: {}");
        Dialogs.Answer = true;

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Contains("winget configure failed", Assert.Single(page.ExecutionLog), StringComparison.Ordinal);
    });

    [Fact]
    public void WhatIsNotAppliedStaysVisibleAfterwards() => UiThread.Run(async () =>
    {
        Scoop.Error = "bucket is damaged";
        var page = CreatePage("colour = \"red\"\n[[winget]]\nid = \"Git.Git\"\n");
        Dialogs.Answer = true;

        await page.ComputeDiffCommand.ExecuteAsync(null);
        Assert.Contains("colour", page.WarningText, StringComparison.Ordinal);
        Assert.Contains("bucket is damaged", page.WarningText, StringComparison.Ordinal);

        await page.ApplyManifestCommand.ExecuteAsync(null);
        Assert.Single(WinGet.InstallRequests);
        Assert.Contains("colour", page.WarningText, StringComparison.Ordinal);
        Assert.Contains("see the warning", page.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AChangedPersistListIsNotReportedAsApplied() => UiThread.Run(async () =>
    {
        await Repository.UpsertInstalledPackageAsync(FakeProvider.Record(PackageProviderKind.Portable, "tool") with { Source = "github", Id = PackageKey.Create(PackageProviderKind.Portable, "tool", "github"), RepoUrl = "owner/tool" });
        var page = CreatePage("[[portable]]\nid = \"tool\"\nrepo = \"owner/tool\"\npersist = [\"config\"]\n");
        Dialogs.Answer = true;

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Contains("NOT applied", page.WarningText, StringComparison.Ordinal);
        Assert.Contains("see the warning", page.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AnUnreadableProviderIsExplainedWithoutACommandLineHint() => UiThread.Run(async () =>
    {
        WinGet.Error = "COM is not available";
        var page = CreatePage("[[winget]]\nid = \"Git.Git\"\n");

        await page.ApplyManifestCommand.ExecuteAsync(null);

        Assert.Empty(Dialogs.Asked);
        Assert.Contains("WinGet: COM is not available", page.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("--db-only", page.StatusText, StringComparison.Ordinal);
    });
}
