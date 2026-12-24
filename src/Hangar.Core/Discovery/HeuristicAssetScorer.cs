using System.Text.RegularExpressions;
using Hangar.Core.Domain;
using Hangar.Core.Localization;

namespace Hangar.Core.Discovery;

public sealed record AssetScoreResult(
    ReleaseAsset Asset,
    int Score,
    bool IsRejected,
    string? RejectionReason,
    IReadOnlyList<string> Reasons,
    bool MatchedByCustomRule = false)
{
    public string ScoreDisplay => IsRejected ? HangarLocalizer.Get("AssetScore.Rejected") : $"+{Score}";
    public string DetailSummary => IsRejected
        ? (RejectionReason ?? HangarLocalizer.Get("AssetScore.Rejected"))
        : string.Join(" · ", Reasons);
}

/// <summary>
/// Deterministic heuristic scorer for unstandardized GitHub/GitLab release asset filenames.
/// Supports persisted Regex and Glob override rules per repository.
/// </summary>
public sealed partial class HeuristicAssetScorer
{
    private static readonly string[] NonWindowsTokens =
    [
        "linux", "darwin", "macos", "osx", "apple", "freebsd", "openbsd", "netbsd",
        "dragonfly", "solaris", "illumos", "android", "ios", "ubuntu", "debian",
        "fedora", "alpine", "musl", "gnu-linux", "unknown-linux"
    ];

    private static readonly string[] NonWindowsExtensions =
    [
        ".deb", ".rpm", ".dmg", ".pkg", ".appimage", ".flatpak", ".snap",
        ".apk", ".ipa", ".so", ".dylib", ".tar.bz2"
    ];

    private static readonly string[] ChecksumAndSignatureExtensions =
    [
        ".sig", ".asc", ".minisig", ".pem", ".crt", ".cer", ".pub", ".gpg",
        ".sha256", ".sha256sum", ".sha512", ".sha512sum", ".sha1", ".md5",
        ".b2", ".b2sum", ".sbom", ".spdx", ".json", ".txt", ".md", ".xml", ".yml", ".yaml",
        ".zsync", ".blockmap", ".torrent", ".jsonl", ".intoto"
    ];

    private static readonly string[] DebugExtensions =
    [
        ".pdb", ".dwp", ".dSYM", ".dbg", ".map", ".lib", ".exp", ".h"
    ];

    private static readonly string[] InstallerExtensions =
    [
        ".msi", ".msp", ".msix", ".msixbundle", ".appx", ".appxbundle"
    ];

    [GeneratedRegex(@"(?<![a-z0-9])arm[-_ ]?64|64[-_ ]?bit[-_ ]arm(?![a-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Arm64BitRegex();

    // The trailing boundary keeps versions such as "app-win-32.1.zip" from reading as an architecture.
    [GeneratedRegex(@"(?<![a-z])win(?:dows)?[-_ ]?64(?!\d|\.\d)|(?<!\d)64[-_ ]?bit", RegexOptions.CultureInvariant)]
    private static partial Regex X64BitnessRegex();

    [GeneratedRegex(@"(?<![a-z])win(?:dows)?[-_ ]?32(?!\d|\.\d)|(?<!\d)32[-_ ]?bit", RegexOptions.CultureInvariant)]
    private static partial Regex X86BitnessRegex();

    public IReadOnlyList<AssetScoreResult> ScoreAssets(
        IEnumerable<ReleaseAsset> assets,
        PackageArchitecture targetArchitecture,
        string? customRule = null,
        AssetMatchMode matchMode = AssetMatchMode.Heuristic)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var assetList = assets.ToList();
        if (assetList.Count == 0)
        {
            return [];
        }

        // If user explicitly configured a Regex or Glob override rule, evaluate it first.
        if (!string.IsNullOrWhiteSpace(customRule) && matchMode != AssetMatchMode.Heuristic)
        {
            var regex = CompileCustomRule(customRule, matchMode);
            var customResults = new List<AssetScoreResult>(assetList.Count);

            foreach (var asset in assetList)
            {
                bool matched = regex.IsMatch(asset.Name);
                if (matched)
                {
                    // Still run heuristic as tie-breaker if multiple assets match the custom rule.
                    var heuristic = ScoreSingleAsset(asset, targetArchitecture);
                    int combinedScore = 10_000 + Math.Max(heuristic.Score, 0);
                    var reasons = new List<string> { $"Matched custom {matchMode} rule '{customRule}'" };
                    reasons.AddRange(heuristic.Reasons);
                    customResults.Add(new AssetScoreResult(
                        asset,
                        combinedScore,
                        IsRejected: false,
                        RejectionReason: null,
                        Reasons: reasons,
                        MatchedByCustomRule: true));
                }
                else
                {
                    customResults.Add(new AssetScoreResult(
                        asset,
                        int.MinValue,
                        IsRejected: true,
                        RejectionReason: $"Did not match custom {matchMode} rule '{customRule}'",
                        Reasons: [],
                        MatchedByCustomRule: false));
                }
            }

            return customResults
                .OrderByDescending(r => !r.IsRejected)
                .ThenByDescending(r => r.Score)
                .ThenBy(r => r.Asset.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return assetList
            .Select(a => ScoreSingleAsset(a, targetArchitecture))
            .OrderByDescending(r => !r.IsRejected)
            .ThenByDescending(r => r.Score)
            .ThenBy(r => r.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public AssetScoreResult? SelectBestAsset(
        IEnumerable<ReleaseAsset> assets,
        PackageArchitecture targetArchitecture,
        string? customRule = null,
        AssetMatchMode matchMode = AssetMatchMode.Heuristic)
    {
        var scored = ScoreAssets(assets, targetArchitecture, customRule, matchMode);
        return scored.FirstOrDefault(r => !r.IsRejected && r.Score > 0);
    }

    public static bool IsChecksumAsset(string assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName))
        {
            return false;
        }

        string lower = assetName.Trim().ToLowerInvariant();
        if (lower.EndsWith(".sha256", StringComparison.Ordinal) ||
            lower.EndsWith(".sha256sum", StringComparison.Ordinal) ||
            lower.EndsWith(".sha256sums", StringComparison.Ordinal) ||
            lower.EndsWith(".sha256.txt", StringComparison.Ordinal))
        {
            return true;
        }

        return lower is "checksums.txt" or "sha256sums" or "sha256sums.txt" or "checksums.sha256"
            || (lower.Contains("checksum", StringComparison.Ordinal) && (lower.EndsWith(".txt", StringComparison.Ordinal) || !lower.Contains('.', StringComparison.Ordinal)))
            || (lower.Contains("sha256", StringComparison.Ordinal) && (lower.EndsWith(".txt", StringComparison.Ordinal) || !lower.Contains('.', StringComparison.Ordinal)));
    }

    public static Regex CompileCustomRule(string pattern, AssetMatchMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        string regexPattern = mode switch
        {
            AssetMatchMode.Regex => pattern,
            AssetMatchMode.Glob => GlobToRegex(pattern),
            _ => throw new ArgumentException($"Custom rule requires Regex or Glob mode, got '{mode}'.", nameof(mode))
        };

        return new Regex(
            regexPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
            TimeSpan.FromSeconds(1));
    }

    public static string GlobToRegex(string glob)
    {
        string escaped = Regex.Escape(glob)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal);
        return $"^{escaped}$";
    }

    private static AssetScoreResult ScoreSingleAsset(ReleaseAsset asset, PackageArchitecture targetArchitecture)
    {
        string lower = GetHeuristicName(asset).ToLowerInvariant();
        var tokens = Tokenize(lower);
        var reasons = new List<string>();

        // 1. Hard rejections: checksums, signatures, metadata, debug symbols, source tarballs.
        if (IsChecksumAsset(lower) || HasAnyExtension(lower, ChecksumAndSignatureExtensions))
        {
            return Reject(asset, "Signature, checksum, or non-binary metadata asset");
        }

        if (HasAnyExtension(lower, DebugExtensions) ||
            tokens.Contains("pdb") || tokens.Contains("symbols") || tokens.Contains("debuginfo") ||
            tokens.Contains("dbg") || lower.Contains("-debug.", StringComparison.Ordinal) ||
            lower.Contains("_debug.", StringComparison.Ordinal))
        {
            return Reject(asset, "Debug symbols or debug build artifact");
        }

        if (lower.Contains("-src.", StringComparison.Ordinal) ||
            lower.Contains("_src.", StringComparison.Ordinal) ||
            tokens.Contains("source") || tokens.Contains("sources") || tokens.Contains("sourcecode"))
        {
            return Reject(asset, "Source code archive");
        }

        // 2. Hard rejection: Non-Windows OS packages/extensions.
        if (HasAnyExtension(lower, NonWindowsExtensions))
        {
            return Reject(asset, "Non-Windows package extension");
        }

        bool hasWindowsMarker = HasWindowsMarker(lower, tokens);
        bool hasNonWindowsMarker = tokens.Any(t => NonWindowsTokens.Contains(t, StringComparer.Ordinal)) ||
                                   lower.Contains("gnu-linux", StringComparison.Ordinal) ||
                                   lower.Contains("apple-darwin", StringComparison.Ordinal) ||
                                   lower.Contains("unknown-linux", StringComparison.Ordinal);

        if (hasNonWindowsMarker && !hasWindowsMarker)
        {
            return Reject(asset, "Targeted at non-Windows OS");
        }

        // 3. Hard rejection: Native installers (.msi, .msix, .appx) — Hangar portable runtime wants portable payloads.
        if (HasAnyExtension(lower, InstallerExtensions))
        {
            return Reject(asset, "Installer package (.msi/.msix/.appx) unsuitable for portable runtime");
        }

        int score = 0;

        // 4. OS Marker scoring
        if (hasWindowsMarker)
        {
            score += 120;
            reasons.Add("+120 Windows OS marker");
            if (tokens.Contains("msvc") || lower.Contains("pc-windows-msvc", StringComparison.Ordinal))
            {
                score += 25;
                reasons.Add("+25 native MSVC toolchain");
            }
            else if (tokens.Contains("gnu") || tokens.Contains("mingw"))
            {
                score += 10;
                reasons.Add("+10 MinGW/GNU Windows build");
            }
        }
        else if (lower.EndsWith(".exe", StringComparison.Ordinal))
        {
            score += 60;
            reasons.Add("+60 implicit Windows .exe");
        }
        else if (lower.EndsWith(".zip", StringComparison.Ordinal) || lower.EndsWith(".7z", StringComparison.Ordinal))
        {
            // Could be OS-neutral Windows-only repo, give small baseline so explicit Windows builds always win.
            score += 15;
            reasons.Add("+15 generic archive (no explicit OS tag)");
        }
        else
        {
            return Reject(asset, "No Windows OS marker and unsupported archive format");
        }

        // 5. Architecture matching & mismatch rejection
        var detectedArch = DetectArchitecture(lower, tokens);
        if (detectedArch is not null)
        {
            if (detectedArch == targetArchitecture)
            {
                score += 150;
                reasons.Add($"+150 exact architecture match ({targetArchitecture})");
            }
            else if (targetArchitecture == PackageArchitecture.Arm64 && detectedArch == PackageArchitecture.X64)
            {
                // Windows 11 ARM64 can emulate x64 via Prism, so penalize rather than hard-reject when no native ARM64 exists.
                score -= 40;
                reasons.Add("-40 x64 fallback on ARM64 host");
            }
            else if (targetArchitecture == PackageArchitecture.X64 && detectedArch == PackageArchitecture.X86)
            {
                // WoW64 fallback: heavy penalty compared to native x64.
                score -= 60;
                reasons.Add("-60 x86 WoW64 fallback on x64 host");
            }
            else
            {
                return Reject(asset, $"Incompatible architecture ({detectedArch} != {targetArchitecture})");
            }
        }
        else
        {
            // Unspecified architecture (e.g., foo-windows.zip)
            score += 20;
            reasons.Add("+20 unspecified architecture");
        }

        // 6. Portable format preference & installer .exe penalties
        bool looksLikeInstallerExe = lower.EndsWith(".exe", StringComparison.Ordinal) &&
            (tokens.Contains("setup") || tokens.Contains("installer") || tokens.Contains("install") ||
             tokens.Contains("nsis") || tokens.Contains("inno") || tokens.Contains("websetup") ||
             lower.Contains("setup", StringComparison.Ordinal) || lower.Contains("installer", StringComparison.Ordinal));

        if (looksLikeInstallerExe)
        {
            return Reject(asset, "Executable installer (*setup*/*installer*.exe) rejected for portable runtime");
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            score += 100;
            reasons.Add("+100 portable .zip archive");
        }
        else if (lower.EndsWith(".7z", StringComparison.Ordinal))
        {
            score += 95;
            reasons.Add("+95 portable .7z archive");
        }
        else if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            score += 80;
            reasons.Add("+80 portable .tar.gz archive");
        }
        else if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            score += 75;
            reasons.Add("+75 portable .tar.xz archive");
        }
        else if (lower.EndsWith(".exe", StringComparison.Ordinal))
        {
            score += 65;
            reasons.Add("+65 standalone portable .exe");
        }
        else
        {
            return Reject(asset, "Unsupported portable archive extension");
        }

        if (tokens.Contains("portable") || tokens.Contains("noinstall") || tokens.Contains("standalone"))
        {
            score += 45;
            reasons.Add("+45 explicit portable marker");
        }

        // Penalize updater/uninstaller/debug-ish variants that weren't hard-rejected
        if (tokens.Contains("debug"))
        {
            score -= 120;
            reasons.Add("-120 debug marker");
        }

        if (tokens.Contains("beta") || tokens.Contains("nightly") || tokens.Contains("alpha"))
        {
            score -= 10;
            reasons.Add("-10 prerelease variant token");
        }

        return new AssetScoreResult(asset, score, IsRejected: false, RejectionReason: null, Reasons: reasons);
    }

    /// <summary>
    /// GitLab release links carry free-text titles ("Windows: x64"). When the title names no file type,
    /// the file name in the download URL supplies it.
    /// </summary>
    private static string GetHeuristicName(ReleaseAsset asset)
    {
        string name = asset.Name.Trim();
        string lower = name.ToLowerInvariant();
        if (PortableSourceResolver.HasPortableExtension(name) || IsChecksumAsset(name) ||
            HasAnyExtension(lower, ChecksumAndSignatureExtensions) || HasAnyExtension(lower, DebugExtensions) ||
            HasAnyExtension(lower, NonWindowsExtensions) || HasAnyExtension(lower, InstallerExtensions))
        {
            return name;
        }

        string? fileName = PortableSourceResolver.GetUrlFileName(asset.DownloadUrl);
        return PortableSourceResolver.HasPortableExtension(fileName) ? $"{name} {fileName}" : name;
    }

    private static AssetScoreResult Reject(ReleaseAsset asset, string reason) =>
        new(asset, int.MinValue, IsRejected: true, RejectionReason: reason, Reasons: []);

    private static bool HasWindowsMarker(string lower, HashSet<string> tokens)
    {
        if (tokens.Contains("win") || tokens.Contains("windows") || tokens.Contains("win64") ||
            tokens.Contains("win32") || tokens.Contains("msvc") || tokens.Contains("mingw") ||
            tokens.Contains("mingw32") || tokens.Contains("mingw64") || tokens.Contains("w64") ||
            tokens.Contains("w32") || tokens.Contains("winarm64"))
        {
            return true;
        }

        return lower.Contains("pc-windows", StringComparison.Ordinal) ||
               lower.Contains("windows-", StringComparison.Ordinal) ||
               lower.Contains("-windows", StringComparison.Ordinal) ||
               lower.Contains("_windows", StringComparison.Ordinal) ||
               lower.Contains("win64", StringComparison.Ordinal) ||
               lower.Contains("win32", StringComparison.Ordinal);
    }

    private static PackageArchitecture? DetectArchitecture(string lower, HashSet<string> tokens)
    {
        if (tokens.Contains("arm64") || tokens.Contains("aarch64") || tokens.Contains("winarm64") ||
            lower.Contains("arm64", StringComparison.Ordinal) || lower.Contains("aarch64", StringComparison.Ordinal) ||
            Arm64BitRegex().IsMatch(lower))
        {
            return PackageArchitecture.Arm64;
        }

        if (tokens.Contains("x64") || tokens.Contains("amd64") || tokens.Contains("x86_64") ||
            tokens.Contains("win64") || tokens.Contains("w64") || tokens.Contains("mingw64") ||
            lower.Contains("x86_64", StringComparison.Ordinal) || lower.Contains("x86-64", StringComparison.Ordinal) ||
            lower.Contains("amd64", StringComparison.Ordinal) || lower.Contains("win64", StringComparison.Ordinal))
        {
            return PackageArchitecture.X64;
        }

        if (tokens.Contains("x86") || tokens.Contains("i386") || tokens.Contains("i686") ||
            tokens.Contains("ia32") || tokens.Contains("win32") || tokens.Contains("w32") ||
            tokens.Contains("386") || lower.Contains("i686", StringComparison.Ordinal) ||
            lower.Contains("win32", StringComparison.Ordinal))
        {
            return PackageArchitecture.X86;
        }

        // Check for standalone "arm" (32-bit ARM — reject on x64/arm64)
        if (tokens.Contains("armv7") || tokens.Contains("armhf") || tokens.Contains("armv6") || tokens.Contains("arm32") ||
            tokens.Contains("arm"))
        {
            return PackageArchitecture.Neutral; // Forces mismatch rejection
        }

        if (X64BitnessRegex().IsMatch(lower))
        {
            return PackageArchitecture.X64;
        }

        if (X86BitnessRegex().IsMatch(lower))
        {
            return PackageArchitecture.X86;
        }

        return null;
    }

    private static bool HasAnyExtension(string lowerName, string[] extensions)
    {
        foreach (string ext in extensions)
        {
            if (lowerName.EndsWith(ext, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> Tokenize(string lowerName)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= lowerName.Length; i++)
        {
            bool isWord = i < lowerName.Length && (char.IsLetterOrDigit(lowerName[i]));
            if (isWord && start < 0)
            {
                start = i;
            }
            else if (!isWord && start >= 0)
            {
                set.Add(lowerName[start..i]);
                start = -1;
            }
        }

        return set;
    }
}
