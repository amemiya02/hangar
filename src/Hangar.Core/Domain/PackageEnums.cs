using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Hangar.Core.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<PackageProviderKind>))]
public enum PackageProviderKind
{
    WinGet,
    Scoop,
    Portable
}

[JsonConverter(typeof(JsonStringEnumConverter<PackageArchitecture>))]
public enum PackageArchitecture
{
    X64,
    Arm64,
    X86,
    Neutral
}

[JsonConverter(typeof(JsonStringEnumConverter<PackageInstallScope>))]
public enum PackageInstallScope
{
    User,
    Machine
}

[JsonConverter(typeof(JsonStringEnumConverter<AssetMatchMode>))]
public enum AssetMatchMode
{
    Heuristic,
    Regex,
    Glob
}

[JsonConverter(typeof(JsonStringEnumConverter<ShimSubsystem>))]
public enum ShimSubsystem
{
    Cli,
    Gui
}

[JsonConverter(typeof(JsonStringEnumConverter<PersistLinkKind>))]
public enum PersistLinkKind
{
    Junction,
    HardLink
}

[JsonConverter(typeof(JsonStringEnumConverter<PackageInstallStatus>))]
public enum PackageInstallStatus
{
    Installed,
    PendingSwap,
    Broken
}

[JsonConverter(typeof(JsonStringEnumConverter<AuthenticodeStatus>))]
public enum AuthenticodeStatus
{
    NotApplicable,
    Trusted,
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Standard Authenticode verification status terminology.")]
    Unsigned,
    Untrusted,
    Revoked
}

[JsonConverter(typeof(JsonStringEnumConverter<DefenderScanStatus>))]
public enum DefenderScanStatus
{
    Skipped,
    Clean,
    ThreatDetected,
    Unavailable
}

[JsonConverter(typeof(JsonStringEnumConverter<AuditOutcome>))]
public enum AuditOutcome
{
    Success,
    Failed,
    Aborted,
    Deferred
}

public static class EnumDatabaseConversions
{
    public static string ToDbValue(this PackageProviderKind kind) => kind switch
    {
        PackageProviderKind.WinGet => "winget",
        PackageProviderKind.Scoop => "scoop",
        PackageProviderKind.Portable => "portable",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static PackageProviderKind ParseProviderKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "winget" => PackageProviderKind.WinGet,
        "scoop" => PackageProviderKind.Scoop,
        "portable" or "github" or "gitlab" => PackageProviderKind.Portable,
        _ => throw new FormatException($"Unknown provider kind: '{value}'.")
    };

    public static string ToDbValue(this PackageArchitecture arch) => arch switch
    {
        PackageArchitecture.X64 => "x64",
        PackageArchitecture.Arm64 => "arm64",
        PackageArchitecture.X86 => "x86",
        PackageArchitecture.Neutral => "neutral",
        _ => throw new ArgumentOutOfRangeException(nameof(arch), arch, null)
    };

    public static PackageArchitecture ParseArchitecture(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" => PackageArchitecture.X64,
        "arm64" or "aarch64" => PackageArchitecture.Arm64,
        "x86" or "i386" or "i686" or "win32" => PackageArchitecture.X86,
        "neutral" or "any" => PackageArchitecture.Neutral,
        _ => GetHostArchitecture()
    };

    public static PackageArchitecture GetHostArchitecture() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => PackageArchitecture.Arm64,
        Architecture.X86 => PackageArchitecture.X86,
        _ => PackageArchitecture.X64
    };

    public static string ToDbValue(this PackageInstallScope scope) => scope switch
    {
        PackageInstallScope.User => "user",
        PackageInstallScope.Machine => "machine",
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null)
    };

    public static PackageInstallScope ParseInstallScope(string? value) => (value ?? "user").Trim().ToLowerInvariant() switch
    {
        "machine" or "system" => PackageInstallScope.Machine,
        _ => PackageInstallScope.User
    };

    public static string ToDbValue(this AssetMatchMode mode) => mode switch
    {
        AssetMatchMode.Heuristic => "heuristic",
        AssetMatchMode.Regex => "regex",
        AssetMatchMode.Glob => "glob",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
    };

    public static AssetMatchMode ParseAssetMatchMode(string? value) => (value ?? "heuristic").Trim().ToLowerInvariant() switch
    {
        "regex" => AssetMatchMode.Regex,
        "glob" => AssetMatchMode.Glob,
        _ => AssetMatchMode.Heuristic
    };

    public static string ToDbValue(this ShimSubsystem subsystem) => subsystem switch
    {
        ShimSubsystem.Cli => "cli",
        ShimSubsystem.Gui => "gui",
        _ => throw new ArgumentOutOfRangeException(nameof(subsystem), subsystem, null)
    };

    public static ShimSubsystem ParseShimSubsystem(string? value) => (value ?? "cli").Trim().ToLowerInvariant() switch
    {
        "gui" => ShimSubsystem.Gui,
        _ => ShimSubsystem.Cli
    };

    public static string ToDbValue(this PersistLinkKind kind) => kind switch
    {
        PersistLinkKind.Junction => "junction",
        PersistLinkKind.HardLink => "hardlink",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static PersistLinkKind ParsePersistLinkKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "junction" => PersistLinkKind.Junction,
        "hardlink" => PersistLinkKind.HardLink,
        _ => throw new FormatException($"Unknown persist link kind: '{value}'.")
    };

    public static string ToDbValue(this PackageInstallStatus status) => status switch
    {
        PackageInstallStatus.Installed => "installed",
        PackageInstallStatus.PendingSwap => "pending_swap",
        PackageInstallStatus.Broken => "broken",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static PackageInstallStatus ParseInstallStatus(string? value) => (value ?? "installed").Trim().ToLowerInvariant() switch
    {
        "pending_swap" => PackageInstallStatus.PendingSwap,
        "broken" => PackageInstallStatus.Broken,
        _ => PackageInstallStatus.Installed
    };

    public static string ToDbValue(this AuthenticodeStatus status) => status switch
    {
        AuthenticodeStatus.Trusted => "trusted",
        AuthenticodeStatus.Unsigned => "unsigned",
        AuthenticodeStatus.Untrusted => "untrusted",
        AuthenticodeStatus.Revoked => "revoked",
        AuthenticodeStatus.NotApplicable => "not_applicable",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static AuthenticodeStatus ParseAuthenticodeStatus(string? value) => (value ?? "not_applicable").Trim().ToLowerInvariant() switch
    {
        "trusted" => AuthenticodeStatus.Trusted,
        "unsigned" => AuthenticodeStatus.Unsigned,
        "untrusted" => AuthenticodeStatus.Untrusted,
        "revoked" => AuthenticodeStatus.Revoked,
        _ => AuthenticodeStatus.NotApplicable
    };

    public static string ToDbValue(this DefenderScanStatus status) => status switch
    {
        DefenderScanStatus.Clean => "clean",
        DefenderScanStatus.Skipped => "skipped",
        DefenderScanStatus.ThreatDetected => "threat_detected",
        DefenderScanStatus.Unavailable => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static DefenderScanStatus ParseDefenderScanStatus(string? value) => (value ?? "skipped").Trim().ToLowerInvariant() switch
    {
        "clean" => DefenderScanStatus.Clean,
        "threat_detected" => DefenderScanStatus.ThreatDetected,
        "unavailable" => DefenderScanStatus.Unavailable,
        _ => DefenderScanStatus.Skipped
    };

    public static string ToDbValue(this AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => "success",
        AuditOutcome.Failed => "failed",
        AuditOutcome.Aborted => "aborted",
        AuditOutcome.Deferred => "deferred",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
    };

    public static AuditOutcome ParseAuditOutcome(string value) => value.Trim().ToLowerInvariant() switch
    {
        "success" => AuditOutcome.Success,
        "failed" => AuditOutcome.Failed,
        "aborted" => AuditOutcome.Aborted,
        "deferred" => AuditOutcome.Deferred,
        _ => throw new FormatException($"Unknown audit outcome: '{value}'.")
    };
}
