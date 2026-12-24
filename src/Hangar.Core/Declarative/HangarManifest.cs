using Hangar.Core.Domain;

namespace Hangar.Core.Declarative;

public sealed record HangarManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string? MachineName { get; init; }
    public HangarManifestSettings Settings { get; init; } = new();
    public IReadOnlyList<WinGetManifestPackage> WinGet { get; init; } = [];
    public IReadOnlyList<ScoopManifestPackage> Scoop { get; init; } = [];
    public IReadOnlyList<PortableManifestPackage> Portable { get; init; } = [];
    public IReadOnlyList<DscConfigurationEntry> Dsc { get; init; } = [];

    /// <summary>Directory of the file this manifest was read from; relative [[dsc]] paths resolve against it. Not serialized.</summary>
    public string? BaseDirectory { get; init; }

    /// <summary>Keys found while parsing that this version does not understand and therefore ignored. Not serialized.</summary>
    public IReadOnlyList<string> UnknownKeys { get; init; } = [];

    public bool Declares(PackageProviderKind provider) => provider switch
    {
        PackageProviderKind.WinGet => WinGet.Count > 0,
        PackageProviderKind.Scoop => Scoop.Count > 0,
        _ => Portable.Count > 0
    };
}

public sealed record HangarManifestSettings
{
    public int MaxConcurrency { get; init; } = 4;
    public bool RunDefenderScan { get; init; }
    public bool RequireChecksumVerification { get; init; }
    public string? ProxyUrl { get; init; }
    public string? MirrorPrefix { get; init; }
    public bool PruneUnmanagedPackages { get; init; }
}

public sealed record WinGetManifestPackage
{
    public required string Id { get; init; }
    public string Source { get; init; } = "winget";
    public string? Version { get; init; }
    public PackageInstallScope Scope { get; init; } = PackageInstallScope.User;
    public string? CustomArgs { get; init; }
    public string? OverrideArgs { get; init; }
}

public sealed record ScoopManifestPackage
{
    public string Bucket { get; init; } = "main";
    public required string Name { get; init; }
    public string? Version { get; init; }
}

public sealed record PortableManifestPackage
{
    public required string Id { get; init; }
    public required string Repo { get; init; }
    public string Source { get; init; } = "github"; // github | gitlab | direct
    public string? Version { get; init; }
    public string? AssetMatch { get; init; }
    public AssetMatchMode AssetMatchMode { get; init; } = AssetMatchMode.Heuristic;
    public bool? StripRoot { get; init; }
    public IReadOnlyList<ShimDefinition> Shims { get; init; } = [];
    public IReadOnlyList<string> Persist { get; init; } = [];
    public IReadOnlyList<ShortcutDefinition> Shortcuts { get; init; } = [];
}

public sealed record DscConfigurationEntry
{
    public required string Name { get; init; }
    public required string ConfigurationFile { get; init; }
    public bool AcceptAgreements { get; init; } = true;
}
