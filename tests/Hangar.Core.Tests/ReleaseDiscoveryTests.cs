using Hangar.Core.Discovery;
using Hangar.Core.Domain;

namespace Hangar.Core.Tests;

public sealed class ReleaseDiscoveryTests
{
    [Theory]
    [InlineData("https://git.corp.local/group/app", " GitLab ", "gitlab")]
    [InlineData("https://gitlab.com/g/p", "github", "github")]
    [InlineData("https://gitlab.com/g/p", null, "gitlab")]
    [InlineData("gitlab.com/g/p", null, "gitlab")]
    [InlineData("https://gitlab.gnome.org/GNOME/app", null, "gitlab")]
    [InlineData("gitlab-org/cli", null, "gitlab")]
    [InlineData("someone/gitlab-tool", null, "github")]
    [InlineData("someone/gitlab-tool", "gitlab", "gitlab")]
    [InlineData("github.com/owner/repo", null, "github")]
    [InlineData("https://www.github.com/owner/gitlab-tool/", null, "github")]
    [InlineData("https://github.com/owner/repo/releases/download/v1/tool", null, "direct")]
    [InlineData("https://gitlab.com/g/p/-/archive/v1/p.zip", null, "direct")]
    [InlineData("https://example.com/tool.TAR.XZ?token=1", null, "direct")]
    [InlineData("https://example.com/github.com/owner/repo", null, "direct")]
    public void SourceComesFromTheExplicitChoiceThenTheAddress(string repositoryOrUrl, string? source, string expected)
    {
        Assert.Equal(expected, PortableSourceResolver.Resolve(repositoryOrUrl, source));
    }

    [Theory]
    [InlineData("2.0.0", "1.9.0", 1)]
    [InlineData("v1.4", "1.4.0", 0)]
    [InlineData("1.2", "1.10", -1)]
    [InlineData("1.0.0.1", "1.0.0.2", -1)]
    [InlineData("1.0.0+abc", "1.0.0", 0)]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.10", -1)]
    [InlineData("1.0.0-rc2", "1.0.0-rc10", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-1", "1.0.0-alpha", -1)]
    [InlineData("1.0.0rc1", "1.0.0", -1)]
    [InlineData("1.0b2", "1.0", -1)]
    [InlineData("1.1.1w", "1.1.1", 1)]
    [InlineData("2.47.1.windows.2", "2.47.1.windows.1", 1)]
    [InlineData("2024-01-15", "2024-02-01", -1)]
    [InlineData("20240115123456789012345", "20240115123456789012346", -1)]
    [InlineData("2024.01.09", "2024.1.9", 0)]
    [InlineData("1.2.3-stable", "1.2.3", 0)]
    [InlineData("1.2.3-release", "1.2.3-final", 0)]
    [InlineData("4.1.0.Final", "4.1.0", 0)]
    [InlineData("1.2.3-stable", "1.2.3-rc1", 1)]
    [InlineData("1.2.3-release.2", "1.2.3-release", 1)]
    [InlineData("1.2.3-release-candidate-1", "1.2.3", -1)]
    public void VersionsAreOrderedBySegmentAndPrerelease(string left, string right, int expected)
    {
        Assert.True(ReleaseVersionComparer.TryCompare(left, right, out int order));
        Assert.Equal(expected, Math.Sign(order));

        Assert.True(ReleaseVersionComparer.TryCompare(right, left, out int reversed));
        Assert.Equal(-expected, Math.Sign(reversed));
    }

    [Theory]
    [InlineData("nightly-a", "nightly-b", true)]
    [InlineData("nightly-a", "Nightly-A", false)]
    [InlineData("unknown", "1.0.0", true)]
    [InlineData("1234abc", "999def", true)]
    [InlineData("2.0.0-rc1", "1.9.0", false)]
    [InlineData("2.0.0-rc1", "2.0.0", true)]
    public void VersionsWithoutAnOrderCountAsAnUpdateWhenTheyDiffer(string installed, string latest, bool expected)
    {
        Assert.Equal(expected, ReleaseVersionComparer.IsUpdate(installed, latest));
    }

    [Theory]
    [InlineData("app-1.0-tool-win64.zip", "app-1.0-tool-win64.zip")]
    [InlineData(@"x\..\..\..\evil.zip", "x_.._.._.._evil.zip")]
    [InlineData("../../evil.exe", ".._.._evil.exe")]
    [InlineData("C:\\Windows\\evil.exe", "C__Windows_evil.exe")]
    [InlineData("tool.zip:Zone.Identifier", "tool.zip_Zone.Identifier")]
    [InlineData("Windows: x64.7z", "Windows_ x64.7z")]
    [InlineData("nul.zip", "_nul.zip")]
    [InlineData("COM1", "_COM1")]
    [InlineData("..", "_")]
    [InlineData("tool.zip. ", "tool.zip")]
    public void DownloadPathIsAlwaysADirectChildOfTheDownloadFolder(string remoteName, string expectedName)
    {
        var paths = new HangarPaths(Path.Combine(Path.GetTempPath(), "hangar-download-path"));

        string path = paths.GetDownloadPath(remoteName);

        Assert.Equal(Path.Combine(paths.DownloadsDirectory, expectedName), path);
    }

    [Theory]
    [InlineData(".tar.gz")]
    [InlineData(".zip")]
    public void DownloadPathCapsTheNameLengthButKeepsTheExtension(string extension)
    {
        var paths = new HangarPaths(Path.Combine(Path.GetTempPath(), "hangar-download-path"));

        string name = Path.GetFileName(paths.GetDownloadPath(new string('a', 400) + extension));

        Assert.Equal(200, name.Length);
        Assert.EndsWith("a" + extension, name, StringComparison.Ordinal);
    }
}
