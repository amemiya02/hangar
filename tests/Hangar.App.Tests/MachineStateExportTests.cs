using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>An export replaces a manifest or unsaved text only after a yes.</summary>
public sealed class MachineStateExportTests : AppTestBase
{
    private const string Curated = "# my machine\n[settings]\nmax_concurrency = 2\n\n[[dsc]]\nname = \"base\"\nconfiguration_file = \"base.yaml\"\n";

    private RehydrationViewModel CreatePage()
    {
        WinGet.Install("Git.Git");
        var page = Get<RehydrationViewModel>();
        page.ManifestPath = Path.Combine(TempRoot, "hangar.toml");
        return page;
    }

    [Fact]
    public void AnExistingManifestIsReplacedOnlyAfterAYes() => UiThread.Run(async () =>
    {
        var page = CreatePage();
        await File.WriteAllTextAsync(page.ManifestPath, Curated);
        page.ManifestToml = Curated;

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        Assert.Equal($"overwrite:{page.ManifestPath}", Assert.Single(Dialogs.Asked));
        Assert.Equal(Curated, await File.ReadAllTextAsync(page.ManifestPath));
        Assert.Equal(Curated, page.ManifestToml);

        Dialogs.Answer = true;
        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        string written = await File.ReadAllTextAsync(page.ManifestPath);
        Assert.Contains("Git.Git", written, StringComparison.Ordinal);
        Assert.Equal(written, page.ManifestToml);
        Assert.Contains("base.yaml", page.ManifestToml, StringComparison.Ordinal);
        Assert.Contains("max_concurrency = 2", page.ManifestToml, StringComparison.Ordinal);
        Assert.Equal(Curated, await File.ReadAllTextAsync(page.ManifestPath + ".bak"));
    });

    [Fact]
    public void ANewOrIdenticalFileNeedsNoAnswer() => UiThread.Run(async () =>
    {
        var page = CreatePage();

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);
        Assert.Contains("Git.Git", await File.ReadAllTextAsync(page.ManifestPath), StringComparison.Ordinal);

        // The text box turns every line break into a carriage return.
        page.ManifestToml = page.ManifestToml.ReplaceLineEndings("\r");
        await page.ExportCurrentMachineCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Asked);
    });

    [Fact]
    public void UnsavedTextInTheEditorIsNotLostSilently() => UiThread.Run(async () =>
    {
        var page = CreatePage();
        page.ManifestToml = "# draft";

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        Assert.Single(Dialogs.Asked);
        Assert.Equal("# draft", page.ManifestToml);
        Assert.False(File.Exists(page.ManifestPath));
    });

    [Fact]
    public void AFileThatIsNotAManifestStays() => UiThread.Run(async () =>
    {
        var page = CreatePage();
        await File.WriteAllTextAsync(page.ManifestPath, "[[winget\n");
        Dialogs.Answer = true;

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        Assert.Empty(Dialogs.Asked);
        Assert.Equal("[[winget\n", await File.ReadAllTextAsync(page.ManifestPath));
        Assert.Contains(page.ManifestPath, page.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AnUnreadableProviderStopsTheExport() => UiThread.Run(async () =>
    {
        var page = CreatePage();
        await File.WriteAllTextAsync(page.ManifestPath, "[[winget]]\nid = \"Git.Git\"\n");
        WinGet.Available = false;
        Dialogs.Answer = true;

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        Assert.Empty(Dialogs.Asked);
        Assert.Equal("[[winget]]\nid = \"Git.Git\"\n", await File.ReadAllTextAsync(page.ManifestPath));
        Assert.Contains("WinGet", page.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("--db-only", page.StatusText, StringComparison.Ordinal);
    });

    [Fact]
    public void AppsThatAreLeftOutAreNamed() => UiThread.Run(async () =>
    {
        WinGet.Available = false;
        await Repository.UpsertInstalledPackageAsync(FakeProvider.Record(PackageProviderKind.Portable, "my-tool") with { Source = "local" });
        var page = Get<RehydrationViewModel>();
        page.ManifestPath = Path.Combine(TempRoot, "hangar.toml");

        await page.ExportCurrentMachineCommand.ExecuteAsync(null);

        Assert.Contains("my-tool", page.WarningText, StringComparison.Ordinal);
        Assert.Contains("WinGet: ", page.WarningText, StringComparison.Ordinal);
    });
}
