using Hangar.Core.Declarative;
using Hangar.Core.Domain;

namespace Hangar.Core.Tests;

public sealed class StateTomlValidationTests
{
    [Fact]
    public void InlineArraysOfTablesAreReadLikeTableArrays()
    {
        var manifest = HangarTomlSerializer.Parse(
            """
            winget = [{ id = "Git.Git", scope = "system", args = "/S" }]
            scoop = [{ name = "jq" }]
            portable = [{ id = "fd", repo = "sharkdp/fd", shims = [{ name = "fd", target = "fd.exe" }], shortcuts = [{ name = "fd", target = "fd.exe" }] }]
            dsc = [{ name = "base", configuration_file = "base.yaml" }]
            """);

        var git = Assert.Single(manifest.WinGet);
        Assert.Equal(("Git.Git", PackageInstallScope.Machine, "/S"), (git.Id, git.Scope, git.CustomArgs));
        Assert.Single(manifest.Scoop);
        var fd = Assert.Single(manifest.Portable);
        Assert.Single(fd.Shims);
        Assert.Single(fd.Shortcuts);
        Assert.Single(manifest.Dsc);
    }

    [Theory]
    [InlineData("[winget]\nid = \"Git.Git\"", "winget")]
    [InlineData("scoop = \"jq\"", "scoop")]
    [InlineData("portable = [\"fd\"]", "portable")]
    [InlineData("[dsc]\nname = \"x\"", "dsc")]
    [InlineData("settings = true", "settings")]
    [InlineData("[[settings]]\nmax_concurrency = 2", "settings")]
    [InlineData("[settings]\nprune_unmanaged_packages = \"yes\"", "prune_unmanaged_packages")]
    [InlineData("[settings]\nmax_concurrency = \"four\"", "max_concurrency")]
    [InlineData("[settings]\nmax_concurrency = 99999999999", "max_concurrency")]
    [InlineData("[[winget]]\nid = [\"Git.Git\"]", "id")]
    [InlineData("[[winget]]\nid = \"Git.Git\"\nversion = 1.10", "version")]
    [InlineData("[[winget]]\nid = \"Git.Git\"\nscope = \"global\"", "scope")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\npersist = \"config\"", "persist")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\npersist = [\"config\", 5]", "persist")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\nasset_match_mode = \"regexp\"", "asset_match_mode")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\nshims = [\"fd\"]", "shims")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\nshortcuts = \"fd\"", "shortcuts")]
    [InlineData("[[portable]]\nid = \"fd\"\nrepo = \"sharkdp/fd\"\nshims = [{ name = \"fd\", target = \"fd.exe\", subsystem = \"windows\" }]", "subsystem")]
    [InlineData("schema_version = 99", "schema_version")]
    public void WrongShapesAndUnknownValuesAreRejectedByName(string toml, string key)
    {
        var ex = Assert.Throws<FormatException>(() => HangarTomlSerializer.Parse(toml));
        Assert.Contains($"'{key}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownKeysAreReportedButDoNotFailTheParse()
    {
        var manifest = HangarTomlSerializer.Parse(
            """
            future_flag = true

            [settings]
            max_concurency = 2

            [[Winget]]
            id = "Git.Git"

            [[portable]]
            id = "fd"
            repo = "sharkdp/fd"
            presist = ["config"]
            shims = [{ name = "fd", target = "fd.exe", colour = "red" }]
            """);

        Assert.Single(manifest.Portable);
        Assert.Equal(
            ["Winget", "future_flag", "portable.presist", "portable.shims.colour", "settings.max_concurency"],
            manifest.UnknownKeys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("someone/gitlab-tools", "github")]
    [InlineData("https://github.com/someone/gitlab-tools", "github")]
    [InlineData("https://example.com/gitlab/app.zip", "direct")]
    [InlineData("https://gitlab.example.com/team/tool", "gitlab")]
    [InlineData("gitlab-org/cli", "gitlab")]
    public void MissingPortableSourceIsDerivedFromTheHost(string repo, string expected)
    {
        var manifest = HangarTomlSerializer.Parse($"[[portable]]\nid = \"tool\"\nrepo = \"{repo}\"");
        Assert.Equal(expected, Assert.Single(manifest.Portable).Source);
    }

    [Fact]
    public void SerializedManifestHasNoUnknownKeys()
    {
        var manifest = new HangarManifest
        {
            MachineName = "PC",
            Settings = new HangarManifestSettings { ProxyUrl = "http://127.0.0.1:1", MirrorPrefix = "https://m.example/" },
            WinGet = [new WinGetManifestPackage { Id = "A.A", Version = "1", Scope = PackageInstallScope.Machine, CustomArgs = "/S", OverrideArgs = "/Q" }],
            Scoop = [new ScoopManifestPackage { Name = "jq", Version = "1" }],
            Portable =
            [
                new PortableManifestPackage
                {
                    Id = "fd", Repo = "sharkdp/fd", Version = "1", AssetMatch = "x", AssetMatchMode = AssetMatchMode.Glob, StripRoot = true, Persist = ["c"],
                    Shims = [new ShimDefinition("fd", "fd.exe", "-a", ShimSubsystem.Gui)],
                    Shortcuts = [new ShortcutDefinition("fd", "fd.exe", "-a", "fd.ico")]
                }
            ],
            Dsc = [new DscConfigurationEntry { Name = "d", ConfigurationFile = "d.yaml" }]
        };

        Assert.Empty(HangarTomlSerializer.Parse(HangarTomlSerializer.Serialize(manifest)).UnknownKeys);
    }
}
