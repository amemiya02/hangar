using System.Text.RegularExpressions;

namespace Hangar.Core.Discovery;

/// <summary>
/// Orders release versions of any segment count ("1.4" == "1.4.0", "1.0.0.1" &lt; "1.0.0.2") with prerelease handling.
/// Segments are compared as digit strings, so dates and very long numbers cannot overflow.
/// </summary>
public static partial class ReleaseVersionComparer
{
    [GeneratedRegex(@"^v?(?<core>\d+(?:\.\d+)*)(?<suffix>(?:-|[._]?(?=[a-z])).*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    // "-stable", "-release" and "-final" mark a release; "-release-candidate" does not.
    [GeneratedRegex(@"^(?:-(?!(?:stable|release|final)(?![._-]?candidate))|[._]?(?:alpha|beta|preview|pre|rc|dev|[ab]\d))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrereleaseRegex();

    [GeneratedRegex(@"^[._-]?(?:stable|release|final)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseSuffixRegex();

    [GeneratedRegex(@"\d+|[a-z]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRegex();

    /// <summary>
    /// True when <paramref name="latest"/> should be offered to someone who has <paramref name="installed"/>.
    /// Versions that cannot be ordered (for example "nightly-a") count as an update when they differ.
    /// </summary>
    public static bool IsUpdate(string? installed, string? latest) =>
        TryCompare(latest, installed, out int order)
            ? order > 0
            : !string.Equals(installed?.Trim(), latest?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool TryCompare(string? left, string? right, out int order)
    {
        order = 0;
        if (!TryParse(left, out string[] leftCore, out string leftSuffix) ||
            !TryParse(right, out string[] rightCore, out string rightSuffix))
        {
            return false;
        }

        for (int i = 0; i < Math.Max(leftCore.Length, rightCore.Length) && order == 0; i++)
        {
            order = CompareNumbers(i < leftCore.Length ? leftCore[i] : "0", i < rightCore.Length ? rightCore[i] : "0");
        }

        if (order != 0 || string.Equals(leftSuffix, rightSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A prerelease sorts before anything else with the same numbers; other suffixes ("1.1.1w") are later patches.
        order = SuffixRank(leftSuffix).CompareTo(SuffixRank(rightSuffix));
        if (order == 0)
        {
            order = CompareIdentifiers(leftSuffix, rightSuffix);
        }

        return true;
    }

    private static bool TryParse(string? version, out string[] core, out string suffix)
    {
        core = [];
        suffix = string.Empty;
        var match = VersionRegex().Match((version ?? string.Empty).Split('+')[0].Trim());
        if (!match.Success)
        {
            return false;
        }

        core = match.Groups["core"].Value.Split('.');
        suffix = ReleaseSuffixRegex().Replace(match.Groups["suffix"].Value, string.Empty);

        // "1234abc" is more likely a commit hash than a version.
        return core.Length > 1 || suffix.Length == 0 || suffix[0] == '-';
    }

    private static int SuffixRank(string suffix) =>
        suffix.Length == 0 ? 1 : PrereleaseRegex().IsMatch(suffix) ? 0 : 2;

    private static int CompareIdentifiers(string left, string right)
    {
        var a = IdentifierRegex().Matches(left);
        var b = IdentifierRegex().Matches(right);
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            bool leftIsNumber = char.IsAsciiDigit(a[i].Value[0]);
            bool rightIsNumber = char.IsAsciiDigit(b[i].Value[0]);
            int order = leftIsNumber != rightIsNumber
                ? (leftIsNumber ? -1 : 1)
                : leftIsNumber
                    ? CompareNumbers(a[i].Value, b[i].Value)
                    : string.Compare(a[i].Value, b[i].Value, StringComparison.OrdinalIgnoreCase);
            if (order != 0)
            {
                return order;
            }
        }

        return a.Count.CompareTo(b.Count);
    }

    private static int CompareNumbers(string left, string right)
    {
        string a = left.TrimStart('0');
        string b = right.TrimStart('0');
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
    }
}
