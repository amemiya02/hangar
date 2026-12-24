using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;

namespace Hangar.Core.Security;

public sealed record ChecksumVerificationResult(
    bool Verified,
    bool MismatchDetected,
    string? ExpectedSha256,
    string ActualSha256,
    string? ChecksumAssetName,
    string Message);

/// <summary>
/// Automatically discovers and parses release checksum assets (checksums.txt, SHA256SUMS, *.sha256, *.sha256sum)
/// and enforces constant-time SHA-256 verification prior to archive extraction.
/// Checksums always come from the origin: a download mirror must not vouch for its own archive.
/// </summary>
public sealed partial class ChecksumVerifier
{
    private readonly HttpClient _httpClient;

    public ChecksumVerifier(HttpClient httpClient, NetworkOptions? networkOptions = null) => _httpClient = httpClient;

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{64})\s+[\*\s]?(?<file>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex GnuChecksumLineRegex();

    [GeneratedRegex(@"^SHA256\s*\((?<file>.+?)\)\s*=\s*(?<hash>[0-9a-fA-F]{64})\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BsdChecksumLineRegex();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex BareHashRegex();

    public async Task<ChecksumVerificationResult> VerifyAsync(
        string assetName,
        string computedSha256Hex,
        string? explicitExpectedSha256 = null,
        IReadOnlyList<ReleaseAsset>? siblingReleaseAssets = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
        ArgumentException.ThrowIfNullOrWhiteSpace(computedSha256Hex);

        string actualNormalized = computedSha256Hex.Trim().ToLowerInvariant();

        // 1. If caller/manifest/API already supplied an expected SHA-256 digest, enforce it immediately.
        if (!string.IsNullOrWhiteSpace(explicitExpectedSha256))
        {
            string expected = explicitExpectedSha256.Trim().ToLowerInvariant();
            bool match = FixedTimeHexEquals(expected, actualNormalized);
            return new ChecksumVerificationResult(
                Verified: match,
                MismatchDetected: !match,
                ExpectedSha256: expected,
                ActualSha256: actualNormalized,
                ChecksumAssetName: "manifest/digest",
                Message: match
                    ? $"SHA-256 verified against declared digest ({actualNormalized[..12]}...)."
                    : $"SHA-256 MISMATCH for '{assetName}': expected {expected}, actual {actualNormalized}.");
        }

        string? fetchError = null;

        // 2. Auto-discover sibling checksum assets in the release.
        if (siblingReleaseAssets is { Count: > 0 })
        {
            var candidates = FindOrderedChecksumAssets(assetName, siblingReleaseAssets);
            foreach (var csAsset in candidates)
            {
                string content;
                try
                {
                    content = await _httpClient.GetStringAsync(csAsset.DownloadUrl, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    fetchError = $"Could not download checksum asset '{csAsset.Name}': {ex.Message}";
                    continue;
                }

                bool isSingleFileSidecar =
                    csAsset.Name.Equals(assetName + ".sha256", StringComparison.OrdinalIgnoreCase) ||
                    csAsset.Name.Equals(assetName + ".sha256sum", StringComparison.OrdinalIgnoreCase) ||
                    csAsset.Name.Equals(assetName + ".sha256.txt", StringComparison.OrdinalIgnoreCase);

                string? parsedExpected = ParseExpectedSha256(content, assetName, allowBareSingleHash: isSingleFileSidecar);
                if (parsedExpected is null)
                {
                    continue;
                }

                bool match = FixedTimeHexEquals(parsedExpected, actualNormalized);
                return new ChecksumVerificationResult(
                    Verified: match,
                    MismatchDetected: !match,
                    ExpectedSha256: parsedExpected,
                    ActualSha256: actualNormalized,
                    ChecksumAssetName: csAsset.Name,
                    Message: match
                        ? $"SHA-256 verified against '{csAsset.Name}' ({actualNormalized[..12]}...)."
                        : $"SHA-256 MISMATCH against '{csAsset.Name}' for '{assetName}': expected {parsedExpected}, actual {actualNormalized}.");
            }
        }

        return new ChecksumVerificationResult(
            Verified: false,
            MismatchDetected: false,
            ExpectedSha256: null,
            ActualSha256: actualNormalized,
            ChecksumAssetName: null,
            Message: fetchError ?? $"No checksum asset found for '{assetName}'.");
    }

    public static IReadOnlyList<ReleaseAsset> FindOrderedChecksumAssets(
        string targetAssetName,
        IReadOnlyList<ReleaseAsset> assets)
    {
        return assets
            .Where(a => HeuristicAssetScorer.IsChecksumAsset(a.Name))
            .OrderByDescending(a =>
                a.Name.StartsWith(targetAssetName, StringComparison.OrdinalIgnoreCase) ? 3 :
                a.Name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? ParseExpectedSha256(
        string checksumFileContent,
        string targetAssetName,
        bool allowBareSingleHash = false)
    {
        if (string.IsNullOrWhiteSpace(checksumFileContent))
        {
            return null;
        }

        string targetLeaf = Path.GetFileName(targetAssetName);
        var lines = checksumFileContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string line in lines)
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            var gnu = GnuChecksumLineRegex().Match(line);
            if (gnu.Success)
            {
                string filePart = NormalizeChecksumFilePath(gnu.Groups["file"].Value);
                if (string.Equals(filePart, targetAssetName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(filePart), targetLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    return gnu.Groups["hash"].Value.ToLowerInvariant();
                }

                continue;
            }

            var bsd = BsdChecksumLineRegex().Match(line);
            if (bsd.Success)
            {
                string filePart = NormalizeChecksumFilePath(bsd.Groups["file"].Value);
                if (string.Equals(filePart, targetAssetName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(filePart), targetLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    return bsd.Groups["hash"].Value.ToLowerInvariant();
                }
            }
        }

        if (allowBareSingleHash && lines.Length == 1)
        {
            var bare = BareHashRegex().Match(lines[0]);
            if (bare.Success)
            {
                return bare.Groups["hash"].Value.ToLowerInvariant();
            }
        }

        return null;
    }

    private static string NormalizeChecksumFilePath(string raw)
    {
        string cleaned = raw.Trim().Trim('"', '\'').TrimStart('*');
        if (cleaned.StartsWith("./", StringComparison.Ordinal) || cleaned.StartsWith(".\\", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..];
        }

        return cleaned;
    }

    private static bool FixedTimeHexEquals(string left, string right)
    {
        byte[] a = Encoding.ASCII.GetBytes(left.Trim().ToLowerInvariant());
        byte[] b = Encoding.ASCII.GetBytes(right.Trim().ToLowerInvariant());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
