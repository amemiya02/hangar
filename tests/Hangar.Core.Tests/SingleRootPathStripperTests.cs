using Hangar.Core.Discovery;

namespace Hangar.Core.Tests;

public sealed class SingleRootPathStripperTests
{
    [Fact]
    public void StripsSingleTopLevelVersionFolderAutomatically()
    {
        var entries = new[]
        {
            "ripgrep-14.1.1-x86_64-pc-windows-msvc/",
            "ripgrep-14.1.1-x86_64-pc-windows-msvc/rg.exe",
            "ripgrep-14.1.1-x86_64-pc-windows-msvc/doc/rg.1",
            "ripgrep-14.1.1-x86_64-pc-windows-msvc/LICENSE-MIT"
        };

        var plan = SingleRootPathStripper.BuildExtractionPlan(entries);

        Assert.True(plan.ShouldStripRoot);
        Assert.Equal("ripgrep-14.1.1-x86_64-pc-windows-msvc", plan.DetectedRootDirectory);
        Assert.Equal("rg.exe", plan.EntryTargetMap["ripgrep-14.1.1-x86_64-pc-windows-msvc/rg.exe"]);
        Assert.Equal(Path.Combine("doc", "rg.1"), plan.EntryTargetMap["ripgrep-14.1.1-x86_64-pc-windows-msvc/doc/rg.1"]);
        Assert.False(plan.EntryTargetMap.ContainsKey("ripgrep-14.1.1-x86_64-pc-windows-msvc/"));
    }

    [Fact]
    public void IgnoresMacOsJunkWhenDetectingSingleRoot()
    {
        var entries = new[]
        {
            "__MACOSX/._tool-1.0",
            "tool-1.0/.DS_Store",
            "tool-1.0/tool.exe",
            "tool-1.0/config/default.toml"
        };

        var plan = SingleRootPathStripper.BuildExtractionPlan(entries);

        Assert.True(plan.ShouldStripRoot);
        Assert.Equal("tool-1.0", plan.DetectedRootDirectory);
        Assert.Equal(2, plan.EntryTargetMap.Count);
        Assert.Equal("tool.exe", plan.EntryTargetMap["tool-1.0/tool.exe"]);
    }

    [Fact]
    public void DoesNotStripWhenArchiveHasRootFilesOrMultipleRootDirectories()
    {
        var flatEntries = new[] { "tool.exe", "README.md", "plugins/a.dll" };
        var flatPlan = SingleRootPathStripper.BuildExtractionPlan(flatEntries, stripRootOverride: true);

        Assert.False(flatPlan.ShouldStripRoot);
        Assert.Null(flatPlan.DetectedRootDirectory);
        Assert.Equal("tool.exe", flatPlan.EntryTargetMap["tool.exe"]);

        var multiRoot = new[] { "bin/tool.exe", "share/doc.txt" };
        var multiPlan = SingleRootPathStripper.BuildExtractionPlan(multiRoot);

        Assert.False(multiPlan.ShouldStripRoot);
        Assert.Null(multiPlan.DetectedRootDirectory);
        Assert.Equal(Path.Combine("bin", "tool.exe"), multiPlan.EntryTargetMap["bin/tool.exe"]);
    }

    [Fact]
    public void RespectsExplicitStripRootFalseOverride()
    {
        var entries = new[] { "pkg-1.0/bin/app.exe" };
        var plan = SingleRootPathStripper.BuildExtractionPlan(entries, stripRootOverride: false);

        Assert.False(plan.ShouldStripRoot);
        Assert.Equal("pkg-1.0", plan.DetectedRootDirectory);
        Assert.Equal(Path.Combine("pkg-1.0", "bin", "app.exe"), plan.EntryTargetMap["pkg-1.0/bin/app.exe"]);
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("root/../../evil.exe")]
    [InlineData("/absolute/evil.exe")]
    [InlineData(@"\\server\share\evil.exe")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData("good.exe:Zone.Identifier")]
    [InlineData("bad\0name.exe")]
    public void RejectsZipSlipAndMaliciousEntryPaths(string badEntry)
    {
        Assert.Throws<InvalidOperationException>(() =>
            SingleRootPathStripper.BuildExtractionPlan([badEntry]));
    }

    [Fact]
    public void ResolveSafeDestinationPathBlocksEscapes()
    {
        string root = Path.Combine(Path.GetTempPath(), "hangar-extract-root");
        string safe = SingleRootPathStripper.ResolveSafeDestinationPath(root, Path.Combine("bin", "rg.exe"));
        Assert.StartsWith(Path.GetFullPath(root), safe, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<InvalidOperationException>(() =>
            SingleRootPathStripper.ResolveSafeDestinationPath(root, @"..\escape.exe"));
    }
}
