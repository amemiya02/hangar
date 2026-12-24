using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Localization;

namespace Hangar.App.Tests;

/// <summary>What the user types into the Portable form is used or refused, never dropped.</summary>
public sealed class PortableFormTests : AppTestBase
{
    private async Task<PortableViewModel> InspectAsync()
    {
        Dialogs.Answer = true;
        Portable.AssetNames = ["tool-x86_64-pc-windows-msvc.zip", "tool-aarch64-pc-windows-msvc.zip"];
        var portable = Get<PortableViewModel>();
        portable.RepoOrUrl = "owner/tool";
        await portable.InspectReleaseCommand.ExecuteAsync(null);
        return portable;
    }

    private static LocalizedOption Mode(PortableViewModel portable, string value) => portable.MatchModes.Single(m => m.Value == value);

    [Fact]
    public void ARuleTypedInHeuristicModeIsARegularExpression() => UiThread.Run(async () =>
    {
        var portable = await InspectAsync();
        string other = portable.ScoredAssets.Last().Asset.Name;

        portable.CustomRule = other[..10];

        Assert.Equal("Regex", portable.SelectedMatchMode!.Value);
        Assert.Equal(other, portable.ScoredAssets[0].Asset.Name);
        Assert.True(portable.ScoredAssets[0].MatchedByCustomRule);

        await portable.InstallPortableCommand.ExecuteAsync(null);
        var request = Assert.Single(Portable.InstallRequests);
        Assert.Equal((other[..10], AssetMatchMode.Regex), (request.AssetMatchRule, request.AssetMatchMode));

        portable.SelectedMatchMode = Mode(portable, "Heuristic");
        Assert.Empty(portable.CustomRule);
        Assert.DoesNotContain(portable.ScoredAssets, a => a.MatchedByCustomRule);
    });

    [Fact]
    public void AnInvalidRuleIsShownAndNotInstalled() => UiThread.Run(async () =>
    {
        var portable = await InspectAsync();
        string[] ranking = portable.ScoredAssets.Select(a => a.Asset.Name).ToArray();

        portable.SelectedMatchMode = Mode(portable, "Regex");
        portable.CustomRule = "*.zip";
        portable.ReScoreLastReleaseCommand.Execute(null);

        Assert.Contains("Glob", portable.RuleError, StringComparison.Ordinal);
        Assert.Equal(ranking, portable.ScoredAssets.Select(a => a.Asset.Name));

        HangarLocalizer.SetLanguage(HangarLocalizer.ChineseSimplifiedLanguage);
        HangarLocalizer.SetLanguage(HangarLocalizer.EnglishLanguage);

        await portable.InstallPortableCommand.ExecuteAsync(null);
        Assert.Empty(Portable.InstallRequests);
        Assert.Equal(portable.RuleError, portable.StatusText);

        portable.SelectedMatchMode = Mode(portable, "Glob");
        Assert.Empty(portable.RuleError);
        Assert.All(portable.ScoredAssets, a => Assert.True(a.MatchedByCustomRule));
    });

    [Fact]
    public void ARuleThatTakesTooLongIsReported() => UiThread.Run(async () =>
    {
        Portable.AssetNames = [new string('a', 40) + "!.zip"];
        var portable = Get<PortableViewModel>();
        await portable.InspectReleaseCommand.ExecuteAsync(null);

        portable.CustomRule = "^(a+)+$";
        portable.ReScoreLastReleaseCommand.Execute(null);

        Assert.NotEmpty(portable.RuleError);

        // View models follow the static language event for good, so do not slow down the tests that raise it.
        portable.CustomRule = string.Empty;
    });

    [Theory]
    [InlineData("rg.exe")]
    [InlineData("rg=rg.exe, fd")]
    [InlineData("rg=")]
    public void AMalformedShimIsReportedBeforeAnythingIsInstalled(string shims) => UiThread.Run(async () =>
    {
        var portable = await InspectAsync();
        portable.ShimsSpec = shims;

        await portable.InstallPortableCommand.ExecuteAsync(null);

        Assert.Empty(Portable.InstallRequests);
        Assert.Empty(Dialogs.Asked);
        Assert.Contains(shims.Split(',')[^1].Trim(), portable.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AShimForAWindowProgramKeepsItsKind() => UiThread.Run(async () =>
    {
        var portable = await InspectAsync();
        portable.ShimsSpec = "tool=bin/tool.exe:gui";

        await portable.InstallPortableCommand.ExecuteAsync(null);

        var shim = Assert.Single(Assert.Single(Portable.InstallRequests).Shims);
        Assert.Equal(("bin/tool.exe", ShimSubsystem.Gui), (shim.TargetRelativePath, shim.Subsystem));
    });
}
