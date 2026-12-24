using Hangar.Core.Discovery;
using Hangar.Core.Domain;

namespace Hangar.Core.Tests;

public sealed class HeuristicAssetScorerTests
{
    private readonly HeuristicAssetScorer _scorer = new();

    [Fact]
    public void SelectsWindowsX64MsvcZipFromRealWorldReleaseMatrix()
    {
        var assets = new[]
        {
            new ReleaseAsset("ripgrep-14.1.1-aarch64-apple-darwin.tar.gz", "https://example/1"),
            new ReleaseAsset("ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz", "https://example/2"),
            new ReleaseAsset("ripgrep-14.1.1-x86_64-pc-windows-gnu.zip", "https://example/3"),
            new ReleaseAsset("ripgrep-14.1.1-x86_64-pc-windows-msvc.zip", "https://example/4"),
            new ReleaseAsset("ripgrep-14.1.1-i686-pc-windows-msvc.zip", "https://example/5"),
            new ReleaseAsset("ripgrep-14.1.1-x86_64-pc-windows-msvc.zip.sha256", "https://example/6"),
            new ReleaseAsset("ripgrep-14.1.1-x86_64-pc-windows-msvc.pdb.zip", "https://example/7")
        };

        var best = _scorer.SelectBestAsset(assets, PackageArchitecture.X64);

        Assert.NotNull(best);
        Assert.Equal("ripgrep-14.1.1-x86_64-pc-windows-msvc.zip", best.Asset.Name);
        Assert.False(best.IsRejected);
    }

    [Fact]
    public void SelectsArm64BuildOnArm64HostAndFallsBackToX64WhenArm64Missing()
    {
        var assetsWithArm64 = new[]
        {
            new ReleaseAsset("tool-2.0.0-windows-amd64.zip", "https://example/amd64"),
            new ReleaseAsset("tool-2.0.0-windows-arm64.zip", "https://example/arm64"),
            new ReleaseAsset("tool-2.0.0-linux-arm64.tar.gz", "https://example/linux")
        };

        var armBest = _scorer.SelectBestAsset(assetsWithArm64, PackageArchitecture.Arm64);
        Assert.NotNull(armBest);
        Assert.Equal("tool-2.0.0-windows-arm64.zip", armBest.Asset.Name);

        var assetsWithoutArm64 = new[]
        {
            new ReleaseAsset("tool-2.0.0-windows-amd64.zip", "https://example/amd64"),
            new ReleaseAsset("tool-2.0.0-linux-arm64.tar.gz", "https://example/linux")
        };

        var fallbackBest = _scorer.SelectBestAsset(assetsWithoutArm64, PackageArchitecture.Arm64);
        Assert.NotNull(fallbackBest);
        Assert.Equal("tool-2.0.0-windows-amd64.zip", fallbackBest.Asset.Name);
    }

    [Fact]
    public void RejectsInstallersSignaturesChecksumsDebugAndSourceArchives()
    {
        var assets = new[]
        {
            new ReleaseAsset("app-1.0.0-win-x64.msi", "https://example/msi"),
            new ReleaseAsset("app-1.0.0-win-x64-setup.exe", "https://example/setup"),
            new ReleaseAsset("app-1.0.0-win-x64-installer.exe", "https://example/inst"),
            new ReleaseAsset("app-1.0.0-win-x64.zip.sig", "https://example/sig"),
            new ReleaseAsset("app-1.0.0-win-x64.zip.asc", "https://example/asc"),
            new ReleaseAsset("checksums.txt", "https://example/cs"),
            new ReleaseAsset("SHA256SUMS", "https://example/sums"),
            new ReleaseAsset("app-1.0.0-win-x64-symbols.pdb", "https://example/pdb"),
            new ReleaseAsset("source-code.zip", "https://example/src"),
            new ReleaseAsset("app-1.0.0-win-x64-portable.7z", "https://example/7z")
        };

        var scored = _scorer.ScoreAssets(assets, PackageArchitecture.X64);
        var accepted = scored.Where(s => !s.IsRejected).ToList();

        Assert.Single(accepted);
        Assert.Equal("app-1.0.0-win-x64-portable.7z", accepted[0].Asset.Name);
    }

    [Fact]
    public void AcceptsStandalonePortableExeWhenNoArchivePresent()
    {
        var assets = new[]
        {
            new ReleaseAsset("jq-linux-amd64", "https://example/linux"),
            new ReleaseAsset("jq-macos-arm64", "https://example/mac"),
            new ReleaseAsset("jq-windows-amd64.exe", "https://example/win64"),
            new ReleaseAsset("jq-windows-i386.exe", "https://example/win32")
        };

        var best = _scorer.SelectBestAsset(assets, PackageArchitecture.X64);

        Assert.NotNull(best);
        Assert.Equal("jq-windows-amd64.exe", best.Asset.Name);
    }

    [Fact]
    public void CustomRegexAndGlobRulesOverrideHeuristics()
    {
        var assets = new[]
        {
            new ReleaseAsset("app-win64-standard.zip", "https://example/std"),
            new ReleaseAsset("app-win64-full-cuda.7z", "https://example/cuda"),
            new ReleaseAsset("app-linux-x64.tar.gz", "https://example/linux")
        };

        var regexBest = _scorer.SelectBestAsset(assets, PackageArchitecture.X64, @"cuda\.7z$", AssetMatchMode.Regex);
        Assert.NotNull(regexBest);
        Assert.True(regexBest.MatchedByCustomRule);
        Assert.Equal("app-win64-full-cuda.7z", regexBest.Asset.Name);

        var globBest = _scorer.SelectBestAsset(assets, PackageArchitecture.X64, "*-full-*.7z", AssetMatchMode.Glob);
        Assert.NotNull(globBest);
        Assert.True(globBest.MatchedByCustomRule);
        Assert.Equal("app-win64-full-cuda.7z", globBest.Asset.Name);
    }

    [Theory]
    [InlineData("checksums.txt", true)]
    [InlineData("SHA256SUMS", true)]
    [InlineData("SHA256SUMS.txt", true)]
    [InlineData("tool-win64.zip.sha256", true)]
    [InlineData("tool-win64.zip.sha256sum", true)]
    [InlineData("tool-win64.zip", false)]
    public void RecognizesStandardChecksumAssetNames(string name, bool expected)
    {
        Assert.Equal(expected, HeuristicAssetScorer.IsChecksumAsset(name));
    }

    [Fact]
    public void AcceptsAppsWhoseNameStartsWithSourceButRejectsSourceArchives()
    {
        var assets = new[]
        {
            new ReleaseAsset("sourcegit_2025.01.osx-arm64.zip", "https://example/osx"),
            new ReleaseAsset("sourcegit_2025.01.win-x64.zip", "https://example/win")
        };

        Assert.Equal("sourcegit_2025.01.win-x64.zip", _scorer.SelectBestAsset(assets, PackageArchitecture.X64)?.Asset.Name);

        string[] sourceArchives = ["source.zip", "sources.zip", "sourcecode.zip", "source-code.zip", "app-src.zip", "app_src.zip"];
        Assert.All(sourceArchives, name =>
            Assert.True(_scorer.ScoreAssets([new ReleaseAsset(name, "https://example/s")], PackageArchitecture.X64)[0].IsRejected, name));
    }

    [Theory]
    [InlineData("t_Windows_32bit.zip", "t_Windows_64bit.zip")]
    [InlineData("t-win-32.zip", "t-win-64.zip")]
    [InlineData("t_windows_32-bit.zip", "t_windows_64-bit.zip")]
    public void PrefersThe64BitVariantOnX64(string name32, string name64)
    {
        var assets = new[] { new ReleaseAsset(name32, "https://example/32"), new ReleaseAsset(name64, "https://example/64") };

        Assert.Equal(name64, _scorer.SelectBestAsset(assets, PackageArchitecture.X64)?.Asset.Name);
        Assert.Equal(name32, _scorer.SelectBestAsset(assets, PackageArchitecture.X86)?.Asset.Name);
    }

    [Theory]
    [InlineData("t-windows-arm.zip", PackageArchitecture.X64, true)]
    [InlineData("t-windows-arm.zip", PackageArchitecture.Arm64, true)]
    [InlineData("t_windows_arm_32bit.zip", PackageArchitecture.X64, true)]
    [InlineData("t_windows_arm_64bit.zip", PackageArchitecture.X64, true)]
    [InlineData("t_windows_arm_64bit.zip", PackageArchitecture.Arm64, false)]
    [InlineData("gcc-arm-none-eabi-win32.zip", PackageArchitecture.X64, false)]
    [InlineData("app-win-32.1.zip", PackageArchitecture.Arm64, false)]
    [InlineData("app-win-64.2.zip", PackageArchitecture.X86, false)]
    public void ArmMarkersAndVersionNumbersAreNotMistakenForAnX86OrX64Build(string name, PackageArchitecture target, bool rejected)
    {
        Assert.Equal(rejected, _scorer.ScoreAssets([new ReleaseAsset(name, "https://example/a")], target)[0].IsRejected);
    }

    [Fact]
    public void ScoresAFreeTextLinkTitleByTheFileBehindIt()
    {
        var assets = new[]
        {
            new ReleaseAsset("Linux: x64", "https://gitlab.com/g/p/-/releases/v1/downloads/tool-linux.zip"),
            new ReleaseAsset("Windows: x64", "https://gitlab.com/g/p/-/releases/v1/downloads/tool.zip")
        };

        var best = _scorer.SelectBestAsset(assets, PackageArchitecture.X64);

        Assert.Equal("Windows: x64", best?.Asset.Name);
    }
}
