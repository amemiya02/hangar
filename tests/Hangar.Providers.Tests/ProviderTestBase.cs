using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;
using Hangar.Providers.Scoop;

namespace Hangar.Providers.Tests;

/// <summary>A Hangar root, a Scoop root and a fake network in one temp folder, with the real runtime behind the providers.</summary>
public abstract class ProviderTestBase : IAsyncLifetime, IDisposable
{
    private readonly HttpClient _http;
    private readonly HangarDatabase _db;
    private readonly AuditLogger _audit;

    protected ProviderTestBase()
    {
        Paths = new HangarPaths(Path.Combine(TempRoot, "hangar"));
        ScoopRoot = Path.Combine(TempRoot, "scoop");
        _http = HangarHttpClientFactory.CreateClient(customHandler: Handler);
        _db = new HangarDatabase(Paths.DatabasePath);
        Repository = new HangarRepository(_db);
        _audit = new AuditLogger(Paths, Repository);
        Runtime = new PortableRuntimeService(
            Paths,
            Repository,
            _audit,
            new ArchiveExtractor(),
            new ShimManager(Paths, Repository),
            new ShellLinkService(Paths),
            new RestartManagerService());
        Verifier = new SupplyChainPipeline(new ChecksumVerifier(_http), new AuthenticodeInspector(), new DefenderScanner(), _audit);
        Buckets = new ScoopBucketReader(ScoopRoot);
    }

    protected string TempRoot { get; } = Path.Combine(Path.GetTempPath(), $"hangar-provider-test-{Guid.NewGuid():N}");
    protected string ScoopRoot { get; }
    protected HangarPaths Paths { get; }
    protected HangarRepository Repository { get; }
    protected PortableRuntimeService Runtime { get; }
    protected ISupplyChainVerifier Verifier { get; }
    protected ScoopBucketReader Buckets { get; }
    private protected StubHandler Handler { get; } = new();

    protected ScoopPackageProvider CreateScoop() =>
        new(Buckets, Paths, Repository, CreateDownloader(), Runtime, Verifier);

    protected PortableReleaseProvider CreatePortable(ISupplyChainVerifier? verifier = null, TimeSpan? updateCheckTimeout = null) =>
        new(
            Paths,
            Repository,
            new GitHubReleaseClient(_http, Repository, new CredentialVaultService()),
            new GitLabReleaseClient(_http, Repository, _ => null),
            new HeuristicAssetScorer(),
            CreateDownloader(),
            Runtime,
            verifier ?? Verifier)
        {
            UpdateCheckTimeout = updateCheckTimeout ?? TimeSpan.FromSeconds(30)
        };

    private ResumableDownloader CreateDownloader() => new(_http, new NetworkOptions { MaxRetries = 0 });

    /// <summary>Answers every request for one of the file names with its bytes, everything else with 404.</summary>
    protected void Serve(params (string UrlSuffix, byte[] Body)[] files) =>
        Handler.Respond = request =>
        {
            var file = files.FirstOrDefault(f => request.RequestUri!.AbsoluteUri.EndsWith(f.UrlSuffix, StringComparison.Ordinal));
            return file.Body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Body) };
        };

    protected static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                stream.Write(content);
            }
        }

        return buffer.ToArray();
    }

    protected static string Hash(HashAlgorithmName algorithm, byte[] data) =>
        Convert.ToHexStringLower(CryptographicOperations.HashData(algorithm, data));

    protected static byte[] RunnableExe() => File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe"));

    public Task InitializeAsync() => _db.InitializeAsync();

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose()
    {
        _audit.Dispose();
        _http.Dispose();
        Handler.Dispose();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(TempRoot);
        }
        catch
        {
            // Best effort
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>A copy of cmd.exe that waits on its standard input until it is disposed.</summary>
    protected sealed class RunningApp : IDisposable
    {
        private readonly Process _process;

        private RunningApp(Process process) => _process = process;

        public bool HasExited => _process.HasExited;

        public static async Task<RunningApp> StartAsync(string exePath)
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "/q /k echo ready",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            })!;
            await process.StandardOutput.ReadLineAsync();
            return new RunningApp(process);
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }

            _process.Dispose();
        }
    }
}
