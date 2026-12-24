using System.Globalization;
using Hangar.Core.Domain;
using Microsoft.Data.Sqlite;

namespace Hangar.Core.Persistence;

/// <summary>
/// Transactional SQLite repository covering all Hangar persistence tables.
/// </summary>
public sealed class HangarRepository(HangarDatabase database)
{
    public async Task UpsertInstalledPackageAsync(
        InstalledPackageRecord record,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO installed_packages (
                id, provider, package_id, display_name, source, current_version, pinned_version,
                architecture, install_scope, install_dir, repo_url, asset_match_rule,
                asset_match_mode, strip_root, custom_args, status, installed_at_utc, updated_at_utc
            ) VALUES (
                $id, $provider, $package_id, $display_name, $source, $current_version, $pinned_version,
                $architecture, $install_scope, $install_dir, $repo_url, $asset_match_rule,
                $asset_match_mode, $strip_root, $custom_args, $status, $installed_at_utc, $updated_at_utc
            )
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                source = excluded.source,
                current_version = excluded.current_version,
                pinned_version = excluded.pinned_version,
                architecture = excluded.architecture,
                install_scope = excluded.install_scope,
                install_dir = excluded.install_dir,
                repo_url = excluded.repo_url,
                asset_match_rule = excluded.asset_match_rule,
                asset_match_mode = excluded.asset_match_mode,
                strip_root = excluded.strip_root,
                custom_args = excluded.custom_args,
                status = excluded.status,
                updated_at_utc = excluded.updated_at_utc;
            """;

        cmd.Parameters.AddWithValue("$id", record.Id);
        cmd.Parameters.AddWithValue("$provider", record.Provider.ToDbValue());
        cmd.Parameters.AddWithValue("$package_id", record.PackageId);
        cmd.Parameters.AddWithValue("$display_name", record.DisplayName);
        cmd.Parameters.AddWithValue("$source", record.Source);
        cmd.Parameters.AddWithValue("$current_version", record.CurrentVersion);
        cmd.Parameters.AddWithValue("$pinned_version", (object?)record.PinnedVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$architecture", record.Architecture.ToDbValue());
        cmd.Parameters.AddWithValue("$install_scope", record.InstallScope.ToDbValue());
        cmd.Parameters.AddWithValue("$install_dir", (object?)record.InstallDir ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$repo_url", (object?)record.RepoUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$asset_match_rule", (object?)record.AssetMatchRule ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$asset_match_mode", record.AssetMatchMode.ToDbValue());
        cmd.Parameters.AddWithValue("$strip_root", record.StripRoot ? 1 : 0);
        cmd.Parameters.AddWithValue("$custom_args", (object?)record.CustomArgs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", record.Status.ToDbValue());
        cmd.Parameters.AddWithValue("$installed_at_utc", record.InstalledAtUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated_at_utc", record.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<InstalledPackageRecord?> GetInstalledPackageAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM installed_packages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadInstalledPackage(reader) : null;
    }

    public async Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledPackagesAsync(
        PackageProviderKind? provider = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        if (provider is { } kind)
        {
            cmd.CommandText = "SELECT * FROM installed_packages WHERE provider = $provider ORDER BY package_id COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$provider", kind.ToDbValue());
        }
        else
        {
            cmd.CommandText = "SELECT * FROM installed_packages ORDER BY provider, package_id COLLATE NOCASE;";
        }

        var list = new List<InstalledPackageRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadInstalledPackage(reader));
        }

        return list;
    }

    public async Task DeleteInstalledPackageAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM installed_packages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task RecordVersionAsync(
        PackageVersionRecord version,
        bool markAsActive,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        if (markAsActive)
        {
            await using var clearCmd = conn.CreateCommand();
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "UPDATE version_history SET is_active = 0 WHERE installed_package_id = $pkg;";
            clearCmd.Parameters.AddWithValue("$pkg", version.InstalledPackageId);
            await clearCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO version_history (
                installed_package_id, version, install_path, asset_name, download_url, sha256,
                authenticode_status, authenticode_publisher, defender_scan_status,
                motw_cleared, is_active, retained, installed_at_utc
            ) VALUES (
                $pkg, $version, $install_path, $asset_name, $download_url, $sha256,
                $auth_status, $auth_pub, $def_status,
                $motw_cleared, $is_active, $retained, $installed_at_utc
            )
            ON CONFLICT(installed_package_id, version) DO UPDATE SET
                install_path = excluded.install_path,
                asset_name = excluded.asset_name,
                download_url = excluded.download_url,
                sha256 = excluded.sha256,
                authenticode_status = excluded.authenticode_status,
                authenticode_publisher = excluded.authenticode_publisher,
                defender_scan_status = excluded.defender_scan_status,
                motw_cleared = excluded.motw_cleared,
                is_active = excluded.is_active,
                retained = excluded.retained;
            """;

        cmd.Parameters.AddWithValue("$pkg", version.InstalledPackageId);
        cmd.Parameters.AddWithValue("$version", version.Version);
        cmd.Parameters.AddWithValue("$install_path", version.InstallPath);
        cmd.Parameters.AddWithValue("$asset_name", (object?)version.AssetName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$download_url", (object?)version.DownloadUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sha256", (object?)version.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$auth_status", version.AuthenticodeStatus.ToDbValue());
        cmd.Parameters.AddWithValue("$auth_pub", (object?)version.AuthenticodePublisher ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$def_status", version.DefenderScanStatus.ToDbValue());
        cmd.Parameters.AddWithValue("$motw_cleared", version.MotwCleared ? 1 : 0);
        cmd.Parameters.AddWithValue("$is_active", (markAsActive || version.IsActive) ? 1 : 0);
        cmd.Parameters.AddWithValue("$retained", version.Retained ? 1 : 0);
        cmd.Parameters.AddWithValue("$installed_at_utc", version.InstalledAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PackageVersionRecord>> GetVersionHistoryAsync(
        string installedPackageId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM version_history WHERE installed_package_id = $pkg ORDER BY installed_at_utc DESC;";
        cmd.Parameters.AddWithValue("$pkg", installedPackageId);

        var list = new List<PackageVersionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new PackageVersionRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                InstalledPackageId = reader.GetString(reader.GetOrdinal("installed_package_id")),
                Version = reader.GetString(reader.GetOrdinal("version")),
                InstallPath = reader.GetString(reader.GetOrdinal("install_path")),
                AssetName = GetNullableString(reader, "asset_name"),
                DownloadUrl = GetNullableString(reader, "download_url"),
                Sha256 = GetNullableString(reader, "sha256"),
                AuthenticodeStatus = EnumDatabaseConversions.ParseAuthenticodeStatus(GetNullableString(reader, "authenticode_status")),
                AuthenticodePublisher = GetNullableString(reader, "authenticode_publisher"),
                DefenderScanStatus = EnumDatabaseConversions.ParseDefenderScanStatus(GetNullableString(reader, "defender_scan_status")),
                MotwCleared = reader.GetInt32(reader.GetOrdinal("motw_cleared")) == 1,
                IsActive = reader.GetInt32(reader.GetOrdinal("is_active")) == 1,
                Retained = reader.GetInt32(reader.GetOrdinal("retained")) == 1,
                InstalledAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("installed_at_utc")), CultureInfo.InvariantCulture)
            });
        }

        return list;
    }

    public async Task SetActiveVersionAsync(
        string installedPackageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        await using (var clearCmd = conn.CreateCommand())
        {
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "UPDATE version_history SET is_active = 0 WHERE installed_package_id = $pkg;";
            clearCmd.Parameters.AddWithValue("$pkg", installedPackageId);
            await clearCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var setCmd = conn.CreateCommand())
        {
            setCmd.Transaction = tx;
            setCmd.CommandText =
                "UPDATE version_history SET is_active = 1 WHERE installed_package_id = $pkg AND version = $version;";
            setCmd.Parameters.AddWithValue("$pkg", installedPackageId);
            setCmd.Parameters.AddWithValue("$version", version);
            await setCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var pkgCmd = conn.CreateCommand())
        {
            pkgCmd.Transaction = tx;
            pkgCmd.CommandText =
                "UPDATE installed_packages SET current_version = $version, status = 'installed', updated_at_utc = $ts WHERE id = $pkg;";
            pkgCmd.Parameters.AddWithValue("$pkg", installedPackageId);
            pkgCmd.Parameters.AddWithValue("$version", version);
            pkgCmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await pkgCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public async Task ReplacePersistMappingsAsync(
        string installedPackageId,
        IReadOnlyList<PersistMappingRecord> mappings,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM persist_mappings WHERE installed_package_id = $pkg;";
            del.Parameters.AddWithValue("$pkg", installedPackageId);
            await del.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var mapping in mappings)
        {
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText =
                """
                INSERT INTO persist_mappings (installed_package_id, relative_path, persist_target, link_kind, created_at_utc)
                VALUES ($pkg, $rel, $target, $kind, $ts);
                """;
            ins.Parameters.AddWithValue("$pkg", installedPackageId);
            ins.Parameters.AddWithValue("$rel", mapping.RelativePath);
            ins.Parameters.AddWithValue("$target", mapping.PersistTarget);
            ins.Parameters.AddWithValue("$kind", mapping.LinkKind.ToDbValue());
            ins.Parameters.AddWithValue("$ts", mapping.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await ins.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PersistMappingRecord>> GetPersistMappingsAsync(
        string installedPackageId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM persist_mappings WHERE installed_package_id = $pkg ORDER BY relative_path;";
        cmd.Parameters.AddWithValue("$pkg", installedPackageId);

        var list = new List<PersistMappingRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new PersistMappingRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                InstalledPackageId = reader.GetString(reader.GetOrdinal("installed_package_id")),
                RelativePath = reader.GetString(reader.GetOrdinal("relative_path")),
                PersistTarget = reader.GetString(reader.GetOrdinal("persist_target")),
                LinkKind = EnumDatabaseConversions.ParsePersistLinkKind(reader.GetString(reader.GetOrdinal("link_kind"))),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at_utc")), CultureInfo.InvariantCulture)
            });
        }

        return list;
    }

    public async Task UpsertShimAsync(ShimRegistrationRecord shim, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO shim_registry (
                shim_name, installed_package_id, target_relative_path, default_args,
                subsystem, shim_exe_path, shim_manifest_path, created_at_utc
            ) VALUES (
                $name, $pkg, $target, $args, $sub, $exe, $manifest, $ts
            )
            ON CONFLICT(shim_name) DO UPDATE SET
                installed_package_id = excluded.installed_package_id,
                target_relative_path = excluded.target_relative_path,
                default_args = excluded.default_args,
                subsystem = excluded.subsystem,
                shim_exe_path = excluded.shim_exe_path,
                shim_manifest_path = excluded.shim_manifest_path;
            """;
        cmd.Parameters.AddWithValue("$name", HangarPaths.NormalizeShimName(shim.ShimName));
        cmd.Parameters.AddWithValue("$pkg", shim.InstalledPackageId);
        cmd.Parameters.AddWithValue("$target", shim.TargetRelativePath);
        cmd.Parameters.AddWithValue("$args", (object?)shim.DefaultArgs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sub", shim.Subsystem.ToDbValue());
        cmd.Parameters.AddWithValue("$exe", shim.ShimExePath);
        cmd.Parameters.AddWithValue("$manifest", shim.ShimManifestPath);
        cmd.Parameters.AddWithValue("$ts", shim.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ShimRegistrationRecord>> GetShimsAsync(
        string? installedPackageId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        if (installedPackageId is not null)
        {
            cmd.CommandText = "SELECT * FROM shim_registry WHERE installed_package_id = $pkg ORDER BY shim_name;";
            cmd.Parameters.AddWithValue("$pkg", installedPackageId);
        }
        else
        {
            cmd.CommandText = "SELECT * FROM shim_registry ORDER BY shim_name;";
        }

        var list = new List<ShimRegistrationRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ShimRegistrationRecord
            {
                ShimName = reader.GetString(reader.GetOrdinal("shim_name")),
                InstalledPackageId = reader.GetString(reader.GetOrdinal("installed_package_id")),
                TargetRelativePath = reader.GetString(reader.GetOrdinal("target_relative_path")),
                DefaultArgs = GetNullableString(reader, "default_args"),
                Subsystem = EnumDatabaseConversions.ParseShimSubsystem(GetNullableString(reader, "subsystem")),
                ShimExePath = reader.GetString(reader.GetOrdinal("shim_exe_path")),
                ShimManifestPath = reader.GetString(reader.GetOrdinal("shim_manifest_path")),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at_utc")), CultureInfo.InvariantCulture)
            });
        }

        return list;
    }

    public async Task DeleteShimAsync(string shimName, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM shim_registry WHERE shim_name = $name;";
        cmd.Parameters.AddWithValue("$name", HangarPaths.NormalizeShimName(shimName));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task DeleteShortcutAsync(string shortcutPath, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM shortcut_registry WHERE shortcut_path = $path;";
        cmd.Parameters.AddWithValue("$path", shortcutPath);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertShortcutAsync(ShortcutRegistrationRecord shortcut, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO shortcut_registry (
                installed_package_id, shortcut_name, shortcut_path, target_relative_path,
                arguments, icon_relative_path, created_at_utc
            ) VALUES ($pkg, $name, $path, $target, $args, $icon, $ts)
            ON CONFLICT(shortcut_path) DO UPDATE SET
                installed_package_id = excluded.installed_package_id,
                shortcut_name = excluded.shortcut_name,
                target_relative_path = excluded.target_relative_path,
                arguments = excluded.arguments,
                icon_relative_path = excluded.icon_relative_path;
            """;
        cmd.Parameters.AddWithValue("$pkg", shortcut.InstalledPackageId);
        cmd.Parameters.AddWithValue("$name", shortcut.ShortcutName);
        cmd.Parameters.AddWithValue("$path", shortcut.ShortcutPath);
        cmd.Parameters.AddWithValue("$target", shortcut.TargetRelativePath);
        cmd.Parameters.AddWithValue("$args", (object?)shortcut.Arguments ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$icon", (object?)shortcut.IconRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", shortcut.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ShortcutRegistrationRecord>> GetShortcutsAsync(
        string installedPackageId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM shortcut_registry WHERE installed_package_id = $pkg ORDER BY shortcut_name;";
        cmd.Parameters.AddWithValue("$pkg", installedPackageId);

        var list = new List<ShortcutRegistrationRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ShortcutRegistrationRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                InstalledPackageId = reader.GetString(reader.GetOrdinal("installed_package_id")),
                ShortcutName = reader.GetString(reader.GetOrdinal("shortcut_name")),
                ShortcutPath = reader.GetString(reader.GetOrdinal("shortcut_path")),
                TargetRelativePath = reader.GetString(reader.GetOrdinal("target_relative_path")),
                Arguments = GetNullableString(reader, "arguments"),
                IconRelativePath = GetNullableString(reader, "icon_relative_path"),
                CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at_utc")), CultureInfo.InvariantCulture)
            });
        }

        return list;
    }

    public async Task<ETagCacheEntry?> GetETagCacheAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM etag_cache WHERE cache_key = $key;";
        cmd.Parameters.AddWithValue("$key", cacheKey);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? lastMod = GetNullableString(reader, "last_modified_utc");
        return new ETagCacheEntry
        {
            CacheKey = reader.GetString(reader.GetOrdinal("cache_key")),
            ETag = reader.GetString(reader.GetOrdinal("etag")),
            ResponseJson = reader.GetString(reader.GetOrdinal("response_json")),
            LastCheckedUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("last_checked_utc")), CultureInfo.InvariantCulture),
            LastModifiedUtc = lastMod is not null ? DateTimeOffset.Parse(lastMod, CultureInfo.InvariantCulture) : null
        };
    }

    public async Task UpsertETagCacheAsync(ETagCacheEntry entry, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO etag_cache (cache_key, etag, response_json, last_checked_utc, last_modified_utc)
            VALUES ($key, $etag, $json, $checked, $lastmod)
            ON CONFLICT(cache_key) DO UPDATE SET
                etag = excluded.etag,
                response_json = excluded.response_json,
                last_checked_utc = excluded.last_checked_utc,
                last_modified_utc = excluded.last_modified_utc;
            """;
        cmd.Parameters.AddWithValue("$key", entry.CacheKey);
        cmd.Parameters.AddWithValue("$etag", entry.ETag);
        cmd.Parameters.AddWithValue("$json", entry.ResponseJson);
        cmd.Parameters.AddWithValue("$checked", entry.LastCheckedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$lastmod", (object?)entry.LastModifiedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task TouchETagCacheAsync(string cacheKey, DateTimeOffset checkedUtc, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE etag_cache SET last_checked_utc = $checked WHERE cache_key = $key;";
        cmd.Parameters.AddWithValue("$key", cacheKey);
        cmd.Parameters.AddWithValue("$checked", checkedUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetProviderSettingAsync(
        string provider,
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO provider_settings (provider, setting_key, setting_value, updated_at_utc)
            VALUES ($provider, $key, $value, $ts)
            ON CONFLICT(provider, setting_key) DO UPDATE SET
                setting_value = excluded.setting_value,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$provider", provider);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<string?> GetProviderSettingAsync(
        string provider,
        string key,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT setting_value FROM provider_settings WHERE provider = $provider AND setting_key = $key;";
        cmd.Parameters.AddWithValue("$provider", provider);
        cmd.Parameters.AddWithValue("$key", key);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is DBNull or null ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    public async Task<Dictionary<string, string>> GetAllProviderSettingsAsync(
        string provider,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT setting_key, setting_value FROM provider_settings WHERE provider = $provider;";
        cmd.Parameters.AddWithValue("$provider", provider);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        return map;
    }

    public async Task AppendAuditLogAsync(AuditLogRecord entry, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO audit_logs (
                timestamp_utc, operation, provider, package_id, from_version, to_version,
                outcome, details_json, error_message
            ) VALUES ($ts, $op, $prov, $pkg, $from, $to, $outcome, $details, $err);
            """;
        cmd.Parameters.AddWithValue("$ts", entry.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$op", entry.Operation);
        cmd.Parameters.AddWithValue("$prov", (object?)entry.Provider ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pkg", (object?)entry.PackageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$from", (object?)entry.FromVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$to", (object?)entry.ToVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome", entry.Outcome.ToDbValue());
        cmd.Parameters.AddWithValue("$details", (object?)entry.DetailsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$err", (object?)entry.ErrorMessage ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditLogRecord>> GetRecentAuditLogsAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM audit_logs ORDER BY id DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));

        var list = new List<AuditLogRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new AuditLogRecord
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                TimestampUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("timestamp_utc")), CultureInfo.InvariantCulture),
                Operation = reader.GetString(reader.GetOrdinal("operation")),
                Provider = GetNullableString(reader, "provider"),
                PackageId = GetNullableString(reader, "package_id"),
                FromVersion = GetNullableString(reader, "from_version"),
                ToVersion = GetNullableString(reader, "to_version"),
                Outcome = EnumDatabaseConversions.ParseAuditOutcome(reader.GetString(reader.GetOrdinal("outcome"))),
                DetailsJson = GetNullableString(reader, "details_json"),
                ErrorMessage = GetNullableString(reader, "error_message")
            });
        }

        return list;
    }

    private static InstalledPackageRecord ReadInstalledPackage(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(reader.GetOrdinal("id")),
        Provider = EnumDatabaseConversions.ParseProviderKind(reader.GetString(reader.GetOrdinal("provider"))),
        PackageId = reader.GetString(reader.GetOrdinal("package_id")),
        DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
        Source = reader.GetString(reader.GetOrdinal("source")),
        CurrentVersion = reader.GetString(reader.GetOrdinal("current_version")),
        PinnedVersion = GetNullableString(reader, "pinned_version"),
        Architecture = EnumDatabaseConversions.ParseArchitecture(GetNullableString(reader, "architecture")),
        InstallScope = EnumDatabaseConversions.ParseInstallScope(GetNullableString(reader, "install_scope")),
        InstallDir = GetNullableString(reader, "install_dir"),
        RepoUrl = GetNullableString(reader, "repo_url"),
        AssetMatchRule = GetNullableString(reader, "asset_match_rule"),
        AssetMatchMode = EnumDatabaseConversions.ParseAssetMatchMode(GetNullableString(reader, "asset_match_mode")),
        StripRoot = reader.GetInt32(reader.GetOrdinal("strip_root")) == 1,
        CustomArgs = GetNullableString(reader, "custom_args"),
        Status = EnumDatabaseConversions.ParseInstallStatus(GetNullableString(reader, "status")),
        InstalledAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("installed_at_utc")), CultureInfo.InvariantCulture),
        UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("updated_at_utc")), CultureInfo.InvariantCulture)
    };

    private static string? GetNullableString(SqliteDataReader reader, string columnName)
    {
        int ordinal = reader.GetOrdinal(columnName);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
