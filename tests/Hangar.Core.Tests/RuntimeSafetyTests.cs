using System.IO.Compression;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

/// <summary>Real runtime services on a throw-away root, with adopted apps living in a sibling "Tools" folder.</summary>
#pragma warning disable CA1001 // xUnit disposes the fields through IAsyncLifetime.DisposeAsync
public abstract class RuntimeTestBase : IAsyncLifetime
#pragma warning restore CA1001
{
    protected string TempRoot { get; } = Path.Combine(Path.GetTempPath(), $"hangar-runtime-{Guid.NewGuid():N}");
    protected string ToolsDir => Path.Combine(TempRoot, "Tools");
    protected HangarPaths Paths { get; private set; } = null!;
    protected HangarRepository Repo { get; private set; } = null!;
    protected PortableAdoptionService Adoption { get; private set; } = null!;
    protected PortableRuntimeService Runtime { get; private set; } = null!;

    private HangarDatabase _db = null!;
    private AuditLogger _audit = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(ToolsDir);
        Paths = new HangarPaths(Path.Combine(TempRoot, "root"));
        _db = new HangarDatabase(Paths.DatabasePath);
        await _db.InitializeAsync();
        Repo = new HangarRepository(_db);
        _audit = new AuditLogger(Paths, Repo);
        Adoption = new PortableAdoptionService(Paths, Repo, new ShimManager(Paths, Repo), _audit);
        Runtime = CreateRuntime();
    }

    public async Task DisposeAsync()
    {
        _audit.Dispose();
        await _db.DisposeAsync();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(TempRoot);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    protected PortableRuntimeService CreateRuntime(string? shimTemplates = null) => new(
        Paths,
        Repo,
        _audit,
        new ArchiveExtractor(),
        new ShimManager(Paths, Repo, shimTemplates),
        new ShellLinkService(Paths),
        new RestartManagerService());

    protected string CreateZip(string name, params (string Path, string Content)[] files)
    {
        string zipPath = Path.Combine(TempRoot, name);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (path, content) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        return zipPath;
    }

    /// <summary>Zip with a runnable copy of cmd.exe as sleeper.exe and a ver.txt marker.</summary>
    protected string CreateRunnableZip(string version)
    {
        string zipPath = CreateZip($"lockapp-{version}.zip", ("ver.txt", version));
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Update);
        zip.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "sleeper.exe");
        return zipPath;
    }

    /// <summary>Creates Tools\&lt;name&gt; from the given files and adopts it as version 1.0.0.</summary>
    protected async Task<string> AdoptFolderAsync(string name, string[] persistPaths, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(ToolsDir, name);
        WriteFiles(dir, files);
        var result = await Adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest
        {
            FolderPath = dir,
            RepoUrl = $"owner/{name}",
            Version = "1.0.0",
            PersistPaths = persistPaths
        });
        Assert.True(result.Succeeded, result.Message);
        return dir;
    }

    protected static void WriteFiles(string dir, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    protected static PortableInstallPayload Payload(string appId, string version, string archive, params ShimDefinition[] shims) => new()
    {
        AppId = appId,
        DisplayName = appId,
        Version = version,
        ArchiveFilePath = archive,
        Shims = shims
    };

    protected async Task<InstalledPackageRecord> GetPackageAsync(string appId) =>
        Assert.Single(await Repo.GetInstalledPackagesAsync(PackageProviderKind.Portable), p => p.PackageId == appId);

    protected sealed class SyncProgress(Action<OperationProgress> onReport) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => onReport(value);
    }
}
