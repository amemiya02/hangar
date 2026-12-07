-- Hangar Initial SQLite Schema (001_initial.sql)
-- Requires PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS schema_migrations (
    version INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    applied_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS installed_packages (
    id TEXT PRIMARY KEY,
    provider TEXT NOT NULL CHECK (provider IN ('winget', 'scoop', 'portable')),
    package_id TEXT NOT NULL,
    display_name TEXT NOT NULL,
    source TEXT NOT NULL DEFAULT '',
    current_version TEXT NOT NULL,
    pinned_version TEXT,
    architecture TEXT NOT NULL DEFAULT 'x64',
    install_scope TEXT NOT NULL DEFAULT 'user' CHECK (install_scope IN ('user', 'machine')),
    install_dir TEXT,
    repo_url TEXT,
    asset_match_rule TEXT,
    asset_match_mode TEXT NOT NULL DEFAULT 'heuristic' CHECK (asset_match_mode IN ('heuristic', 'regex', 'glob')),
    strip_root INTEGER NOT NULL DEFAULT 1 CHECK (strip_root IN (0, 1)),
    custom_args TEXT,
    status TEXT NOT NULL DEFAULT 'installed' CHECK (status IN ('installed', 'pending_swap', 'broken')),
    installed_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    UNIQUE (provider, package_id, source)
);

CREATE INDEX IF NOT EXISTS idx_installed_packages_provider ON installed_packages (provider);
CREATE INDEX IF NOT EXISTS idx_installed_packages_package_id ON installed_packages (package_id);

CREATE TABLE IF NOT EXISTS version_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    installed_package_id TEXT NOT NULL REFERENCES installed_packages (id) ON DELETE CASCADE,
    version TEXT NOT NULL,
    install_path TEXT NOT NULL,
    asset_name TEXT,
    download_url TEXT,
    sha256 TEXT,
    authenticode_status TEXT NOT NULL DEFAULT 'not_applicable'
        CHECK (authenticode_status IN ('trusted', 'unsigned', 'untrusted', 'revoked', 'not_applicable')),
    authenticode_publisher TEXT,
    defender_scan_status TEXT NOT NULL DEFAULT 'skipped'
        CHECK (defender_scan_status IN ('clean', 'skipped', 'threat_detected', 'unavailable')),
    motw_cleared INTEGER NOT NULL DEFAULT 0 CHECK (motw_cleared IN (0, 1)),
    is_active INTEGER NOT NULL DEFAULT 0 CHECK (is_active IN (0, 1)),
    retained INTEGER NOT NULL DEFAULT 1 CHECK (retained IN (0, 1)),
    installed_at_utc TEXT NOT NULL,
    UNIQUE (installed_package_id, version)
);

CREATE INDEX IF NOT EXISTS idx_version_history_pkg_active
    ON version_history (installed_package_id, is_active);

CREATE TABLE IF NOT EXISTS persist_mappings (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    installed_package_id TEXT NOT NULL REFERENCES installed_packages (id) ON DELETE CASCADE,
    relative_path TEXT NOT NULL,
    persist_target TEXT NOT NULL,
    link_kind TEXT NOT NULL CHECK (link_kind IN ('junction', 'hardlink')),
    created_at_utc TEXT NOT NULL,
    UNIQUE (installed_package_id, relative_path)
);

CREATE INDEX IF NOT EXISTS idx_persist_mappings_pkg
    ON persist_mappings (installed_package_id);

CREATE TABLE IF NOT EXISTS shim_registry (
    shim_name TEXT PRIMARY KEY,
    installed_package_id TEXT NOT NULL REFERENCES installed_packages (id) ON DELETE CASCADE,
    target_relative_path TEXT NOT NULL,
    default_args TEXT,
    subsystem TEXT NOT NULL DEFAULT 'cli' CHECK (subsystem IN ('cli', 'gui')),
    shim_exe_path TEXT NOT NULL,
    shim_manifest_path TEXT NOT NULL,
    created_at_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_shim_registry_pkg
    ON shim_registry (installed_package_id);

CREATE TABLE IF NOT EXISTS shortcut_registry (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    installed_package_id TEXT NOT NULL REFERENCES installed_packages (id) ON DELETE CASCADE,
    shortcut_name TEXT NOT NULL,
    shortcut_path TEXT NOT NULL UNIQUE,
    target_relative_path TEXT NOT NULL,
    arguments TEXT,
    icon_relative_path TEXT,
    created_at_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_shortcut_registry_pkg
    ON shortcut_registry (installed_package_id);

CREATE TABLE IF NOT EXISTS etag_cache (
    cache_key TEXT PRIMARY KEY,
    etag TEXT NOT NULL,
    response_json TEXT NOT NULL,
    last_checked_utc TEXT NOT NULL,
    last_modified_utc TEXT
);

CREATE TABLE IF NOT EXISTS provider_settings (
    provider TEXT NOT NULL,
    setting_key TEXT NOT NULL,
    setting_value TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (provider, setting_key)
);

CREATE TABLE IF NOT EXISTS audit_logs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc TEXT NOT NULL,
    operation TEXT NOT NULL,
    provider TEXT,
    package_id TEXT,
    from_version TEXT,
    to_version TEXT,
    outcome TEXT NOT NULL CHECK (outcome IN ('success', 'failed', 'aborted', 'deferred')),
    details_json TEXT,
    error_message TEXT
);

CREATE INDEX IF NOT EXISTS idx_audit_logs_timestamp ON audit_logs (timestamp_utc DESC);
CREATE INDEX IF NOT EXISTS idx_audit_logs_package ON audit_logs (provider, package_id);
