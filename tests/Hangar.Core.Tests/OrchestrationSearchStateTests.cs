using Hangar.Core.Domain;
using Hangar.Core.Orchestration;

namespace Hangar.Core.Tests;

public sealed class OrchestrationSearchStateTests
{
    [Theory]
    [InlineData("2.0.0", "1.9.0", false)]
    [InlineData("2.0.0-beta", "1.9.0", false)]
    [InlineData("1.9.0", "1.10.0", true)]
    [InlineData("v1.9.0", "1.9.0", false)]
    [InlineData("nightly-a", "nightly-b", true)]
    [InlineData("unknown", "1.0.0", false)]
    [InlineData("1.0.0", "direct", false)]
    public void SearchResultOffersOnlyNewerVersionsAsUpdate(string installed, string latest, bool expected)
    {
        var result = new PackageSearchResult(PackageProviderKind.Scoop, "jq", "jq", "main", latest);
        var package = new InstalledPackageRecord
        {
            Id = "scoop:main/jq",
            Provider = PackageProviderKind.Scoop,
            PackageId = "jq",
            DisplayName = "jq",
            CurrentVersion = installed
        };

        var enriched = Assert.Single(PackageOrchestrator.EnrichSearchResultsWithInstalledState([result], [package]));

        Assert.True(enriched.IsInstalled);
        Assert.Equal(expected, enriched.HasUpdateAvailable);
    }
}
