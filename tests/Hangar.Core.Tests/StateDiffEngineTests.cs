using Hangar.Core.Declarative;
using Hangar.Core.Domain;

namespace Hangar.Core.Tests;

public sealed class StateDiffEngineTests
{
    private static readonly HangarManifestSettings Prune = new() { PruneUnmanagedPackages = true };
    private readonly MachineStateDiffEngine _diffEngine = new();

    [Theory]
    [InlineData("lazygit", "scoop-lazygit")]
    [InlineData("KeePassXC", "scoop-keepassxc")]
    public void ScoopAppInstalledByHangarIsExportedAndPrunedOnlyAsTheScoopApp(string app, string companionId)
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.Scoop, app, "extras"),
            Package(PackageProviderKind.Portable, companionId, "extras"));

        var exported = MachineStateDiffEngine.ExportFromSnapshot(snapshot, Prune);
        Assert.Equal(app, Assert.Single(exported.Scoop).Name);
        Assert.Empty(exported.Portable);

        var converged = _diffEngine.ComputeDiff(exported, snapshot);
        Assert.Empty(converged.Actions);
        Assert.Empty(converged.UnmanagedPackages);

        // Pruning the Scoop app already uninstalls its portable files, so a second Remove would hit deleted state.
        var pruned = _diffEngine.ComputeDiff(new HangarManifest { Settings = Prune }, snapshot);
        var remove = Assert.Single(pruned.Actions);
        Assert.Equal((RehydrationActionKind.Remove, PackageProviderKind.Scoop, app), (remove.Kind, remove.Provider, remove.PackageId));
    }

    [Fact]
    public void PortableAppFromAnotherSourceIsNotMistakenForAScoopCompanion()
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.Scoop, "jq", "main"),
            Package(PackageProviderKind.Portable, "scoop-jq", "github", "someone/scoop-jq"));

        Assert.Single(MachineStateDiffEngine.ExportFromSnapshot(snapshot).Portable);
        var plan = _diffEngine.ComputeDiff(new HangarManifest { Settings = Prune }, snapshot);
        Assert.Equal(2, plan.Actions.Count(a => a.Kind == RehydrationActionKind.Remove));
    }

    [Fact]
    public void StaleScoopCompanionEntriesInOlderExportsAreIgnored()
    {
        var desired = HangarTomlSerializer.Parse(
            """
            [settings]
            prune_unmanaged_packages = true

            [[scoop]]
            bucket = "extras"
            name = "lazygit"

            [[portable]]
            id = "scoop-lazygit"
            repo = "scoop-lazygit"
            source = "extras"

            [[portable.shims]]
            name = "old-shim"
            target = "lazygit.exe"
            """);

        var newMachine = _diffEngine.ComputeDiff(desired, Snapshot());
        Assert.Equal(PackageProviderKind.Scoop, Assert.Single(newMachine.Actions).Provider);

        var sameMachine = _diffEngine.ComputeDiff(desired, Snapshot(
            Package(PackageProviderKind.Scoop, "lazygit", "extras"),
            Package(PackageProviderKind.Portable, "scoop-lazygit", "extras")));
        Assert.Empty(sameMachine.Actions);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X64\Foo")]
    [InlineData(@"MSIX\Microsoft.DesktopAppInstaller_1.0_x64__8wekyb3d8bbwe")]
    [InlineData(@"arp\user\x64\foo")]
    public void ProgramsKnownOnlyToWindowsAreNeitherPrunedNorExported(string id)
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.WinGet, id, "winget"),
            Package(PackageProviderKind.WinGet, "Git.Git", "winget"));

        Assert.Equal("Git.Git", Assert.Single(MachineStateDiffEngine.ExportFromSnapshot(snapshot).WinGet).Id);

        var plan = _diffEngine.ComputeDiff(new HangarManifest { Settings = Prune }, snapshot);
        Assert.Equal("Git.Git", Assert.Single(plan.Actions).PackageId);
        Assert.Contains(plan.UnmanagedPackages, p => p.PackageId == id);
    }

    [Fact]
    public void LocalOnlyPortableAppIsSkippedOnExportReportedAndNeverPruned()
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.Portable, "my-tool", "local"),
            Package(PackageProviderKind.Portable, "fd", "github", "sharkdp/fd"),
            Package(PackageProviderKind.Scoop, "jq", "main"),
            Package(PackageProviderKind.Portable, "scoop-jq", "main"));

        var exported = MachineStateDiffEngine.ExportFromSnapshot(snapshot, Prune);
        Assert.Equal("fd", Assert.Single(exported.Portable).Id);
        Assert.Equal("my-tool", Assert.Single(MachineStateDiffEngine.GetLocalOnlyPackages(snapshot)).PackageId);

        var plan = _diffEngine.ComputeDiff(exported, snapshot);
        Assert.Empty(plan.Actions);
        Assert.Equal("my-tool", Assert.Single(plan.UnmanagedPackages).PackageId);
    }

    [Theory]
    [InlineData("extras")]
    [InlineData("github")]
    public void CompanionOfAScoopAppThatMovedBucketsIsNeitherPrunedNorExported(string companionSource)
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.Scoop, "jq", "main"),
            Package(PackageProviderKind.Portable, "scoop-jq", companionSource));

        Assert.Empty(MachineStateDiffEngine.GetLocalOnlyPackages(snapshot));
        var plan = _diffEngine.ComputeDiff(MachineStateDiffEngine.ExportFromSnapshot(snapshot, Prune), snapshot);
        Assert.Empty(plan.Actions);
        Assert.Empty(plan.UnmanagedPackages);
    }

    [Fact]
    public void ScoopAppRecordedInTwoBucketsIsRemovedOnceAndNeverWhenDeclared()
    {
        // Uninstalling a Scoop app removes its rows in every bucket.
        var snapshot = Snapshot(
            Package(PackageProviderKind.Scoop, "jq", "main"),
            Package(PackageProviderKind.Scoop, "jq", "extras"));

        Assert.Single(_diffEngine.ComputeDiff(new HangarManifest { Settings = Prune }, snapshot).Actions);
        Assert.Empty(_diffEngine.ComputeDiff(
            new HangarManifest { Settings = Prune, Scoop = [new ScoopManifestPackage { Name = "JQ", Bucket = "main" }] },
            snapshot).Actions);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X64\7-Zip")]
    [InlineData(@"MSIX\7zip_1.0_x64")]
    public void NoWinGetProgramIsPrunedWhileADeclaredSystemIdMatchesNothing(string declaredId)
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.WinGet, "7zip.7zip", "winget"),
            Package(PackageProviderKind.Scoop, "unwanted", "main"));
        var manifest = new HangarManifest { Settings = Prune, WinGet = [new WinGetManifestPackage { Id = declaredId }] };

        var plan = _diffEngine.ComputeDiff(manifest, snapshot);

        Assert.Equal("unwanted", Assert.Single(plan.Actions, a => a.Kind == RehydrationActionKind.Remove).PackageId);
        string warning = Assert.Single(plan.Warnings);
        Assert.Contains(declaredId, warning, StringComparison.Ordinal);
        Assert.Contains("hangar list", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void MatchedSystemIdDoesNotStopPruning()
    {
        var snapshot = Snapshot(
            Package(PackageProviderKind.WinGet, @"ARP\Machine\X64\Driver", "winget"),
            Package(PackageProviderKind.WinGet, "Git.Git", "winget"));
        var manifest = new HangarManifest { Settings = Prune, WinGet = [new WinGetManifestPackage { Id = @"ARP\Machine\X64\Driver" }] };

        var plan = _diffEngine.ComputeDiff(manifest, snapshot);

        Assert.Equal("Git.Git", Assert.Single(plan.Actions).PackageId);
        Assert.Empty(plan.Warnings);
    }

    private static MachineStateSnapshot Snapshot(params InstalledPackageRecord[] packages) => new(
        packages,
        new Dictionary<string, IReadOnlyList<ShimRegistrationRecord>>(),
        new Dictionary<string, IReadOnlyList<PersistMappingRecord>>(),
        new Dictionary<string, IReadOnlyList<ShortcutRegistrationRecord>>());

    private static InstalledPackageRecord Package(PackageProviderKind provider, string id, string source, string? repo = null) => new()
    {
        Id = PackageKey.Create(provider, id, source),
        Provider = provider,
        PackageId = id,
        DisplayName = id,
        Source = source,
        CurrentVersion = "1.0.0",
        RepoUrl = repo
    };
}
