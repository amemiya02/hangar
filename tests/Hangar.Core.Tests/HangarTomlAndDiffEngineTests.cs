using Hangar.Core.Declarative;
using Hangar.Core.Domain;

namespace Hangar.Core.Tests;

public sealed class HangarTomlAndDiffEngineTests
{
    private readonly MachineStateDiffEngine _diffEngine = new();

    [Fact]
    public void RoundTripsFullHangarTomlDeterministically()
    {
        var manifest = new HangarManifest
        {
            SchemaVersion = 1,
            MachineName = "DEV-WORKSTATION",
            Settings = new HangarManifestSettings
            {
                MaxConcurrency = 6,
                RunDefenderScan = true,
                RequireChecksumVerification = true,
                ProxyUrl = "http://127.0.0.1:7890",
                MirrorPrefix = "https://mirror.example.com/"
            },
            WinGet =
            [
                new WinGetManifestPackage
                {
                    Id = "Microsoft.VisualStudioCode",
                    Source = "winget",
                    Scope = PackageInstallScope.User
                },
                new WinGetManifestPackage
                {
                    Id = "Git.Git",
                    Source = "winget",
                    Version = "2.47.1",
                    Scope = PackageInstallScope.Machine,
                    CustomArgs = "/VERYSILENT"
                }
            ],
            Scoop =
            [
                new ScoopManifestPackage { Bucket = "extras", Name = "lazygit" },
                new ScoopManifestPackage { Bucket = "main", Name = "jq", Version = "1.7.1" }
            ],
            Portable =
            [
                new PortableManifestPackage
                {
                    Id = "ripgrep",
                    Repo = "BurntSushi/ripgrep",
                    Source = "github",
                    Version = "14.1.1",
                    AssetMatch = ".*x86_64-pc-windows-msvc\\.zip$",
                    AssetMatchMode = AssetMatchMode.Regex,
                    StripRoot = true,
                    Persist = ["config"],
                    Shims =
                    [
                        new ShimDefinition("rg", "rg.exe", "--smart-case", ShimSubsystem.Cli)
                    ],
                    Shortcuts =
                    [
                        new ShortcutDefinition("Ripgrep Shell", "rg.exe", "--version")
                    ]
                }
            ],
            Dsc =
            [
                new DscConfigurationEntry
                {
                    Name = "dev-os-settings",
                    ConfigurationFile = "configs/windows-dev.dsc.yaml",
                    AcceptAgreements = true
                }
            ]
        };

        string toml1 = HangarTomlSerializer.Serialize(manifest);
        var parsed = HangarTomlSerializer.Parse(toml1);
        string toml2 = HangarTomlSerializer.Serialize(parsed);

        Assert.Equal(toml1, toml2);
        Assert.Equal("DEV-WORKSTATION", parsed.MachineName);
        Assert.Equal(6, parsed.Settings.MaxConcurrency);
        Assert.True(parsed.Settings.RunDefenderScan);
        Assert.Equal(2, parsed.WinGet.Count);
        Assert.Equal("Git.Git", parsed.WinGet[0].Id); // Sorted deterministically
        Assert.Equal(PackageInstallScope.Machine, parsed.WinGet[0].Scope);
        Assert.Equal(2, parsed.Scoop.Count);
        Assert.Single(parsed.Portable);
        Assert.Equal("ripgrep", parsed.Portable[0].Id);
        Assert.Equal(AssetMatchMode.Regex, parsed.Portable[0].AssetMatchMode);
        Assert.Single(parsed.Portable[0].Shims);
        Assert.Equal("--smart-case", parsed.Portable[0].Shims[0].DefaultArgs);
        Assert.Single(parsed.Portable[0].Persist);
        Assert.Single(parsed.Portable[0].Shortcuts);
        Assert.Single(parsed.Dsc);
    }

    [Fact]
    public void DiffEngineProducesIdempotentEmptyPlanWhenStateConverged()
    {
        string portableKey = PackageKey.Create(PackageProviderKind.Portable, "ripgrep", "github");
        var snapshot = new MachineStateSnapshot(
            InstalledPackages:
            [
                new InstalledPackageRecord
                {
                    Id = PackageKey.Create(PackageProviderKind.WinGet, "Git.Git", "winget"),
                    Provider = PackageProviderKind.WinGet,
                    PackageId = "Git.Git",
                    DisplayName = "Git",
                    Source = "winget",
                    CurrentVersion = "2.47.1",
                    PinnedVersion = "2.47.1"
                },
                new InstalledPackageRecord
                {
                    Id = PackageKey.Create(PackageProviderKind.Scoop, "jq", "main"),
                    Provider = PackageProviderKind.Scoop,
                    PackageId = "jq",
                    DisplayName = "jq",
                    Source = "main",
                    CurrentVersion = "1.7.1"
                },
                new InstalledPackageRecord
                {
                    Id = portableKey,
                    Provider = PackageProviderKind.Portable,
                    PackageId = "ripgrep",
                    DisplayName = "ripgrep",
                    Source = "github",
                    RepoUrl = "BurntSushi/ripgrep",
                    CurrentVersion = "v14.1.1",
                    PinnedVersion = "14.1.1",
                    StripRoot = true
                }
            ],
            ShimsByPackageId: new Dictionary<string, IReadOnlyList<ShimRegistrationRecord>>
            {
                [portableKey] =
                [
                    new ShimRegistrationRecord
                    {
                        ShimName = "rg",
                        InstalledPackageId = portableKey,
                        TargetRelativePath = "rg.exe",
                        ShimExePath = @"C:\shims\rg.exe",
                        ShimManifestPath = @"C:\shims\rg.shim"
                    }
                ]
            },
            PersistByPackageId: new Dictionary<string, IReadOnlyList<PersistMappingRecord>>
            {
                [portableKey] =
                [
                    new PersistMappingRecord
                    {
                        InstalledPackageId = portableKey,
                        RelativePath = "config",
                        PersistTarget = "config",
                        LinkKind = PersistLinkKind.Junction
                    }
                ]
            },
            ShortcutsByPackageId: new Dictionary<string, IReadOnlyList<ShortcutRegistrationRecord>>());

        var exported = MachineStateDiffEngine.ExportFromSnapshot(snapshot);
        string toml = HangarTomlSerializer.Serialize(exported);
        var reparsed = HangarTomlSerializer.Parse(toml);

        var plan = _diffEngine.ComputeDiff(reparsed, snapshot);

        Assert.False(plan.HasChanges);
        Assert.Equal(3, plan.UnchangedPackageKeys.Count);
        Assert.Empty(plan.UnmanagedPackages);
    }

    [Fact]
    public void DiffEngineDetectsInstallsVersionPinsMetadataDriftAndPrune()
    {
        string portableKey = PackageKey.Create(PackageProviderKind.Portable, "fd", "github");
        var actual = new MachineStateSnapshot(
            InstalledPackages:
            [
                new InstalledPackageRecord
                {
                    Id = PackageKey.Create(PackageProviderKind.WinGet, "Git.Git", "winget"),
                    Provider = PackageProviderKind.WinGet,
                    PackageId = "Git.Git",
                    DisplayName = "Git",
                    Source = "winget",
                    CurrentVersion = "2.45.0"
                },
                new InstalledPackageRecord
                {
                    Id = portableKey,
                    Provider = PackageProviderKind.Portable,
                    PackageId = "fd",
                    DisplayName = "fd",
                    Source = "github",
                    RepoUrl = "sharkdp/fd",
                    CurrentVersion = "10.2.0",
                    StripRoot = true
                },
                new InstalledPackageRecord
                {
                    Id = PackageKey.Create(PackageProviderKind.Scoop, "unwanted", "main"),
                    Provider = PackageProviderKind.Scoop,
                    PackageId = "unwanted",
                    DisplayName = "unwanted",
                    Source = "main",
                    CurrentVersion = "1.0.0"
                }
            ],
            ShimsByPackageId: new Dictionary<string, IReadOnlyList<ShimRegistrationRecord>>(),
            PersistByPackageId: new Dictionary<string, IReadOnlyList<PersistMappingRecord>>(),
            ShortcutsByPackageId: new Dictionary<string, IReadOnlyList<ShortcutRegistrationRecord>>());

        var desired = new HangarManifest
        {
            Settings = new HangarManifestSettings { PruneUnmanagedPackages = true },
            WinGet =
            [
                new WinGetManifestPackage { Id = "Git.Git", Source = "winget", Version = "2.47.1" },
                new WinGetManifestPackage { Id = "Microsoft.PowerShell", Source = "winget" }
            ],
            Portable =
            [
                new PortableManifestPackage
                {
                    Id = "fd",
                    Repo = "sharkdp/fd",
                    Source = "github",
                    Version = "10.2.0",
                    Shims = [new ShimDefinition("fd", "fd.exe")]
                }
            ]
        };

        var plan = _diffEngine.ComputeDiff(desired, actual);

        Assert.Contains(plan.Actions, a => a.Kind == RehydrationActionKind.ChangeVersion && a.PackageId == "Git.Git");
        Assert.Contains(plan.Actions, a => a.Kind == RehydrationActionKind.Install && a.PackageId == "Microsoft.PowerShell");
        Assert.Contains(plan.Actions, a => a.Kind == RehydrationActionKind.SyncPortableMetadata && a.PackageId == "fd");
        Assert.Contains(plan.Actions, a => a.Kind == RehydrationActionKind.Remove && a.PackageId == "unwanted");
        Assert.Single(plan.UnmanagedPackages);
    }
}
