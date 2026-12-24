using System.Xml.Linq;

namespace Hangar.App.Tests;

public sealed class AppSourceTests
{
    [Fact]
    public void ViewModelsDoNotDependOnTheUserInterface()
    {
        string[] offenders = Directory.EnumerateFiles(Path.Combine(RepoRoot, "src", "Hangar.App", "ViewModels"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f) is var text &&
                (text.Contains("Microsoft.UI", StringComparison.Ordinal) || text.Contains("MainWindowInstance", StringComparison.Ordinal)))
            .Select(f => Path.GetFileName(f))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void EveryResourceStringIsUsed()
    {
        string source = Path.Combine(RepoRoot, "src");
        string code = string.Concat(Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText));

        string[] unused = XDocument.Load(Path.Combine(source, "Hangar.Core", "Localization", "Strings.resx")).Root!
            .Elements("data")
            .Select(d => d.Attribute("name")!.Value)
            .Where(key => !code.Contains($"\"{key}\"", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(unused);
    }

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hangar.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"Hangar.sln not found above '{AppContext.BaseDirectory}'.");
    }
}
