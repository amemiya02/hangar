using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Integration.Tests;

/// <summary>
/// Runs hangar.exe against a temporary root. The saved proxy of that root is a loopback listener that refuses everything,
/// so no command reaches the network.
/// </summary>
public sealed class CliCommandTests : IAsyncLifetime, IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"hangar-cli-test-{Guid.NewGuid():N}");
    private readonly string _root;
    private readonly HangarPaths _paths;
    private readonly RefusingProxy _proxy = new();

    public CliCommandTests()
    {
        _root = Path.Combine(_temp, "root");
        _paths = new HangarPaths(_root);
    }

    public Task InitializeAsync() => WithRepositoryAsync(repo => repo.SetProviderSettingAsync("network", "proxy_url", _proxy.Url));

    [Theory]
    [InlineData("diff", "nope.toml", "nope.toml")]
    [InlineData("apply", "nope.toml", "nope.toml")]
    [InlineData("list", "-p", "foo", "foo")]
    [InlineData("install", "a/b", "-p", "foo", "foo")]
    [InlineData("install", "a/b", "--match", "x64", "--match-mode", "fuzzy", "fuzzy")]
    [InlineData("install", "a/b", "--scope", "everyone", "everyone")]
    [InlineData("install", "a/b", "--shim", "foo", "foo")]
    [InlineData("install", "a/b", "--shim", "=foo.exe", "=foo.exe")]
    [InlineData("adopt", ".", "--shim", "foo", "foo")]
    [InlineData("upgrade", "--all")]
    [InlineData("upgrade", "fd", "--all", "--all")]
    [InlineData("inspect-release", "owner/repo", "403")]
    public async Task UserErrorsPrintOneReadableLineAndExitWithOne(params string[] argumentsThenExpectedText)
    {
        string[] arguments = argumentsThenExpectedText is ["upgrade", "--all"] ? ["upgrade"] : argumentsThenExpectedText[..^1];

        var (exit, _, err) = await RunAsync(arguments);

        Assert.Equal(1, exit);
        Assert.Contains(argumentsThenExpectedText[^1], err, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", err, StringComparison.Ordinal);
        Assert.Single(err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (arguments[0] != "inspect-release")
        {
            Assert.Empty(_proxy.Requests);
        }
    }

    [Fact]
    public async Task MalformedManifestIsReportedWithoutAStackTraceUnlessDebugging()
    {
        string manifest = await WriteManifestAsync("schema_version = 1\n[[portable]\n");

        var (exit, _, err) = await RunAsync("diff", manifest, "--db-only");
        Assert.Equal(1, exit);
        Assert.StartsWith("Error: ", err, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", err, StringComparison.Ordinal);

        var (_, _, debugErr) = await RunAsync(["diff", manifest, "--db-only"], environment: ("HANGAR_DEBUG", "1"));
        Assert.Contains("   at ", debugErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UninstallingSomethingThatIsNotInstalledFails()
    {
        string untracked = Path.Combine(_paths.AppsDirectory, "nope");
        Directory.CreateDirectory(untracked);

        var (exit, output, _) = await RunAsync("uninstall", "nope");

        Assert.Equal(1, exit);
        Assert.Contains("not installed", output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(untracked));
    }

    [Fact]
    public async Task FailedUpdateCheckIsNotShownAsUpToDate()
    {
        await WithRepositoryAsync(repo => repo.UpsertInstalledPackageAsync(Portable("fd") with { RepoUrl = "sharkdp/fd" }));

        var (exit, output, err) = await RunAsync("updates", "-p", "portable");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("up to date", output, StringComparison.Ordinal);
        Assert.Contains("fd", err, StringComparison.Ordinal);

        var (jsonExit, json, jsonErr) = await RunAsync("updates", "-p", "portable", "--json");
        Assert.Equal((0, "[]"), (jsonExit, json.Trim()));
        Assert.Contains("fd", jsonErr, StringComparison.Ordinal);

        var (allExit, _, _) = await RunAsync("upgrade", "--all", "-p", "portable");
        Assert.Equal(1, allExit);
    }

    [Theory]
    [InlineData("--source", "gitlab", "CONNECT git.corp.invalid:443")]
    [InlineData("--source", "github", null)]
    public async Task InspectReleaseUsesTheGivenSource(string option, string source, string? expectedRequest)
    {
        var (exit, _, _) = await RunAsync("inspect-release", "https://git.corp.invalid/group/app", option, source);

        Assert.Equal(1, exit);
        Assert.Equal(expectedRequest is not null, _proxy.Requests.Any(r => expectedRequest is not null && r.StartsWith(expectedRequest, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task BucketThatCannotBeSyncedIsNamed()
    {
        string scoop = Path.Combine(_temp, "scoop");
        Directory.CreateDirectory(Path.Combine(scoop, "buckets", "not-a-clone"));

        var (exit, _, err) = await RunAsync(["updates", "-p", "scoop", "--sync-buckets"], environment: ("SCOOP", scoop));

        Assert.Equal(0, exit);
        Assert.Contains("not-a-clone", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstallThatCreatesAShimSaysThatItIsNotOnPath()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var writer = new StreamWriter(zip.CreateEntry("tool.exe").Open());
            await writer.WriteAsync("MZ");
        }

        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        Task serve = ServeOnceAsync(server, buffer.ToArray());
        string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/tool.zip";

        var (exit, output, err) = await RunAsync("install", url, "--shim", "tool=tool.exe");

        Assert.True(exit == 0, output + err);
        await serve;
        Assert.Contains(_paths.ShimsDirectory, err, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hangar path ensure", err, StringComparison.Ordinal);
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.DoesNotContain("[", lines[^1][..1], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.StartsWith("[download]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnusableSavedProxyIsNamedAndIgnored()
    {
        await WithRepositoryAsync(repo => repo.SetProviderSettingAsync("network", "proxy_url", "user:secret@proxy"));

        var (exit, _, err) = await RunAsync("list", "--db-only");

        Assert.Equal(0, exit);
        Assert.Contains("proxy_url", err, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportNamesWhatItLeavesOutOnStandardErrorOnly()
    {
        await WithRepositoryAsync(async repo =>
        {
            await repo.UpsertInstalledPackageAsync(Portable("my-tool"));
            await repo.UpsertInstalledPackageAsync(new InstalledPackageRecord
            {
                Id = "winget:winget/Git.Git",
                Provider = PackageProviderKind.WinGet,
                PackageId = "Git.Git",
                DisplayName = "Git",
                Source = "winget",
                CurrentVersion = "2.0"
            });
        });

        var (exit, output, err) = await RunAsync("export", "--db-only");

        Assert.Equal(0, exit);
        Assert.DoesNotContain("my-tool", output, StringComparison.Ordinal);
        Assert.Single(HangarTomlSerializer.Parse(output).WinGet);
        Assert.Contains("my-tool", err, StringComparison.Ordinal);
        Assert.Contains("override_args", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestWarningsGoToStandardErrorAndKeepTheExitCode()
    {
        await WithRepositoryAsync(repo => repo.UpsertInstalledPackageAsync(Portable("fd") with { RepoUrl = "sharkdp/fd" }));
        string manifest = await WriteManifestAsync("""
            presist = 1

            [[portable]]
            id = "fd"
            repo = "sharkdp/fd"
            persist = ["config"]
            """);

        foreach (string command in new[] { "diff", "apply", "diff" })
        {
            var (exit, output, err) = await RunAsync(command, manifest, "--db-only");
            Assert.Equal(0, exit);
            Assert.Contains("presist", command == "apply" ? output : err, StringComparison.Ordinal);
            Assert.Contains("NOT applied", err, StringComparison.Ordinal);
            Assert.DoesNotContain("converged", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DoctorShowsWhetherTheShimsFolderIsOnPath()
    {
        var (exit, output, err) = await RunAsync("doctor");

        Assert.Equal((0, string.Empty), (exit, err));
        string line = Assert.Single(output.Split('\n'), l => l.StartsWith("Shims on PATH:", StringComparison.Ordinal));
        Assert.Contains(_paths.ShimsDirectory, line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hangar path ensure", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \r\n")]
    public async Task EmptyPipedTokenIsRejected(string input)
    {
        string host = $"cli-test-{Guid.NewGuid():N}.local";

        var (exit, _, err) = await RunAsync(["token", "set", host], input);

        Assert.Equal(1, exit);
        Assert.NotEmpty(err);
        Assert.False(new CredentialVaultService().HasSecret(CredentialVaultService.GetTargetNameForProvider(host)));
    }

    [Fact]
    public async Task PipedTokenIsStored()
    {
        string host = $"cli-test-{Guid.NewGuid():N}.local";
        try
        {
            Assert.Equal(0, (await RunAsync(["token", "set", host], "secret-piped-pat\r\n")).ExitCode);
            var vault = new CredentialVaultService();
            Assert.Equal("secret-piped-pat", vault.ReadSecret(CredentialVaultService.GetTargetNameForProvider(host)));
        }
        finally
        {
            Assert.Equal(0, (await RunAsync("token", "delete", host)).ExitCode);
        }
    }

    [Fact]
    public async Task AdoptStoresTheGivenSourceAndPersistPaths()
    {
        string folder = Path.Combine(_temp, "Tools", "app");
        Directory.CreateDirectory(Path.Combine(folder, "config"));
        await File.WriteAllTextAsync(Path.Combine(folder, "app.exe"), "MZ");

        var (exit, output, err) = await RunAsync(
            "adopt", folder, "--version", "1.0", "--repo", "https://git.corp.invalid/group/app", "--source", "gitlab", "--persist", "config");

        Assert.True(exit == 0, output + err);
        await WithRepositoryAsync(async repo =>
        {
            var pkg = Assert.Single(await repo.GetInstalledPackagesAsync(PackageProviderKind.Portable));
            Assert.Equal("gitlab", pkg.Source);
            Assert.Equal("config", Assert.Single(await repo.GetPersistMappingsAsync(pkg.Id)).RelativePath);
        });
    }

    [Fact]
    public async Task RollbackWithForceCloseClosesTheRunningApp()
    {
        await WithRepositoryAsync(async repo =>
        {
            using var audit = new AuditLogger(_paths, repo);
            var runtime = new PortableRuntimeService(
                _paths, repo, audit, new ArchiveExtractor(), new ShimManager(_paths, repo), new ShellLinkService(_paths), new RestartManagerService());
            foreach (string version in new[] { "1.0", "2.0" })
            {
                string archive = Path.Combine(_temp, $"app-{version}.zip");
                using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                {
                    zip.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "sleeper.exe");
                    await using var writer = new StreamWriter(zip.CreateEntry("ver.txt").Open());
                    await writer.WriteAsync(version);
                }

                Assert.True((await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
                {
                    AppId = "sleeper",
                    DisplayName = "sleeper",
                    Version = version,
                    ArchiveFilePath = archive
                })).Succeeded);
            }
        });
        string current = _paths.GetAppCurrentJunction("sleeper");
        using var running = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(current, "sleeper.exe"),
            Arguments = "/k echo ready",
            WorkingDirectory = _temp,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            await running.StandardOutput.ReadLineAsync();

            var (exit, output, err) = await RunAsync("rollback", "sleeper", "1.0", "--force-close");

            Assert.True(exit == 0, output + err);
            Assert.True(running.WaitForExit(5000));
            Assert.Equal("1.0", await File.ReadAllTextAsync(Path.Combine(current, "ver.txt")));
        }
        finally
        {
            if (!running.HasExited)
            {
                running.Kill();
            }
        }
    }

    [Fact]
    public async Task SelfUpdateWorkerRecordsItsOutcomeInTheGivenRootAndKeepsItForTheRelaunch()
    {
        string staging = Path.Combine(_temp, "staging");
        string target = Path.Combine(_temp, "install");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(staging, "a.txt"), "new");
        string marker = Path.Combine(_temp, "relaunched.txt");
        string relaunch = Path.Combine(_temp, "relaunch.cmd");
        await File.WriteAllTextAsync(relaunch, $"@echo %*> \"{marker}\"\r\n");

        var (exit, output, err) = await RunAsync("self-update-apply", "--source", staging, "--target", target, "--relaunch", relaunch);

        Assert.True(exit == 0, output + err);
        await WithRepositoryAsync(async repo =>
            Assert.Equal("self_update", Assert.Single(await repo.GetRecentAuditLogsAsync()).Operation));
        for (int i = 0; i < 100 && !(File.Exists(marker) && new FileInfo(marker).Length > 0); i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal($"--root {_root} --lang en-US", (await File.ReadAllTextAsync(marker)).Trim().Replace("\"", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void CliDeclaresLongPathSupport()
    {
        string exe = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "hangar.exe")));
        Assert.Contains("longPathAware", exe, StringComparison.Ordinal);
    }

    private static async Task ServeOnceAsync(TcpListener server, byte[] content)
    {
        using var client = await server.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync() is { Length: > 0 })
        {
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(content);
    }

    private static InstalledPackageRecord Portable(string id) => new()
    {
        Id = PackageKey.Create(PackageProviderKind.Portable, id, "github"),
        Provider = PackageProviderKind.Portable,
        PackageId = id,
        DisplayName = id,
        Source = "github",
        CurrentVersion = "1.0.0"
    };

    private async Task<string> WriteManifestAsync(string toml)
    {
        string path = Path.Combine(_temp, "hangar.toml");
        await File.WriteAllTextAsync(path, toml);
        return path;
    }

    private async Task WithRepositoryAsync(Func<HangarRepository, Task> action)
    {
        await using var db = new HangarDatabase(_paths.DatabasePath);
        await db.InitializeAsync();
        await action(new HangarRepository(db));
    }

    private Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(params string[] arguments) => RunAsync(arguments, input: null);

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string[] arguments,
        string? input = null,
        (string Name, string Value)? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(AppContext.BaseDirectory, "hangar.exe"),
            WorkingDirectory = _temp,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in (string[])[.. arguments, "--root", _root, "--lang", "en-US"])
        {
            psi.ArgumentList.Add(argument);
        }

        if (environment is { } variable)
        {
            psi.Environment[variable.Name] = variable.Value;
        }

        using var process = Process.Start(psi)!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await error);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _proxy.Dispose();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(_temp);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class RefusingProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public RefusingProxy()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = AnswerAsync();
        }

        public string Url { get; }
        public ConcurrentQueue<string> Requests { get; } = [];

        private async Task AnswerAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    Requests.Enqueue(await reader.ReadLineAsync() ?? string.Empty);
                    while (await reader.ReadLineAsync() is { Length: > 0 })
                    {
                    }

                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
                // Stopped by Dispose
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
