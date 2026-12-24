using System.Globalization;
using System.Text;
using Hangar.Core.Domain;
using Tomlyn;
using Tomlyn.Model;

namespace Hangar.Core.Declarative;

/// <summary>
/// Parses and deterministically serializes Git-friendly hangar.toml machine state manifests.
/// </summary>
public static class HangarTomlSerializer
{
    private const int SupportedSchemaVersion = 1;

    public static HangarManifest Parse(string tomlContent)
    {
        ArgumentNullException.ThrowIfNull(tomlContent);
        // Normalize bare CR line endings (e.g. from WinUI 3 multiline TextBox) to LF for strict TOML v1.0 compliance.
        string normalized = tomlContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

        TomlTable root = TomlSerializer.Deserialize<TomlTable>(normalized)
            ?? throw new FormatException("hangar.toml could not be parsed as a valid TOML table.");

        int schemaVersion = GetOptionalInt(root, "schema_version") ?? SupportedSchemaVersion;
        if (schemaVersion > SupportedSchemaVersion)
        {
            throw new FormatException($"hangar.toml has 'schema_version' {schemaVersion}, but this version of Hangar supports up to {SupportedSchemaVersion}.");
        }

        string? machineName = GetOptionalString(root, "machine_name");

        var unknownKeys = new List<string>();
        CollectUnknownKeys(root, null, unknownKeys, "schema_version", "machine_name", "settings", "winget", "scoop", "portable", "dsc");
        var settings = ParseSettings(GetOptionalTable(root, "settings"), unknownKeys);
        var winget = ParseWinGet(GetTableArray(root, "winget"), unknownKeys);
        var scoop = ParseScoop(GetTableArray(root, "scoop"), unknownKeys);
        var portable = ParsePortable(GetTableArray(root, "portable"), unknownKeys);
        var dsc = ParseDsc(GetTableArray(root, "dsc"), unknownKeys);

        return new HangarManifest
        {
            SchemaVersion = schemaVersion,
            MachineName = machineName,
            Settings = settings,
            WinGet = winget,
            Scoop = scoop,
            Portable = portable,
            Dsc = dsc,
            UnknownKeys = unknownKeys.Distinct(StringComparer.Ordinal).ToList()
        };
    }

    public static async Task<HangarManifest> ParseFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        string content = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
        return Parse(content) with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath)) };
    }

    public static string Serialize(HangarManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var sb = new StringBuilder(2048);
        sb.AppendLine("# Hangar declarative machine-state manifest (hangar.toml)");
        AppendKv(sb, "schema_version", manifest.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(manifest.MachineName))
        {
            AppendKv(sb, "machine_name", Quote(manifest.MachineName));
        }

        sb.AppendLine();
        sb.AppendLine("[settings]");
        AppendKv(sb, "max_concurrency", Math.Clamp(manifest.Settings.MaxConcurrency, 1, 16).ToString(CultureInfo.InvariantCulture));
        AppendKv(sb, "run_defender_scan", Bool(manifest.Settings.RunDefenderScan));
        AppendKv(sb, "require_checksum_verification", Bool(manifest.Settings.RequireChecksumVerification));
        AppendKv(sb, "prune_unmanaged_packages", Bool(manifest.Settings.PruneUnmanagedPackages));
        if (!string.IsNullOrWhiteSpace(manifest.Settings.ProxyUrl))
        {
            AppendKv(sb, "proxy_url", Quote(manifest.Settings.ProxyUrl));
        }

        if (!string.IsNullOrWhiteSpace(manifest.Settings.MirrorPrefix))
        {
            AppendKv(sb, "mirror_prefix", Quote(manifest.Settings.MirrorPrefix));
        }

        foreach (var pkg in manifest.WinGet.OrderBy(p => p.Source, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("[[winget]]");
            AppendKv(sb, "id", Quote(pkg.Id));
            AppendKv(sb, "source", Quote(string.IsNullOrWhiteSpace(pkg.Source) ? "winget" : pkg.Source));
            if (!string.IsNullOrWhiteSpace(pkg.Version))
            {
                AppendKv(sb, "version", Quote(pkg.Version));
            }

            if (pkg.Scope != PackageInstallScope.User)
            {
                AppendKv(sb, "scope", Quote(pkg.Scope.ToDbValue()));
            }

            if (!string.IsNullOrWhiteSpace(pkg.CustomArgs))
            {
                AppendKv(sb, "custom_args", Quote(pkg.CustomArgs));
            }

            if (!string.IsNullOrWhiteSpace(pkg.OverrideArgs))
            {
                AppendKv(sb, "override_args", Quote(pkg.OverrideArgs));
            }
        }

        foreach (var app in manifest.Scoop.OrderBy(a => a.Bucket, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("[[scoop]]");
            AppendKv(sb, "bucket", Quote(string.IsNullOrWhiteSpace(app.Bucket) ? "main" : app.Bucket));
            AppendKv(sb, "name", Quote(app.Name));
            if (!string.IsNullOrWhiteSpace(app.Version))
            {
                AppendKv(sb, "version", Quote(app.Version));
            }
        }

        foreach (var app in manifest.Portable.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("[[portable]]");
            AppendKv(sb, "id", Quote(app.Id));
            AppendKv(sb, "repo", Quote(app.Repo));
            AppendKv(sb, "source", Quote(string.IsNullOrWhiteSpace(app.Source) ? "github" : app.Source));
            if (!string.IsNullOrWhiteSpace(app.Version))
            {
                AppendKv(sb, "version", Quote(app.Version));
            }

            if (!string.IsNullOrWhiteSpace(app.AssetMatch))
            {
                AppendKv(sb, "asset_match", Quote(app.AssetMatch));
                AppendKv(sb, "asset_match_mode", Quote(app.AssetMatchMode.ToDbValue()));
            }

            if (app.StripRoot.HasValue)
            {
                AppendKv(sb, "strip_root", Bool(app.StripRoot.Value));
            }

            if (app.Persist.Count > 0)
            {
                var orderedPersist = app.Persist.OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
                AppendKv(sb, "persist", "[" + string.Join(", ", orderedPersist.Select(Quote)) + "]");
            }

            foreach (var shim in app.Shims.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine("[[portable.shims]]");
                AppendKv(sb, "name", Quote(shim.Name));
                AppendKv(sb, "target", Quote(shim.TargetRelativePath));
                if (!string.IsNullOrWhiteSpace(shim.DefaultArgs))
                {
                    AppendKv(sb, "args", Quote(shim.DefaultArgs));
                }

                if (shim.Subsystem != ShimSubsystem.Cli)
                {
                    AppendKv(sb, "subsystem", Quote(shim.Subsystem.ToDbValue()));
                }
            }

            foreach (var shortcut in app.Shortcuts.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine("[[portable.shortcuts]]");
                AppendKv(sb, "name", Quote(shortcut.Name));
                AppendKv(sb, "target", Quote(shortcut.TargetRelativePath));
                if (!string.IsNullOrWhiteSpace(shortcut.Arguments))
                {
                    AppendKv(sb, "args", Quote(shortcut.Arguments));
                }

                if (!string.IsNullOrWhiteSpace(shortcut.IconRelativePath))
                {
                    AppendKv(sb, "icon", Quote(shortcut.IconRelativePath));
                }
            }
        }

        foreach (var dsc in manifest.Dsc.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("[[dsc]]");
            AppendKv(sb, "name", Quote(dsc.Name));
            AppendKv(sb, "configuration_file", Quote(dsc.ConfigurationFile));
            AppendKv(sb, "accept_agreements", Bool(dsc.AcceptAgreements));
        }

        return sb.ToString();
    }

    private static void AppendKv(StringBuilder sb, string key, string value)
    {
        sb.Append(key);
        sb.Append(" = ");
        sb.AppendLine(value);
    }

    /// <summary>
    /// Atomically writes the manifest. When the file already exists, its [settings] and [[dsc]] are kept unless
    /// <paramref name="manifest"/> brings its own, and the old file is saved as a backup next to it first.
    /// Comments, unknown keys and package details of the old file survive only in that backup.
    /// </summary>
    /// <exception cref="FormatException">The existing file is not a readable manifest; it is left untouched.</exception>
    public static async Task WriteFileAsync(
        string filePath,
        HangarManifest manifest,
        CancellationToken cancellationToken = default)
    {
        string targetPath = ResolveSymbolicLink(Path.GetFullPath(filePath));
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string serialized;
        if (File.Exists(targetPath))
        {
            string existingContent = await File.ReadAllTextAsync(targetPath, Encoding.UTF8, cancellationToken);
            serialized = Serialize(CarryOverSettingsAndDsc(manifest, existingContent, targetPath));
            if (string.Equals(existingContent.ReplaceLineEndings(), serialized, StringComparison.Ordinal))
            {
                return;
            }

            BackUp(targetPath);
        }
        else
        {
            serialized = Serialize(manifest);
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, serialized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
    }

    private static string ResolveSymbolicLink(string path)
    {
        var file = new FileInfo(path);
        return file.LinkTarget is null ? path : file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
    }

    private static HangarManifest CarryOverSettingsAndDsc(HangarManifest manifest, string existingContent, string existingPath)
    {
        HangarManifest existing;
        try
        {
            existing = Parse(existingContent);
        }
        catch (Exception ex) when (ex is TomlException or FormatException)
        {
            throw new FormatException($"'{existingPath}' was not overwritten because it is not a readable hangar.toml: {ex.Message}", ex);
        }

        return manifest with
        {
            Settings = manifest.Settings == new HangarManifestSettings() ? existing.Settings : manifest.Settings,
            Dsc = manifest.Dsc.Count == 0 ? existing.Dsc : manifest.Dsc
        };
    }

    private static void BackUp(string path)
    {
        // The first backup may be the only copy of a hand-written manifest, so later ones get their own name.
        string backupPath = $"{path}.bak";
        if (File.Exists(backupPath))
        {
            backupPath = $"{path}.{DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}.bak";
        }

        File.Copy(path, backupPath, overwrite: false);
    }

    private static HangarManifestSettings ParseSettings(TomlTable? table, List<string> unknownKeys)
    {
        if (table is null)
        {
            return new HangarManifestSettings();
        }

        CollectUnknownKeys(
            table, "settings", unknownKeys,
            "max_concurrency", "run_defender_scan", "require_checksum_verification", "prune_unmanaged_packages", "proxy_url", "mirror_prefix");
        return new HangarManifestSettings
        {
            MaxConcurrency = Math.Clamp(GetOptionalInt(table, "max_concurrency") ?? 4, 1, 16),
            RunDefenderScan = GetOptionalBool(table, "run_defender_scan") ?? false,
            RequireChecksumVerification = GetOptionalBool(table, "require_checksum_verification") ?? false,
            PruneUnmanagedPackages = GetOptionalBool(table, "prune_unmanaged_packages") ?? false,
            ProxyUrl = GetOptionalString(table, "proxy_url"),
            MirrorPrefix = GetOptionalString(table, "mirror_prefix")
        };
    }

    private static List<WinGetManifestPackage> ParseWinGet(List<TomlTable> tables, List<string> unknownKeys)
    {
        var list = new List<WinGetManifestPackage>(tables.Count);
        foreach (var table in tables)
        {
            CollectUnknownKeys(table, "winget", unknownKeys, "id", "source", "version", "scope", "custom_args", "args", "override_args");
            string id = GetRequiredString(table, "id", "winget");
            list.Add(new WinGetManifestPackage
            {
                Id = id,
                Source = GetOptionalString(table, "source") ?? "winget",
                Version = GetOptionalString(table, "version"),
                Scope = EnumDatabaseConversions.ParseInstallScope(GetOptionalChoice(table, "scope", "user", "machine", "system")),
                CustomArgs = GetOptionalString(table, "custom_args") ?? GetOptionalString(table, "args"),
                OverrideArgs = GetOptionalString(table, "override_args")
            });
        }

        return list;
    }

    private static List<ScoopManifestPackage> ParseScoop(List<TomlTable> tables, List<string> unknownKeys)
    {
        var list = new List<ScoopManifestPackage>(tables.Count);
        foreach (var table in tables)
        {
            CollectUnknownKeys(table, "scoop", unknownKeys, "bucket", "name", "version");
            string name = GetRequiredString(table, "name", "scoop");
            list.Add(new ScoopManifestPackage
            {
                Bucket = GetOptionalString(table, "bucket") ?? "main",
                Name = name,
                Version = GetOptionalString(table, "version")
            });
        }

        return list;
    }

    private static List<PortableManifestPackage> ParsePortable(List<TomlTable> tables, List<string> unknownKeys)
    {
        var list = new List<PortableManifestPackage>(tables.Count);
        foreach (var table in tables)
        {
            CollectUnknownKeys(
                table, "portable", unknownKeys,
                "id", "repo", "source", "version", "asset_match", "asset_match_mode", "strip_root", "persist", "shims", "shortcuts");
            string id = GetRequiredString(table, "id", "portable");
            string repo = GetRequiredString(table, "repo", "portable");
            string? assetMatch = GetOptionalString(table, "asset_match");
            string? modeText = GetOptionalChoice(table, "asset_match_mode", "heuristic", "regex", "glob");
            AssetMatchMode matchMode = modeText is not null
                ? EnumDatabaseConversions.ParseAssetMatchMode(modeText)
                : (!string.IsNullOrWhiteSpace(assetMatch) ? AssetMatchMode.Regex : AssetMatchMode.Heuristic);

            var shims = new List<ShimDefinition>();
            foreach (var s in GetTableArray(table, "shims"))
            {
                CollectUnknownKeys(s, "portable.shims", unknownKeys, "name", "target", "args", "subsystem");
                shims.Add(new ShimDefinition(
                    Name: GetRequiredString(s, "name", "portable.shims"),
                    TargetRelativePath: GetRequiredString(s, "target", "portable.shims"),
                    DefaultArgs: GetOptionalString(s, "args"),
                    Subsystem: EnumDatabaseConversions.ParseShimSubsystem(GetOptionalChoice(s, "subsystem", "cli", "gui"))));
            }

            var shortcuts = new List<ShortcutDefinition>();
            foreach (var sc in GetTableArray(table, "shortcuts"))
            {
                CollectUnknownKeys(sc, "portable.shortcuts", unknownKeys, "name", "target", "args", "icon");
                shortcuts.Add(new ShortcutDefinition(
                    Name: GetRequiredString(sc, "name", "portable.shortcuts"),
                    TargetRelativePath: GetRequiredString(sc, "target", "portable.shortcuts"),
                    Arguments: GetOptionalString(sc, "args"),
                    IconRelativePath: GetOptionalString(sc, "icon")));
            }

            var persist = GetOptionalStringArray(table, "persist");

            list.Add(new PortableManifestPackage
            {
                Id = id,
                Repo = repo,
                Source = GetOptionalString(table, "source") ?? InferPortableSource(repo),
                Version = GetOptionalString(table, "version"),
                AssetMatch = assetMatch,
                AssetMatchMode = matchMode,
                StripRoot = GetOptionalBool(table, "strip_root"),
                Shims = shims,
                Persist = persist,
                Shortcuts = shortcuts
            });
        }

        return list;
    }

    private static List<DscConfigurationEntry> ParseDsc(List<TomlTable> tables, List<string> unknownKeys)
    {
        var list = new List<DscConfigurationEntry>(tables.Count);
        foreach (var table in tables)
        {
            CollectUnknownKeys(table, "dsc", unknownKeys, "name", "configuration_file", "accept_agreements");
            list.Add(new DscConfigurationEntry
            {
                Name = GetRequiredString(table, "name", "dsc"),
                ConfigurationFile = GetRequiredString(table, "configuration_file", "dsc"),
                AcceptAgreements = GetOptionalBool(table, "accept_agreements") ?? true
            });
        }

        return list;
    }

    private static string InferPortableSource(string repo)
    {
        if (repo.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
        {
            return "gitlab";
        }

        if (repo.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            repo.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (repo.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
            {
                return "github";
            }

            return "direct";
        }

        return "github";
    }

    private static void CollectUnknownKeys(TomlTable table, string? section, List<string> unknownKeys, params ReadOnlySpan<string> known)
    {
        foreach (string key in table.Keys)
        {
            if (!known.Contains(key))
            {
                unknownKeys.Add(section is null ? key : $"{section}.{key}");
            }
        }
    }

    private static FormatException WrongType(string key, string expected, object value)
    {
        string found = value switch
        {
            TomlTable => "a table",
            TomlTableArray or TomlArray => "an array",
            _ => $"'{Convert.ToString(value, CultureInfo.InvariantCulture)}'"
        };
        return new FormatException($"Key '{key}' in hangar.toml must be {expected}, but is {found}.");
    }

    private static TomlTable? GetOptionalTable(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }

        return val as TomlTable ?? throw WrongType(key, $"a [{key}] table", val);
    }

    /// <summary>Reads both the [[key]] form and the equivalent inline form key = [{ ... }].</summary>
    private static List<TomlTable> GetTableArray(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return [];
        }

        return val switch
        {
            TomlTableArray tables => [.. tables],
            TomlArray array when array.All(item => item is TomlTable) => array.Cast<TomlTable>().ToList(),
            _ => throw WrongType(key, "an array of tables ([[...]])", val)
        };
    }

    private static string GetRequiredString(TomlTable table, string key, string section)
    {
        string? value = GetOptionalString(table, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException($"Missing required key '{key}' in [[{section}]] entry.");
        }

        return value;
    }

    private static string? GetOptionalString(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }

        return val as string ?? throw WrongType(key, "a quoted string", val);
    }

    private static string? GetOptionalChoice(TomlTable table, string key, params ReadOnlySpan<string> allowed)
    {
        string? value = GetOptionalString(table, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!allowed.Contains(value.Trim().ToLowerInvariant()))
        {
            throw new FormatException($"Key '{key}' in hangar.toml has unknown value '{value}'. Expected one of: {string.Join(", ", allowed)}.");
        }

        return value;
    }

    private static int? GetOptionalInt(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }

        return val is long and >= int.MinValue and <= int.MaxValue
            ? (int)(long)val
            : throw WrongType(key, "an integer in range", val);
    }

    private static bool? GetOptionalBool(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }

        return val is bool flag ? flag : throw WrongType(key, "true or false", val);
    }

    private static List<string> GetOptionalStringArray(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out object? val) || val is null)
        {
            return [];
        }

        if (val is not TomlArray array || array.Any(item => item is not string))
        {
            throw WrongType(key, "an array of quoted strings", val);
        }

        return array.Cast<string>().Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
