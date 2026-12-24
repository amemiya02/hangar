using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Runtime;

/// <summary>
/// Discovers existing manually extracted portable applications (e.g., inside E:\Tools),
/// extracts their PE FileVersion metadata, and adopts them non-destructively into Hangar's
/// SQLite inventory for unified update tracking and safe atomic in-place upgrades.
/// </summary>
public sealed class PortableAdoptionService(
    HangarPaths paths,
    HangarRepository repository,
    ShimManager shimManager,
    AuditLogger auditLogger)
{
    private static readonly string[] IgnoredFolderNames =
    [
        "data", "cache", "logs", "shims", "persist", "temp", "tmp", ".git"
    ];

    public IReadOnlyList<ScannedPortableFolder> ScanDirectory(
        string rootDirectory,
        IReadOnlyCollection<InstalledPackageRecord> existingPackages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        string fullRoot = Path.GetFullPath(rootDirectory.Trim());
        if (!Directory.Exists(fullRoot))
        {
            return [];
        }

        var existingByDir = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);
        var existingById = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in existingPackages)
        {
            if (pkg.Provider != PackageProviderKind.Portable)
            {
                continue;
            }

            existingById[pkg.PackageId] = pkg;
            if (!string.IsNullOrWhiteSpace(pkg.InstallDir))
            {
                string normDir = NormalizePath(pkg.InstallDir);
                existingByDir[normDir] = pkg;
            }
        }

        string hangarExeDir = NormalizePath(AppContext.BaseDirectory);
        var discovered = new List<ScannedPortableFolder>();

        foreach (string subDir in Directory.EnumerateDirectories(fullRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string folderName = Path.GetFileName(subDir);
            if (string.IsNullOrWhiteSpace(folderName) ||
                folderName.StartsWith('.') ||
                folderName.Contains(".__hangar_", StringComparison.OrdinalIgnoreCase) ||
                IgnoredFolderNames.Contains(folderName, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedSubDir = NormalizePath(subDir);
            if (string.Equals(normalizedSubDir, hangarExeDir, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(subDir, "Hangar.App.exe")))
            {
                // Skip Hangar's own installation directory (managed by SelfUpdateService).
                continue;
            }

            string suggestedId = PackageKey.SanitizePortableAppId(folderName);
            var (mainExeRel, detectedVer) = DetectExecutableAndVersion(subDir);

            // Skip empty/non-executable folders unless they are already managed by Hangar.
            existingByDir.TryGetValue(normalizedSubDir, out var matched);
            if (matched is null)
            {
                existingById.TryGetValue(suggestedId, out matched);
            }

            if (mainExeRel is null && matched is null)
            {
                continue;
            }

            discovered.Add(new ScannedPortableFolder(
                FolderPath: subDir,
                FolderName: folderName,
                SuggestedAppId: matched?.PackageId ?? suggestedId,
                MainExecutableRelativePath: mainExeRel,
                DetectedVersion: detectedVer ?? matched?.CurrentVersion,
                IsAlreadyManaged: matched is not null,
                ManagedRepoUrl: matched?.RepoUrl));
        }

        return discovered;
    }

    public static (string? MainExeRelativePath, string? DetectedVersion) DetectExecutableAndVersion(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return (null, null);
        }

        string searchBase = folderPath;
        string currentSub = Path.Combine(folderPath, "current");
        if (Directory.Exists(currentSub))
        {
            searchBase = currentSub;
        }

        string folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var candidates = new List<FileInfo>();

        try
        {
            foreach (string exe in Directory.EnumerateFiles(searchBase, "*.exe", SearchOption.TopDirectoryOnly))
            {
                candidates.Add(new FileInfo(exe));
            }

            if (candidates.Count == 0)
            {
                // One-level nested search (e.g., bin\tool.exe)
                foreach (string sub in Directory.EnumerateDirectories(searchBase))
                {
                    if (ReparsePointManager.IsReparsePoint(sub))
                    {
                        continue;
                    }

                    foreach (string exe in Directory.EnumerateFiles(sub, "*.exe", SearchOption.TopDirectoryOnly))
                    {
                        candidates.Add(new FileInfo(exe));
                    }
                }
            }
        }
        catch
        {
            return (null, null);
        }

        var filtered = candidates
            .Where(f => !IsHelperOrUninstallerExe(f.Name))
            .ToList();

        if (filtered.Count == 0)
        {
            filtered = candidates;
        }

        if (filtered.Count == 0)
        {
            return (null, null);
        }

        FileInfo best = filtered
            .OrderByDescending(f => ScoreMainExecutable(f, folderName))
            .ThenByDescending(f => f.Length)
            .First();

        string relPath = Path.GetRelativePath(searchBase, best.FullName);
        string? version = ReadNormalizedFileVersion(best.FullName) ?? TryExtractVersionFromFolderName(folderName);
        return (relPath, version);
    }

    public async Task<PackageOperationResult> AdoptExistingDirectoryAsync(
        PortableAdoptRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        paths.EnsureDirectoriesExist();

        string fullDir = NormalizePath(request.FolderPath);
        if (!Directory.Exists(fullDir))
        {
            return new PackageOperationResult(
                Succeeded: false,
                PackageId: request.AppId ?? request.FolderPath,
                Provider: PackageProviderKind.Portable,
                Message: $"Directory not found: '{fullDir}'.");
        }

        string folderName = Path.GetFileName(fullDir);
        string appId = PackageKey.SanitizePortableAppId(
            string.IsNullOrWhiteSpace(request.AppId) ? folderName : request.AppId);
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? folderName : request.DisplayName.Trim();

        string? normalizedRepo = NormalizeRepositoryUrl(request.RepoUrl, out string resolvedSource);
        string source = !string.IsNullOrWhiteSpace(request.Source)
            ? request.Source.Trim().ToLowerInvariant()
            : resolvedSource;

        var (mainExeRel, detectedVer) = DetectExecutableAndVersion(fullDir);
        string version = !string.IsNullOrWhiteSpace(request.Version)
            ? NormalizeVersionString(request.Version) ?? request.Version.Trim()
            : detectedVer ?? "0.0.0";

        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, appId, source);
        var persistMappings = PortableRuntimeService.CreateInPlacePersistMappings(canonicalId, fullDir, request.PersistPaths);
        var existing = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var record = new InstalledPackageRecord
        {
            Id = canonicalId,
            Provider = PackageProviderKind.Portable,
            PackageId = appId,
            DisplayName = displayName,
            Source = source,
            CurrentVersion = version,
            PinnedVersion = existing?.PinnedVersion,
            Architecture = EnumDatabaseConversions.GetHostArchitecture(),
            InstallScope = PackageInstallScope.User,
            InstallDir = fullDir,
            RepoUrl = normalizedRepo ?? existing?.RepoUrl,
            AssetMatchRule = !string.IsNullOrWhiteSpace(request.AssetMatchRule) ? request.AssetMatchRule.Trim() : existing?.AssetMatchRule,
            AssetMatchMode = !string.IsNullOrWhiteSpace(request.AssetMatchRule) ? request.AssetMatchMode : (existing?.AssetMatchMode ?? request.AssetMatchMode),
            StripRoot = true,
            Status = PackageInstallStatus.Installed,
            InstalledAtUtc = existing?.InstalledAtUtc ?? now,
            UpdatedAtUtc = now
        };

        await repository.UpsertInstalledPackageAsync(record, cancellationToken);
        await repository.RecordVersionAsync(
            new PackageVersionRecord
            {
                InstalledPackageId = canonicalId,
                Version = version,
                InstallPath = fullDir,
                AssetName = mainExeRel,
                IsActive = true,
                Retained = true,
                InstalledAtUtc = now
            },
            markAsActive: true,
            cancellationToken: cancellationToken);

        if (persistMappings.Count > 0)
        {
            await repository.ReplacePersistMappingsAsync(canonicalId, persistMappings, cancellationToken);
        }

        foreach (var shim in request.Shims)
        {
            await shimManager.CreateOrUpdateShimAsync(
                canonicalId,
                appId,
                shim,
                targetBaseDirectoryOverride: fullDir,
                cancellationToken: cancellationToken);
        }

        await auditLogger.RecordAsync(
            "adopt",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            appId,
            existing?.CurrentVersion,
            version,
            new Dictionary<string, string>
            {
                ["install_dir"] = fullDir,
                ["repo"] = normalizedRepo ?? string.Empty
            },
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: true,
            PackageId: appId,
            Provider: PackageProviderKind.Portable,
            Version: version,
            Message: string.IsNullOrWhiteSpace(normalizedRepo)
                ? $"Adopted '{displayName}' ({version}) from {fullDir}."
                : $"Adopted '{displayName}' ({version}) from {fullDir} linked to {normalizedRepo}.");
    }

    public static string? NormalizeRepositoryUrl(string? rawRepo, out string source)
    {
        if (string.IsNullOrWhiteSpace(rawRepo))
        {
            source = "local";
            return null;
        }

        string trimmed = rawRepo.Trim().TrimEnd('/');
        if (trimmed.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
        {
            source = "gitlab";
            return trimmed;
        }

        if (trimmed.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.github.com/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase)))
        {
            string[] segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2)
            {
                string repoName = segs[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segs[1][..^4] : segs[1];
                source = "github";
                return $"{segs[0]}/{repoName}";
            }
        }

        string[] parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && !trimmed.Contains("://", StringComparison.Ordinal))
        {
            string repoName = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
            source = "github";
            return $"{parts[0]}/{repoName}";
        }

        source = trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "direct" : "github";
        return trimmed;
    }

    public static string? ReadNormalizedFileVersion(string exePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            return NormalizeVersionString(info.ProductVersion)
                   ?? NormalizeVersionString(info.FileVersion);
        }
        catch
        {
            return null;
        }
    }

    public static string? NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string cleaned = raw.Trim();
        int plusIdx = cleaned.IndexOf('+', StringComparison.Ordinal);
        if (plusIdx > 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        int spaceIdx = cleaned.IndexOf(' ', StringComparison.Ordinal);
        if (spaceIdx > 0)
        {
            cleaned = cleaned[..spaceIdx];
        }

        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        cleaned = cleaned.Replace(',', '.').Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || !char.IsDigit(cleaned[0]))
        {
            return null;
        }

        // Trim redundant trailing ".0" on 4-part Windows PE versions (e.g. "0.1.2.0" -> "0.1.2", "1.4.0.0" -> "1.4.0")
        string[] segs = cleaned.Split('.');
        if (segs.Length == 4 && segs[3] == "0")
        {
            cleaned = $"{segs[0]}.{segs[1]}.{segs[2]}";
        }

        return cleaned is "0.0.0" or "0.0.0.0" or "0.0" ? null : cleaned;
    }

    private static string? TryExtractVersionFromFolderName(string folderName)
    {
        // e.g. "Everything-1.4.1.1024.x64" or "CrystalDiskInfo9_1_1"
        for (int i = 0; i < folderName.Length; i++)
        {
            if (char.IsDigit(folderName[i]))
            {
                int start = i;
                int end = i;
                while (end < folderName.Length && (char.IsDigit(folderName[end]) || folderName[end] is '.' or '_'))
                {
                    end++;
                }

                string token = folderName[start..end].Replace('_', '.').Trim('.');
                if (token.Contains('.', StringComparison.Ordinal))
                {
                    return NormalizeVersionString(token);
                }
            }
        }

        return null;
    }

    private static bool IsHelperOrUninstallerExe(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        return lower.Contains("unins", StringComparison.Ordinal) ||
               lower.Contains("uninstall", StringComparison.Ordinal) ||
               lower.Contains("crash", StringComparison.Ordinal) ||
               lower.Contains("updater", StringComparison.Ordinal) ||
               lower.Contains("restartagent", StringComparison.Ordinal) ||
               lower.Contains("elevat", StringComparison.Ordinal);
    }

    private static int ScoreMainExecutable(FileInfo file, string folderName)
    {
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        string cleanFolder = folderName.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        string cleanStem = stem.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);

        if (string.Equals(stem, folderName, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (string.Equals(cleanStem, cleanFolder, StringComparison.OrdinalIgnoreCase))
        {
            return 90;
        }

        if (cleanFolder.StartsWith(cleanStem, StringComparison.OrdinalIgnoreCase) ||
            cleanStem.StartsWith(cleanFolder, StringComparison.OrdinalIgnoreCase))
        {
            return 70;
        }

        return 10;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
