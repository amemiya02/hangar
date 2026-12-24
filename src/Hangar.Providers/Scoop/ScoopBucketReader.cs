using System.Security.Cryptography;
using System.Text.Json;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;

namespace Hangar.Providers.Scoop;

public sealed record ScoopManifestEntry(
    string Bucket,
    string Name,
    string FilePath,
    ScoopManifestDocument Manifest);

public sealed record ScoopInstalledApp(
    string Name,
    string Bucket,
    string InstalledVersion,
    string CurrentDirectory,
    PackageArchitecture Architecture,
    bool IsHeld);

public sealed record ScoopHash(HashAlgorithmName Algorithm, string Hex);

/// <summary>What a manifest declares for one architecture, in the form the installer needs.</summary>
public sealed record ScoopManifestPayload
{
    public string? Url { get; init; }

    /// <summary>The name Scoop gives the download: the "#/name" suffix of the URL, else the file name in the URL.</summary>
    public string? FileName { get; init; }
    public ScoopHash? Hash { get; init; }
    public string? Sha256 => Hash?.Algorithm == HashAlgorithmName.SHA256 ? Hash.Hex : null;
    public string? ExtractDir { get; init; }
    public IReadOnlyList<ShimDefinition> Shims { get; init; } = [];
    public IReadOnlyList<string> Persist { get; init; } = [];
    public IReadOnlyList<ShortcutDefinition> Shortcuts { get; init; } = [];

    /// <summary>Scripts of the manifest that Hangar does not run.</summary>
    public IReadOnlyList<string> SkippedScripts { get; init; } = [];

    /// <summary>Why Hangar cannot install this manifest, or null when it can.</summary>
    public string? UnsupportedReason { get; init; }
}

/// <summary>
/// Reads local Scoop Git buckets and installed Scoop app manifests directly from NTFS in C#.
/// ZERO PowerShell process spawning or stdout scraping.
/// </summary>
public sealed class ScoopBucketReader
{
    public ScoopBucketReader(string? scoopRootOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(scoopRootOverride))
        {
            ScoopRoot = Path.GetFullPath(scoopRootOverride);
        }
        else
        {
            string? envScoop = Environment.GetEnvironmentVariable("SCOOP");
            ScoopRoot = !string.IsNullOrWhiteSpace(envScoop)
                ? Path.GetFullPath(envScoop)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop");
        }

        BucketsDirectory = Path.Combine(ScoopRoot, "buckets");
        AppsDirectory = Path.Combine(ScoopRoot, "apps");
    }

    public string ScoopRoot { get; }
    public string BucketsDirectory { get; }
    public string AppsDirectory { get; }

    public bool IsScoopPresent() => Directory.Exists(BucketsDirectory) || Directory.Exists(AppsDirectory);

    public IReadOnlyList<string> GetBucketNames()
    {
        if (!Directory.Exists(BucketsDirectory))
        {
            return [];
        }

        return Directory.EnumerateDirectories(BucketsDirectory)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<ScoopManifestEntry>> SearchManifestsAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(BucketsDirectory))
        {
            return [];
        }

        string needle = query.Trim();
        var results = new List<ScoopManifestEntry>();
        var nameMatches = new List<(int Rank, string Bucket, string Name, string File)>();
        var others = new List<(string Bucket, string Name, string File)>();

        foreach (string bucketDir in Directory.EnumerateDirectories(BucketsDirectory))
        {
            string bucketName = Path.GetFileName(bucketDir);
            string manifestDir = Directory.Exists(Path.Combine(bucketDir, "bucket"))
                ? Path.Combine(bucketDir, "bucket")
                : bucketDir;

            foreach (string file in Directory.EnumerateFiles(manifestDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string appName = Path.GetFileNameWithoutExtension(file);
                if (GetNameRank(appName, needle) is { } rank)
                {
                    nameMatches.Add((rank, bucketName, appName, file));
                }
                else
                {
                    others.Add((bucketName, appName, file));
                }
            }
        }

        IEnumerable<(int Rank, string Bucket, string Name, string File)> ranked = needle.Length == 0
            ? nameMatches
            : nameMatches.OrderBy(m => m.Rank).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var (_, bucket, name, file) in ranked)
        {
            if (results.Count >= limit)
            {
                return results;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (await TryReadManifestAsync(file, cancellationToken) is { } doc)
            {
                results.Add(new ScoopManifestEntry(bucket, name, file, doc));
            }
        }

        if (needle.Length < 3)
        {
            return results;
        }

        foreach (var (bucket, name, file) in others.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (results.Count >= limit)
            {
                return results;
            }

            // Most manifests do not contain the text at all, so parse only those that do.
            string raw = await File.ReadAllTextAsync(file, cancellationToken);
            if (raw.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                TryDeserializeManifest(raw) is { } doc &&
                DescribesText(doc, needle))
            {
                results.Add(new ScoopManifestEntry(bucket, name, file, doc));
            }
        }

        return results;
    }

    private static int? GetNameRank(string appName, string needle) =>
        needle.Length == 0 || appName.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 0
        : appName.StartsWith(needle, StringComparison.OrdinalIgnoreCase) ? 1
        : appName.Contains(needle, StringComparison.OrdinalIgnoreCase) ? 2
        : null;

    /// <summary>Looks at the description, commands and Start Menu names, but not at URLs and hashes.</summary>
    private static bool DescribesText(ScoopManifestDocument doc, string needle)
    {
        ScoopArchitectureVariant?[] variants = [doc.Architecture?.X64, doc.Architecture?.Arm64, doc.Architecture?.X86];
        return (doc.Description?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
               variants.Select(v => v?.Bin).Append(doc.Bin)
                   .SelectMany(ExtractBins)
                   .Any(bin => bin.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                               bin.TargetRelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase)) ||
               variants.Select(v => v?.Shortcuts).Append(doc.Shortcuts)
                   .SelectMany(ExtractShortcuts)
                   .Any(shortcut => shortcut.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<ScoopManifestEntry?> FindManifestAsync(
        string appName,
        string? bucket = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(BucketsDirectory))
        {
            return null;
        }

        IEnumerable<string> buckets = string.IsNullOrWhiteSpace(bucket)
            ? GetBucketNames()
            : [bucket];

        foreach (string b in buckets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string bucketDir = Path.Combine(BucketsDirectory, b);
            string nested = Path.Combine(bucketDir, "bucket", appName + ".json");
            string flat = Path.Combine(bucketDir, appName + ".json");
            string? path = File.Exists(nested) ? nested : (File.Exists(flat) ? flat : null);
            if (path is null)
            {
                continue;
            }

            var doc = await TryReadManifestAsync(path, cancellationToken);
            if (doc is not null)
            {
                return new ScoopManifestEntry(b, appName, path, doc);
            }
        }

        return null;
    }

    /// <summary>True when Scoop itself installed the app, as opposed to Hangar installing it from a Scoop manifest.</summary>
    public bool IsInstalledByScoop(string appName) => Directory.Exists(Path.Combine(AppsDirectory, appName, "current"));

    public async Task<IReadOnlyList<ScoopInstalledApp>> GetInstalledScoopAppsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(AppsDirectory))
        {
            return [];
        }

        var installed = new List<ScoopInstalledApp>();
        foreach (string appDir in Directory.EnumerateDirectories(AppsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string appName = Path.GetFileName(appDir);
            if (string.Equals(appName, "scoop", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string currentDir = Path.Combine(appDir, "current");
            string manifestPath = Path.Combine(currentDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            var manifest = await TryReadManifestAsync(manifestPath, cancellationToken);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                continue;
            }

            string bucket = "main";
            var arch = EnumDatabaseConversions.GetHostArchitecture();
            bool isHeld = false;

            string installInfoPath = Path.Combine(currentDir, "install.json");
            if (File.Exists(installInfoPath))
            {
                try
                {
                    await using var fs = File.OpenRead(installInfoPath);
                    var info = await JsonSerializer.DeserializeAsync(
                        fs,
                        ScoopJsonContext.Default.ScoopInstallInfoDocument,
                        cancellationToken);
                    if (info is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(info.Bucket))
                        {
                            bucket = info.Bucket;
                        }

                        if (!string.IsNullOrWhiteSpace(info.Architecture))
                        {
                            arch = info.Architecture.ToLowerInvariant() switch
                            {
                                "arm64" => PackageArchitecture.Arm64,
                                "32bit" => PackageArchitecture.X86,
                                _ => PackageArchitecture.X64
                            };
                        }

                        isHeld = info.Hold == true;
                    }
                }
                catch
                {
                    // Tolerate malformed install.json
                }
            }

            installed.Add(new ScoopInstalledApp(
                appName,
                bucket,
                manifest.Version,
                currentDir,
                arch,
                isHeld));
        }

        return installed.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ScoopManifestPayload ResolveManifestPayload(ScoopManifestDocument doc, PackageArchitecture arch)
    {
        ScoopArchitectureVariant? variant = arch switch
        {
            PackageArchitecture.Arm64 => doc.Architecture?.Arm64 ?? doc.Architecture?.X64,
            PackageArchitecture.X86 => doc.Architecture?.X86,
            _ => doc.Architecture?.X64 ?? doc.Architecture?.X86
        };

        var urls = ExtractStrings(variant?.Url ?? doc.Url);
        string? url = urls.FirstOrDefault();
        string? fileName = null;
        if (url is not null)
        {
            // Scoop uses the fragment "#/dl.7z" or "#/rename.exe" to name the download; it is not part of the HTTP request.
            int hashIdx = url.IndexOf('#', StringComparison.Ordinal);
            if (hashIdx > 0)
            {
                fileName = url[hashIdx..].StartsWith("#/", StringComparison.Ordinal) ? url[(hashIdx + 2)..] : null;
                url = url[..hashIdx];
            }

            if (string.IsNullOrWhiteSpace(fileName))
            {
                string? leaf = PortableSourceResolver.GetUrlFileName(url);
                fileName = leaf is not null && leaf.Contains('.', StringComparison.Ordinal) ? leaf : null;
            }
        }

        // Hashes are listed in the order of the URLs, so the first one belongs to the first URL.
        string? rawHash = ExtractStrings(variant?.Hash ?? doc.Hash).FirstOrDefault();
        var hash = ParseHash(rawHash);

        var skippedScripts = new List<string>();
        if (ExtractStrings(variant?.PreInstall ?? doc.PreInstall).Count > 0)
        {
            skippedScripts.Add("pre_install");
        }

        if (ExtractStrings(variant?.PostInstall ?? doc.PostInstall).Count > 0)
        {
            skippedScripts.Add("post_install");
        }

        string? unsupported =
            doc.InnoSetup == true ? "it is an Inno Setup installer"
            : (variant?.Installer ?? doc.Installer) is { ValueKind: JsonValueKind.Object } ? "it runs an installer"
            : urls.Count > 1 ? $"it downloads {urls.Count} files that belong together"
            : fileName is not null && !PortableSourceResolver.HasPortableExtension(fileName) ? $"'{fileName}' is not a format Hangar can extract"
            : !string.IsNullOrWhiteSpace(rawHash) && hash is null ? $"its hash '{rawHash}' has an unknown algorithm or a wrong length"
            : null;

        return new ScoopManifestPayload
        {
            Url = url,
            FileName = fileName,
            Hash = hash,
            ExtractDir = ExtractStrings(variant?.ExtractDir ?? doc.ExtractDir).FirstOrDefault(),
            Shims = ExtractBins(variant?.Bin ?? doc.Bin),
            Persist = ExtractPersist(doc.Persist),
            Shortcuts = ExtractShortcuts(variant?.Shortcuts ?? doc.Shortcuts),
            SkippedScripts = skippedScripts,
            UnsupportedReason = unsupported
        };
    }

    /// <summary>Reads "algorithm:hex"; a hash without a prefix is SHA-256.</summary>
    private static ScoopHash? ParseHash(string? rawHash)
    {
        if (string.IsNullOrWhiteSpace(rawHash))
        {
            return null;
        }

        string trimmed = rawHash.Trim().ToLowerInvariant();
        int colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        string hex = trimmed[(colon + 1)..].Trim();
        (HashAlgorithmName Name, int HexLength)? algorithm = (colon < 0 ? "sha256" : trimmed[..colon].Trim()) switch
        {
            "sha256" => (HashAlgorithmName.SHA256, 64),
            "sha512" => (HashAlgorithmName.SHA512, 128),
            "sha1" => (HashAlgorithmName.SHA1, 40),
            "md5" => (HashAlgorithmName.MD5, 32),
            _ => null
        };

        return algorithm is { } known && hex.Length == known.HexLength && hex.All(char.IsAsciiHexDigit)
            ? new ScoopHash(known.Name, hex)
            : null;
    }

    /// <summary>The non-empty strings of a manifest value that is either one string or an array of strings.</summary>
    private static List<string> ExtractStrings(JsonElement? element) =>
        element switch
        {
            { ValueKind: JsonValueKind.String } single => string.IsNullOrWhiteSpace(single.GetString()) ? [] : [single.GetString()!],
            { ValueKind: JsonValueKind.Array } array => array.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                .Select(e => e.GetString()!)
                .ToList(),
            _ => []
        };

    private static List<ShimDefinition> ExtractBins(JsonElement? element)
    {
        var shims = new List<ShimDefinition>();
        if (element is not { } el)
        {
            return shims;
        }

        if (el.ValueKind == JsonValueKind.String && el.GetString() is { } single)
        {
            shims.Add(new ShimDefinition(Path.GetFileNameWithoutExtension(single), single));
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                {
                    shims.Add(new ShimDefinition(Path.GetFileNameWithoutExtension(s), s));
                }
                else if (item.ValueKind == JsonValueKind.Array)
                {
                    var parts = item.EnumerateArray()
                        .Where(p => p.ValueKind == JsonValueKind.String)
                        .Select(p => p.GetString()!)
                        .ToList();
                    if (parts.Count >= 2)
                    {
                        shims.Add(new ShimDefinition(parts[1], parts[0], parts.Count >= 3 ? parts[2] : null));
                    }
                    else if (parts.Count == 1)
                    {
                        shims.Add(new ShimDefinition(Path.GetFileNameWithoutExtension(parts[0]), parts[0]));
                    }
                }
            }
        }

        return shims;
    }

    private static List<string> ExtractPersist(JsonElement? element)
    {
        var list = new List<string>();
        if (element is not { } el)
        {
            return list;
        }

        if (el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
        {
            list.Add(s);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } p)
                {
                    list.Add(p);
                }
                else if (item.ValueKind == JsonValueKind.Array)
                {
                    var first = item.EnumerateArray().FirstOrDefault();
                    if (first.ValueKind == JsonValueKind.String && first.GetString() is { } firstPath)
                    {
                        list.Add(firstPath);
                    }
                }
            }
        }

        return list;
    }

    private static List<ShortcutDefinition> ExtractShortcuts(JsonElement? element)
    {
        var list = new List<ShortcutDefinition>();
        if (element is not { } el || el.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var parts = item.EnumerateArray()
                .Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : null)
                .ToList();
            if (parts.Count >= 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                list.Add(new ShortcutDefinition(
                    Name: parts[1]!,
                    TargetRelativePath: parts[0]!,
                    Arguments: parts.Count >= 3 ? parts[2] : null,
                    IconRelativePath: parts.Count >= 4 ? parts[3] : null));
            }
        }

        return list;
    }

    private static async Task<ScoopManifestDocument?> TryReadManifestAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var fs = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(
                fs,
                ScoopJsonContext.Default.ScoopManifestDocument,
                cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static ScoopManifestDocument? TryDeserializeManifest(string rawJson)
    {
        try
        {
            return JsonSerializer.Deserialize(rawJson, ScoopJsonContext.Default.ScoopManifestDocument);
        }
        catch
        {
            return null;
        }
    }
}
