using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Integration.Tests;

public sealed class UpdateSafetyTests : IDisposable
{
    private const string AssetName = "Hangar-9.9.9-win-x64.zip";
    private const string AssetUrl = "https://dl.example/" + AssetName;
    private const string ChecksumsUrl = "https://dl.example/SHA256SUMS";

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-upd-test-{Guid.NewGuid():N}");
    private readonly List<Process> _children = [];

    public UpdateSafetyTests() => Directory.CreateDirectory(_tempRoot);

    // ---- Verification before staging ----

    [Fact]
    public async Task UpdateIsRefusedBeforeStagingWhenNothingCanVouchForTheArchive()
    {
        var run = await PrepareAsync(digest: null, checksums: null);

        Assert.Null(run.Exception);
        Assert.False(run.Result!.Succeeded);
        Assert.Contains("SHA256SUMS", run.Result.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(run.StagingDirectory));
        Assert.Equal(AuditOutcome.Aborted, Assert.Single(run.Audit).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateIsRefusedBeforeStagingWhenEitherPublishedHashDiffers(bool wrongDigest)
    {
        string wrong = new('0', 64);
        var run = await PrepareAsync(
            digest: sha => "sha256:" + (wrongDigest ? wrong : sha),
            checksums: sha => $"{(wrongDigest ? sha : wrong)}  {AssetName}\n");

        Assert.Null(run.Exception);
        Assert.False(run.Result!.Succeeded);
        Assert.Contains("MISMATCH", run.Result.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(run.StagingDirectory));
    }

    [Fact]
    public async Task RequireChecksumStillDemandsSha256SumsWhenTheDigestMatches()
    {
        var run = await PrepareAsync(digest: sha => "sha256:" + sha, checksums: null, requireChecksum: true);

        Assert.Null(run.Exception);
        Assert.False(run.Result!.Succeeded);
        Assert.False(Directory.Exists(run.StagingDirectory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateIsStagedWhenDigestOrChecksumsMatch(bool viaDigest)
    {
        var run = await PrepareAsync(
            digest: viaDigest ? sha => "sha256:" + sha : null,
            checksums: viaDigest ? null : sha => $"{sha}  {AssetName}\n");

        // The archive deliberately has no hangar.exe, so nothing can be launched after staging.
        Assert.IsType<FileNotFoundException>(run.Exception);
        Assert.True(File.Exists(Path.Combine(run.StagingDirectory, "version.marker")));
    }

    [Fact]
    public async Task ChecksumFilesAreFetchedFromTheOriginNotTheMirror()
    {
        string sha = new('a', 64);
        var requested = new List<string>();
        using var http = HangarHttpClientFactory.CreateClient(customHandler: new DelegateHandler(request =>
        {
            requested.Add(request.RequestUri!.AbsoluteUri);
            return Text($"{sha}  {AssetName}\n");
        }));
        var verifier = new ChecksumVerifier(http, new NetworkOptions { MirrorPrefix = "https://mirror.example/" });

        var result = await verifier.VerifyAsync(AssetName, sha, siblingReleaseAssets: [new ReleaseAsset("SHA256SUMS", ChecksumsUrl)]);

        Assert.True(result.Verified);
        Assert.Equal([ChecksumsUrl], requested);
    }

    [Fact]
    public async Task CancellingAChecksumDownloadIsNotReportedAsMissingChecksum()
    {
        using var cts = new CancellationTokenSource();
        using var http = HangarHttpClientFactory.CreateClient(customHandler: new DelegateHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ChecksumVerifier(http).VerifyAsync(
            AssetName,
            new string('a', 64),
            siblingReleaseAssets: [new ReleaseAsset("SHA256SUMS", ChecksumsUrl)],
            cancellationToken: cts.Token));
    }

    // ---- Applying the staged update ----

    [Fact]
    public async Task LockedTargetFileRollsBackEveryFileAndStillRelaunches()
    {
        string root = await CreateHangarRootAsync("data root");
        string staging = CreateFiles("staging", ("a.txt", "new"), (@"added\new.txt", "new"), (@"sub\b.txt", "new"), ("z-locked.txt", "new"));
        string target = CreateFiles("install", ("a.txt", "old"), (@"sub\b.txt", "old"), ("z-locked.txt", "old"), ("user.txt", "mine"));
        string marker = Path.Combine(_tempRoot, "relaunched.txt");
        string relaunch = Path.Combine(_tempRoot, "relaunch.cmd");
        await File.WriteAllTextAsync(relaunch, $"@echo %*> \"{marker}\"\r\n");

        int rc;
        using (new FileStream(Path.Combine(target, "z-locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rc = await SelfUpdateService.ApplyStagedUpdateAsync(0, staging, target, relaunch, hangarRoot: root, explicitLanguage: "zh-CN");
        }

        Assert.NotEqual(0, rc);
        Assert.Equal(["a.txt=old", @"sub\b.txt=old", "user.txt=mine", "z-locked.txt=old"], Snapshot(target));
        Assert.Empty(Directory.GetDirectories(target).Select(Path.GetFileName).Except(["sub"]));

        var audit = Assert.Single(await ReadAuditAsync(root));
        Assert.Equal(AuditOutcome.Failed, audit.Outcome);
        Assert.Contains("z-locked.txt", audit.ErrorMessage, StringComparison.Ordinal);

        await WaitUntilAsync(() => File.Exists(marker) && new FileInfo(marker).Length > 0);
        Assert.Equal($"--root \"{root}\" --lang zh-CN", (await File.ReadAllTextAsync(marker)).Trim());
    }

    [Fact]
    public async Task RunningExecutableInTheTargetIsReplaced()
    {
        string root = await CreateHangarRootAsync("data");
        string staging = CreateFiles("staging", ("tool.exe", "new"));
        string target = CreateFiles("install");
        StartIdleProcess(Path.Combine(target, "tool.exe"));

        int rc = await SelfUpdateService.ApplyStagedUpdateAsync(0, staging, target, hangarRoot: root);

        Assert.Equal(0, rc);
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(target, "tool.exe")));
        Assert.Equal(AuditOutcome.Success, Assert.Single(await ReadAuditAsync(root)).Outcome);
    }

    [Fact]
    public async Task NothingIsTouchedOrRelaunchedWhileTheParentIsStillRunning()
    {
        string staging = CreateFiles("staging", ("a.txt", "new"));
        string target = CreateFiles("install", ("a.txt", "old"));
        string marker = Path.Combine(_tempRoot, "relaunched.txt");
        string relaunch = Path.Combine(_tempRoot, "relaunch.cmd");
        await File.WriteAllTextAsync(relaunch, $"@echo %*> \"{marker}\"\r\n");
        var parent = StartIdleProcess(Path.Combine(_tempRoot, "parent.exe"));

        int rc = await SelfUpdateService.ApplyStagedUpdateAsync(
            parent.Id, staging, target, relaunch, parentExitTimeout: TimeSpan.FromMilliseconds(300));

        Assert.NotEqual(0, rc);
        Assert.Equal(["a.txt=old"], Snapshot(target));
        await Task.Delay(500);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void WorkerArgumentsKeepTheRootAndOnlyRelaunchWhenAskedTo()
    {
        var app = SelfUpdateService.BuildUpdaterWorkerStartInfo(
            @"C:\stage\hangar.exe", 42, @"C:\stage", @"C:\app", @"D:\Portable Root\", @"C:\app\Hangar.App.exe", "zh-CN").ArgumentList;
        var cli = SelfUpdateService.BuildUpdaterWorkerStartInfo(
            @"C:\stage\hangar.exe", 42, @"C:\stage", @"C:\app", @"D:\Portable", relaunchExecutable: null, explicitLanguage: null).ArgumentList;

        // The leading arguments are the contract with every released worker.
        Assert.Equal(["self-update-apply", "--pid", "42", "--source", @"C:\stage", "--target", @"C:\app"], cli.Take(7));
        Assert.Equal(@"D:\Portable Root\", app[app.IndexOf("--root") + 1]);
        Assert.Equal("zh-CN", app[app.IndexOf("--lang") + 1]);
        Assert.Equal(@"C:\app\Hangar.App.exe", app[app.IndexOf("--relaunch") + 1]);
        Assert.Equal(@"D:\Portable", cli[cli.IndexOf("--root") + 1]);
        Assert.DoesNotContain("--relaunch", cli);
        Assert.DoesNotContain("--lang", cli);
    }

    // ---- Staging cleanup ----

    [Fact]
    public async Task CleanupDeletesOnlyFinishedStagingDirectories()
    {
        var paths = new HangarPaths(Path.Combine(_tempRoot, "data"));
        string stagingRoot = Path.Combine(paths.CacheDirectory, "self-update");
        foreach (string name in new[] { "0.1.0", "0.1.2-rc.1", "0.1.2", "0.2.0", "notes" })
        {
            CreateFiles(Path.Combine(stagingRoot, name), ("hangar.exe", name));
        }

        StartIdleProcess(Path.Combine(stagingRoot, "0.1.1", "hangar.exe"));
        await CreateHangarRootAsync("data");
        using var http = HangarHttpClientFactory.CreateClient(customHandler: new DelegateHandler(_ => Text(string.Empty)));
        using var audit = CreateAuditLogger(paths);
        var service = CreateService(paths, audit, http, []);

        int deleted = service.DeleteFinishedStagingDirectories(currentVersionOverride: "0.1.2");

        Assert.Equal(3, deleted);
        Assert.Equal(["0.1.1", "0.2.0", "notes"], Directory.GetDirectories(stagingRoot).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(stagingRoot, "0.1.1", "hangar.exe")));
    }

    // ---- Helpers ----

    private sealed record PrepareRun(SelfUpdatePrepareResult? Result, Exception? Exception, string StagingDirectory, IReadOnlyList<AuditLogRecord> Audit);

    private async Task<PrepareRun> PrepareAsync(Func<string, string>? digest, Func<string, string>? checksums, bool requireChecksum = false)
    {
        string root = await CreateHangarRootAsync("data");
        var paths = new HangarPaths(root);
        byte[] archive = CreateArchiveWithoutExecutable();
        string sha = Convert.ToHexStringLower(SHA256.HashData(archive));
        ReleaseAsset[] assets =
        [
            new(AssetName, AssetUrl, archive.Length, Digest: digest?.Invoke(sha)),
            new("SHA256SUMS", ChecksumsUrl)
        ];
        using var http = HangarHttpClientFactory.CreateClient(customHandler: new DelegateHandler(request =>
            request.RequestUri!.AbsoluteUri == AssetUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }
                : checksums is null ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Text(checksums(sha))));

        SelfUpdatePrepareResult? result = null;
        Exception? exception;
        using (var audit = CreateAuditLogger(paths))
        {
            var service = CreateService(paths, audit, http, assets);
            var check = new SelfUpdateCheckResult("0.1.0", "9.9.9", true, "org/hangar", null, null, assets[0], assets, false);

            // An empty install directory guarantees that no worker executable can be found or started.
            exception = await Record.ExceptionAsync(async () => result = await service.DownloadStageAndLaunchUpdaterAsync(
                check,
                installDirectoryOverride: CreateFiles("empty-install"),
                requireChecksum: requireChecksum));
        }

        return new PrepareRun(result, exception, Path.Combine(paths.CacheDirectory, "self-update", "9.9.9"), await ReadAuditAsync(root));
    }

    private static byte[] CreateArchiveWithoutExecutable()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("Hangar-9.9.9-win-x64/version.marker").Open());
            writer.Write("9.9.9");
        }

        return buffer.ToArray();
    }

    private static SelfUpdateService CreateService(HangarPaths paths, AuditLogger audit, HttpClient http, IReadOnlyList<ReleaseAsset> assets) =>
        new(
            new SelfUpdateTests.FakePortableReleaseProvider(new ReleaseDescriptor("org/hangar", "v9.9.9", "9.9.9", null, null, false, null, assets)),
            new HeuristicAssetScorer(),
            new ResumableDownloader(http),
            new ArchiveExtractor(),
            new ChecksumVerifier(http),
            paths,
            audit);

    private static AuditLogger CreateAuditLogger(HangarPaths paths) =>
        new(paths, new HangarRepository(new HangarDatabase(paths.DatabasePath)));

    private async Task<string> CreateHangarRootAsync(string name)
    {
        string root = Path.Combine(_tempRoot, name);
        await using var db = new HangarDatabase(new HangarPaths(root).DatabasePath);
        await db.InitializeAsync();
        return root;
    }

    private static async Task<IReadOnlyList<AuditLogRecord>> ReadAuditAsync(string root)
    {
        await using var db = new HangarDatabase(new HangarPaths(root).DatabasePath);
        return await new HangarRepository(db).GetRecentAuditLogsAsync();
    }

    private string CreateFiles(string directory, params (string RelativePath, string Content)[] files)
    {
        string root = Path.Combine(_tempRoot, directory);
        Directory.CreateDirectory(root);
        foreach (var (relativePath, content) in files)
        {
            string path = Path.Combine(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return root;
    }

    private static string[] Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(directory, f)}={File.ReadAllText(f)}")
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>Runs a private copy of cmd.exe that waits for input until the test ends.</summary>
    private Process StartIdleProcess(string executablePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), executablePath);
        var process = Process.Start(new ProcessStartInfo(executablePath, "/d /k")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        })!;
        _children.Add(process);
        return process;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition());
    }

    private static HttpResponseMessage Text(string content) =>
        new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/plain") };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(respond(request));
            }
            catch (Exception ex)
            {
                return Task.FromException<HttpResponseMessage>(ex);
            }
        }
    }

    public void Dispose()
    {
        foreach (var child in _children)
        {
            child.Kill();
            child.WaitForExit();
            child.Dispose();
        }

        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best effort
        }
    }
}
