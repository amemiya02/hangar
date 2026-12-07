using System.Text.Json;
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

                bool nameMatches = string.IsNullOrEmpty(needle) ||
                                   appName.Contains(needle, StringComparison.OrdinalIgnoreCase);

                ScoopManifestDocument? doc = null;
                if (nameMatches)
                {
                    doc = await TryReadManifestAsync(file, cancellationToken);
                }
                else if (needle.Length >= 3)
                {
                    // Quick substring scan on raw text before full JSON deserialization for fast description matching.
                    string raw = await File.ReadAllTextAsync(file, cancellationToken);
                    if (raw.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        doc = TryDeserializeManifest(raw);
                    }
                }

                if (doc is not null)
                {
                    results.Add(new ScoopManifestEntry(bucketName, appName, file, doc));
                    if (results.Count >= limit)
                    {
                        return results;
                    }
                }
            }
        }

        return results;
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

    public static (string? Url, string? Sha256, IReadOnlyList<ShimDefinition> Shims, IReadOnlyList<string> Persist, IReadOnlyList<ShortcutDefinition> Shortcuts)
        ResolveManifestPayload(ScoopManifestDocument doc, PackageArchitecture arch)
    {
        ScoopArchitectureVariant? variant = arch switch
        {
            PackageArchitecture.Arm64 => doc.Architecture?.Arm64 ?? doc.Architecture?.X64,
            PackageArchitecture.X86 => doc.Architecture?.X86,
            _ => doc.Architecture?.X64 ?? doc.Architecture?.X86
        };

        string? rawUrl = ExtractFirstString(variant?.Url ?? doc.Url);
        if (rawUrl is not null)
        {
            // Scoop uses fragment suffix "#/dl.7z" or "#/rename.exe" to hint download filename; strip fragment for HTTP request.
            int hashIdx = rawUrl.IndexOf('#', StringComparison.Ordinal);
            if (hashIdx > 0)
            {
                rawUrl = rawUrl[..hashIdx];
            }
        }

        string? rawHash = ExtractFirstString(variant?.Hash ?? doc.Hash);
        string? sha256 = NormalizeScoopSha256(rawHash);

        var shims = ExtractBins(variant?.Bin ?? doc.Bin);
        var persist = ExtractPersist(doc.Persist);
        var shortcuts = ExtractShortcuts(variant?.Shortcuts ?? doc.Shortcuts);

        return (rawUrl, sha256, shims, persist, shortcuts);
    }

    private static string? NormalizeScoopSha256(string? rawHash)
    {
        if (string.IsNullOrWhiteSpace(rawHash))
        {
            return null;
        }

        string trimmed = rawHash.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["sha256:".Length..].Trim().ToLowerInvariant();
        }

        // Scoop defaults unprefixed 64-hex hashes to SHA-256; skip sha512:/sha1:/md5: prefixes.
        if (trimmed.Length == 64 && !trimmed.Contains(':', StringComparison.Ordinal))
        {
            return trimmed.ToLowerInvariant();
        }

        return null;
    }

    private static string? ExtractFirstString(JsonElement? element)
    {
        if (element is not { } el)
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Array => el.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.String).GetString(),
            _ => null
        };
    }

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
