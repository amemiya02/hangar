using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Hangar.Integration.Tests;

public sealed class CliEndToEndTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-cli-e2e-{Guid.NewGuid():N}");

    [Fact]
    public async Task CliDoctorExportDiffVerifyAndTokenWorkflowsSucceedEndToEnd()
    {
        Directory.CreateDirectory(_tempRoot);
        string cliExe = LocateCliExecutable();

        // 1. hangar doctor --root <temp> --lang en-US
        var (docExit, docOut, docErr) = await RunCliAsync(cliExe, ["doctor", "--root", _tempRoot, "--lang", "en-US"]);
        Assert.Equal(0, docExit);
        Assert.Equal(string.Empty, docErr);
        Assert.Contains("SQLite DB (WAL):", docOut, StringComparison.Ordinal);
        Assert.Contains("Provider WinGet", docOut, StringComparison.Ordinal);
        Assert.Contains("Provider Portable", docOut, StringComparison.Ordinal);

        // 2. hangar export -> hangar diff (converged empty DB round-trip)
        string manifestPath = Path.Combine(_tempRoot, "machine.toml");
        var (expExit, _, _) = await RunCliAsync(cliExe, ["export", "--root", _tempRoot, "--lang", "en-US", "--db-only", "--output", manifestPath]);
        Assert.Equal(0, expExit);
        Assert.True(File.Exists(manifestPath));

        var (diffExit, diffOut, _) = await RunCliAsync(cliExe, ["diff", "--root", _tempRoot, "--lang", "en-US", "--db-only", manifestPath]);
        Assert.Equal(0, diffExit);
        Assert.Contains("converged", diffOut, StringComparison.OrdinalIgnoreCase);

        // 3. hangar verify (SHA-256 match returns 0, mismatch returns 2)
        string sampleFile = Path.Combine(_tempRoot, "sample.bin");
        byte[] bytes = Encoding.UTF8.GetBytes("hangar-e2e-payload");
        await File.WriteAllBytesAsync(sampleFile, bytes);
        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(bytes));

        var (vOkExit, vOkOut, _) = await RunCliAsync(cliExe, ["verify", "--root", _tempRoot, "--lang", "en-US", sampleFile, "--sha256", expectedHash]);
        Assert.Equal(0, vOkExit);
        Assert.Contains("MATCH", vOkOut, StringComparison.Ordinal);

        var (vBadExit, vBadOut, _) = await RunCliAsync(cliExe, ["verify", "--root", _tempRoot, "--lang", "en-US", sampleFile, "--sha256", new string('0', 64)]);
        Assert.Equal(2, vBadExit);
        Assert.Contains("MISMATCH", vBadOut, StringComparison.Ordinal);

        // 4. hangar token set / status / delete against Windows Credential Manager
        string testHost = $"cli-e2e-{Guid.NewGuid():N}.local";
        try
        {
            var (setExit, _, _) = await RunCliAsync(cliExe, ["token", "set", testHost, "--lang", "en-US", "--value", "secret-e2e-pat"]);
            Assert.Equal(0, setExit);

            var (stExit, stOut, _) = await RunCliAsync(cliExe, ["token", "status", testHost, "--lang", "en-US"]);
            Assert.Equal(0, stExit);
            Assert.Contains("Configured", stOut, StringComparison.Ordinal);
        }
        finally
        {
            var (delExit, _, _) = await RunCliAsync(cliExe, ["token", "delete", testHost, "--lang", "en-US"]);
            Assert.Equal(0, delExit);
        }
    }

    [Fact]
    public async Task CliSupportsChineseLocalizationAndPersistsLanguagePreference()
    {
        Directory.CreateDirectory(_tempRoot);
        string cliExe = LocateCliExecutable();

        // Persist zh-CN in SQLite
        var (setExit, setOut, setErr) = await RunCliAsync(cliExe, ["lang", "zh-CN", "--root", _tempRoot]);
        Assert.Equal(0, setExit);
        Assert.Equal(string.Empty, setErr);
        Assert.Contains("已保存语言设置：zh-CN", setOut, StringComparison.Ordinal);

        // Subsequent invocation without --lang uses persisted zh-CN setting
        var (docZhExit, docZhOut, _) = await RunCliAsync(cliExe, ["doctor", "--root", _tempRoot]);
        Assert.Equal(0, docZhExit);
        Assert.Contains("SQLite 数据库：", docZhOut, StringComparison.Ordinal);
        Assert.Contains("软件源 WinGet", docZhOut, StringComparison.Ordinal);
        Assert.Contains("软件源 Portable", docZhOut, StringComparison.Ordinal);

        // Explicit --lang en-US overrides persisted zh-CN for that invocation
        var (docEnExit, docEnOut, _) = await RunCliAsync(cliExe, ["doctor", "--root", _tempRoot, "--lang", "en-US"]);
        Assert.Equal(0, docEnExit);
        Assert.Contains("SQLite DB (WAL):", docEnOut, StringComparison.Ordinal);

        // Invalid language fails cleanly with exit code 1
        var (badExit, _, badErr) = await RunCliAsync(cliExe, ["lang", "invalid-lang", "--root", _tempRoot]);
        Assert.Equal(1, badExit);
        Assert.Contains("不支持的语言", badErr, StringComparison.Ordinal);
    }

    private static string LocateCliExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        string candidateExe = Path.Combine(baseDir, "hangar.exe");
        if (File.Exists(candidateExe))
        {
            return candidateExe;
        }

        throw new FileNotFoundException($"Could not locate hangar.exe in '{baseDir}'.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string exePath, IEnumerable<string> arguments)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        foreach (string arg in arguments)
        {
            proc.StartInfo.ArgumentList.Add(arg);
        }

        proc.Start();
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        return (proc.ExitCode, await outTask, await errTask);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort
        }
    }
}
