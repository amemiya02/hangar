using System.Text.RegularExpressions;

namespace Hangar.Core.Tests;

public sealed class CliReleasePipelineTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Fact]
    public void PackagedBinariesAreStampedAndCheckedWithTheRequestedVersion()
    {
        string script = File.ReadAllText(Path.Combine(RepositoryRoot, "scripts", "package-release.ps1"));

        string[] builds = script.Split('\n').Where(l => l.StartsWith("dotnet build", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, builds.Length);
        Assert.All(builds, l => Assert.Contains("-p:Version=$Version", l, StringComparison.Ordinal));
        Assert.Contains("ProductVersion", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflowTestsAndSmokeRunsBeforePublishing()
    {
        string workflow = File.ReadAllText(Path.Combine(RepositoryRoot, ".github", "workflows", "release.yml")).ReplaceLineEndings("\n");

        int[] order =
        [
            workflow.IndexOf("VersionPrefix", StringComparison.Ordinal),
            workflow.IndexOf("dotnet test", StringComparison.Ordinal),
            workflow.IndexOf("package-release.ps1", StringComparison.Ordinal),
            workflow.IndexOf("hangar.exe\" doctor", StringComparison.Ordinal),
            workflow.IndexOf("action-gh-release", StringComparison.Ordinal)
        ];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);

        // Expressions inside a script would run whatever a tag name contains.
        foreach (Match run in Regex.Matches(workflow, @"run: \|\n((?: {10}.*\n|\n)+)"))
        {
            Assert.DoesNotContain("${{", run.Value, StringComparison.Ordinal);
        }
    }

    private static string FindRepositoryRoot()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "Hangar.sln")))
        {
            directory = Path.GetDirectoryName(directory)!;
        }

        return directory;
    }
}
