using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Hangar.Core.Tests;

/// <summary>
/// Turns repository conventions that a compiler cannot check into failing tests:
/// layer boundaries, localization parity, version consistency and documented safety invariants.
/// </summary>
public sealed partial class RepositoryGuardTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Theory]
    [InlineData("Hangar.Core", "")]
    [InlineData("Hangar.Providers", "Hangar.Core")]
    [InlineData("Hangar.Cli", "Hangar.Core,Hangar.Providers")]
    [InlineData("Hangar.App", "Hangar.Core,Hangar.Providers")]
    public void ProjectReferencesStayWithinTheirLayer(string project, string allowed)
    {
        var csproj = XDocument.Load(Path.Combine(RepoRoot, "src", project, $"{project}.csproj"));
        string[] references = csproj.Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension((string)e.Attribute("Include")!))
            .ToArray();

        Assert.Empty(references.Except(allowed.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public void WinGetExeIsOnlyLaunchedForDocumentedDscConfiguration()
    {
        // Architecture invariant #1 (Zero CLI Text Scraping): `winget configure` is the single allowed exception.
        string[] offenders = SourceFiles("src", "*.cs")
            .Where(f => File.ReadAllText(f).Contains("\"winget.exe\"", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetFileName(f))
            .ToArray();

        Assert.Equal(["RehydrationEngine.cs"], offenders);
    }

    [Fact]
    public void TranslationsHaveTheSameKeysAndFormatPlaceholders()
    {
        var en = LoadStrings("Strings.resx");
        var zh = LoadStrings("Strings.zh.resx");

        Assert.Empty(en.Keys.Except(zh.Keys));
        Assert.Empty(zh.Keys.Except(en.Keys));

        string[] mismatched = en.Keys
            .Where(k => !Placeholders(en[k]).SetEquals(Placeholders(zh[k])))
            .ToArray();
        Assert.Empty(mismatched);
    }

    [Fact]
    public void EveryLocalizationKeyUsedInCodeExists()
    {
        var known = LoadStrings("Strings.resx").Keys.ToHashSet(StringComparer.Ordinal);
        string[] missing = SourceFiles("src", "*.cs")
            .SelectMany(f => LocalizerCall().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Distinct()
            .Where(k => !known.Contains(k))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void RuntimeXamlBindingsToLocalizationProviderResolve()
    {
        // {x:Bind} is compile-checked, but {Binding Source={StaticResource Loc}, Path=X} fails silently at run time.
        string provider = File.ReadAllText(Path.Combine(RepoRoot, "src", "Hangar.App", "Services", "LocalizationProvider.cs"));
        string[] missing = SourceFiles("src", "*.xaml")
            .SelectMany(f => LocBinding().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Distinct()
            .Where(p => !provider.Contains($"public string {p} ", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void ReleaseVersionIsConsistentAcrossBuildScriptAndReadmes()
    {
        string version = XDocument.Load(Path.Combine(RepoRoot, "Directory.Build.props"))
            .Descendants("VersionPrefix").Single().Value;

        Assert.Contains($"[string]$Version = \"{version}\"", ReadRepoFile("scripts", "package-release.ps1"), StringComparison.Ordinal);
        Assert.Contains($"Hangar-{version}-win-x64.zip", ReadRepoFile("README.md"), StringComparison.Ordinal);
        Assert.Contains($"Hangar-{version}-win-x64.zip", ReadRepoFile("README.zh-CN.md"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("README.zh-CN.md")]
    public void CommandsDocumentedInReadmeExistInTheCli(string readme)
    {
        string cli = string.Concat(SourceFiles(Path.Combine("src", "Hangar.Cli"), "*.cs").Select(File.ReadAllText));
        string[] missing = ReadmeCommand().Matches(ReadRepoFile(readme))
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .Where(c => !cli.Contains($"new Command(\"{c}\"", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void TestsNeverOpenTheRealUserDataRoot()
    {
        string[] offenders = SourceFiles("tests", "*.cs")
            .Where(f => Path.GetFileName(f) != "RepositoryGuardTests.cs")
            .Where(f => DefaultRootPaths().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetFileName(f))
            .ToArray();

        Assert.Empty(offenders);
    }

    private static HashSet<string> Placeholders(string value) =>
        Placeholder().Matches(value).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    private static Dictionary<string, string> LoadStrings(string fileName) =>
        XDocument.Load(Path.Combine(RepoRoot, "src", "Hangar.Core", "Localization", fileName))
            .Descendants("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static string ReadRepoFile(params string[] segments) =>
        File.ReadAllText(Path.Combine([RepoRoot, .. segments]));

    private static IEnumerable<string> SourceFiles(string relativeDir, string pattern) =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot, relativeDir), pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase) && !f.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase));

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

    [GeneratedRegex("""HangarLocalizer\.(?:Get|Format)\(\s*"([^"]+)"\s*[,)]""")]
    private static partial Regex LocalizerCall();

    [GeneratedRegex(@"StaticResource Loc\}\s*,\s*Path=(\w+)")]
    private static partial Regex LocBinding();

    [GeneratedRegex(@"\{(\d+)(?::[^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\| `hangar ([a-z][a-z-]*)")]
    private static partial Regex ReadmeCommand();

    [GeneratedRegex(@"new HangarPaths\(\s*\)")]
    private static partial Regex DefaultRootPaths();
}
