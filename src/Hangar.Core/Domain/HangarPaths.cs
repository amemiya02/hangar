namespace Hangar.Core.Domain;

/// <summary>
/// Canonical filesystem layout rooted at %LocalAppData%\Hangar (or an overridden test root).
/// </summary>
public sealed class HangarPaths
{
    public const string SettingsProviderKey = "portable";
    public const string SettingsAppsDirectoryKey = "apps_dir";

    private string _appsDirectory;

    public HangarPaths(string? rootDirectory = null, string? customAppsDirectory = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hangar")
            : Path.GetFullPath(rootDirectory);

        RootDirectory = baseDir;
        DefaultAppsDirectory = Path.Combine(baseDir, "apps");
        _appsDirectory = DefaultAppsDirectory;
        SetCustomAppsDirectory(customAppsDirectory);
        PersistDirectory = Path.Combine(baseDir, "persist");
        ShimsDirectory = Path.Combine(baseDir, "shims");
        CacheDirectory = Path.Combine(baseDir, "cache");
        DownloadsDirectory = Path.Combine(CacheDirectory, "downloads");
        LogsDirectory = Path.Combine(baseDir, "logs");
        DatabasePath = Path.Combine(baseDir, "hangar.db");
        DefaultManifestPath = Path.Combine(baseDir, "hangar.toml");
        StartMenuProgramsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Hangar");
    }

    public string RootDirectory { get; }
    public string DefaultAppsDirectory { get; }
    public string AppsDirectory => _appsDirectory;
    public bool HasCustomAppsDirectory => !string.Equals(_appsDirectory, DefaultAppsDirectory, StringComparison.OrdinalIgnoreCase);
    public string PersistDirectory { get; }
    public string ShimsDirectory { get; }
    public string CacheDirectory { get; }
    public string DownloadsDirectory { get; }
    public string LogsDirectory { get; }
    public string DatabasePath { get; }
    public string DefaultManifestPath { get; }
    public string StartMenuProgramsDirectory { get; }

    public void SetCustomAppsDirectory(string? customDirectory)
    {
        _appsDirectory = string.IsNullOrWhiteSpace(customDirectory)
            ? DefaultAppsDirectory
            : Path.GetFullPath(customDirectory.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public string GetAppRoot(string appId) => Path.Combine(AppsDirectory, PackageKey.SanitizePortableAppId(appId));

    public string GetAppVersionDir(string appId, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string safeVersion = SanitizeVersionSegment(version);
        return Path.Combine(GetAppRoot(appId), safeVersion);
    }

    public string GetAppCurrentJunction(string appId) => Path.Combine(GetAppRoot(appId), "current");

    public string GetAppPersistDir(string appId) => Path.Combine(PersistDirectory, PackageKey.SanitizePortableAppId(appId));

    public string GetShimExePath(string shimName) => Path.Combine(ShimsDirectory, $"{NormalizeShimName(shimName)}.exe");

    public string GetShimManifestPath(string shimName) => Path.Combine(ShimsDirectory, $"{NormalizeShimName(shimName)}.shim");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(AppsDirectory);
        Directory.CreateDirectory(PersistDirectory);
        Directory.CreateDirectory(ShimsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(DownloadsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public static string NormalizeShimName(string shimName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shimName);
        string trimmed = shimName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        if (trimmed.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || trimmed is "." or "..")
        {
            throw new ArgumentException($"Invalid shim name: '{shimName}'.", nameof(shimName));
        }

        return trimmed.ToLowerInvariant();
    }

    public static string SanitizeVersionSegment(string version)
    {
        string trimmed = version.Trim();
        if (trimmed.StartsWith('v') && trimmed.Length > 1 && char.IsDigit(trimmed[1]))
        {
            trimmed = trimmed[1..];
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = trimmed.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string cleaned = new string(chars).Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            throw new ArgumentException($"Invalid version segment: '{version}'.", nameof(version));
        }

        return cleaned;
    }
}
