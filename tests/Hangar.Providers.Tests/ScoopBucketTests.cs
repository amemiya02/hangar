using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Hangar.Providers.Scoop;

namespace Hangar.Providers.Tests;

public sealed class ScoopBucketTests : ProviderTestBase
{
    [Fact]
    public async Task SearchRanksNamesFirstAcrossAllBuckets()
    {
        for (int i = 0; i < 40; i++)
        {
            Write("extras", $"a{i:D2}", $$"""{ "version": "1", "homepage": "https://github.com/x/a{{i:D2}}", "url": "https://github.com/x/a.zip" }""");
        }

        Write("extras", "lazygit", """{ "version": "1" }""");
        Write("extras", "git-lfs", """{ "version": "1" }""");
        Write("main", "git", """{ "version": "1" }""");
        Write("main", "tig", """{ "version": "1", "description": "Text interface for Git" }""");
        Write("main", "zz", """{ "version": "1", "bin": [["bin\\zz.exe", "gitzz"]] }""");
        Write("main", "zy", """{ "version": "1", "architecture": { "64bit": { "bin": "gitzy.exe" } } }""");
        Write("main", "zx", """{ "version": "1", "shortcuts": [["x.exe", "Git Browser"]] }""");

        Assert.Equal(["git", "git-lfs", "lazygit", "tig", "zx", "zy", "zz"], await SearchAsync("git", 20));
        Assert.Equal(["git", "git-lfs"], await SearchAsync("git", 2));
        Assert.Equal(["a07"], await SearchAsync("A07", 5));
    }

    [Fact]
    public async Task EmptyQueryListsManifests()
    {
        Write("main", "b", """{ "version": "1" }""");
        Write("main", "a", """{ "version": "1" }""");

        Assert.Equal(["a", "b"], await SearchAsync(" ", 10));
        Assert.Equal(["a"], await SearchAsync("", 1));
    }

    [Fact]
    public async Task SyncBringsNewManifestsFromTheBucketRemoteAndNamesFailedBuckets()
    {
        string remote = Path.Combine(TempRoot, "remote.git");
        string author = Path.Combine(TempRoot, "author");
        string bucket = Path.Combine(ScoopRoot, "buckets", "main");
        Git(TempRoot, "init", "--quiet", "--bare", "--initial-branch=main", remote);
        Git(TempRoot, "clone", "--quiet", remote, author);
        Commit(author, "1.0");
        Git(TempRoot, "clone", "--quiet", "--branch", "main", remote, bucket);
        Directory.CreateDirectory(Path.Combine(ScoopRoot, "buckets", "local-only"));
        var provider = CreateScoop();
        Commit(author, "1.1");

        var outcome = await provider.SyncBucketsViaGitAsync();

        Assert.True(outcome["main"]);
        Assert.False(outcome["local-only"]);
        Assert.Equal("1.1", Assert.Single(await provider.SearchAsync("app")).LatestVersion);
    }

    [Fact]
    public async Task CancellingASyncStopsGitAndIsNotReportedAsAFailedBucket()
    {
        // A server that accepts the connection and never answers keeps `git fetch`, a child of `git pull`, busy.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string bucket = Path.Combine(ScoopRoot, "buckets", "main");
        Git(TempRoot, "init", "--quiet", "--initial-branch=main", bucket);
        Git(bucket, "remote", "add", "origin", $"git://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/bucket");

        using var cts = new CancellationTokenSource();
        var sync = CreateScoop().SyncBucketsViaGitAsync(cts.Token);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var git = await server.AcceptTcpClientAsync(limit.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
        await AssertClosedAsync(git, limit.Token);
    }

    private static async Task AssertClosedAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            byte[] buffer = new byte[256];
            while (await client.GetStream().ReadAsync(buffer, cancellationToken) > 0)
            {
            }
        }
        catch (IOException)
        {
            // A killed process resets the connection.
        }
    }

    private async Task<IEnumerable<string>> SearchAsync(string query, int limit) =>
        (await Buckets.SearchManifestsAsync(query, limit)).Select(e => e.Name).ToList();

    private void Write(string bucket, string name, string json)
    {
        string dir = Path.Combine(ScoopRoot, "buckets", bucket, "bucket");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".json"), json);
    }

    private static void Commit(string clone, string version)
    {
        Directory.CreateDirectory(Path.Combine(clone, "bucket"));
        File.WriteAllText(Path.Combine(clone, "bucket", "app.json"), $$"""{ "version": "{{version}}" }""");
        Git(clone, "add", ".");
        Git(clone, "-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "--no-verify", "-m", version);
        Git(clone, "push", "--quiet", "origin", "HEAD:main");
    }

    private static void Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {error}");
    }
}
