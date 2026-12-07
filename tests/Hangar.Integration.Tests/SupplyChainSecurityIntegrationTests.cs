using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Security;

namespace Hangar.Integration.Tests;

public sealed class SupplyChainSecurityIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-sec-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task SupplyChainPipelineAutoDiscoversChecksumsAbortsOnMismatchAndEnforcesMotwPolicy()
    {
        var paths = new HangarPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        string artifactPath = Path.Combine(_tempRoot, "ripgrep-14.1.1-x86_64-pc-windows-msvc.zip");
        byte[] content = Encoding.UTF8.GetBytes("hangar-verified-payload-content");
        await File.WriteAllBytesAsync(artifactPath, content);
        string realHash = Convert.ToHexStringLower(SHA256.HashData(content));

        string checksumsBody =
            $"0000000000000000000000000000000000000000000000000000000000000000  other-linux.tar.gz\n" +
            $"{realHash}  ripgrep-14.1.1-x86_64-pc-windows-msvc.zip\n";

        var mockHandler = new StaticTextHandler(checksumsBody);
        using var http = HangarHttpClientFactory.CreateClient(customHandler: mockHandler);

        var pipeline = new SupplyChainPipeline(
            new ChecksumVerifier(http),
            new AuthenticodeInspector(),
            new DefenderScanner(),
            audit);

        var siblingAssets = new[]
        {
            new ReleaseAsset("SHA256SUMS", "https://releases.example/SHA256SUMS")
        };

        // 1. Valid checksum, but user has NOT confirmed MOTW removal -> Passes verification, keeps Zone.Identifier ADS intact!
        var okUnconfirmed = await pipeline.VerifyArchiveAsync(new SupplyChainVerificationRequest
        {
            DownloadedFilePath = artifactPath,
            AssetName = "ripgrep-14.1.1-x86_64-pc-windows-msvc.zip",
            ComputedSha256Hex = realHash,
            SiblingReleaseAssets = siblingAssets,
            RequireChecksum = true,
            ConfirmedMotwRemoval = false
        });

        Assert.True(okUnconfirmed.Passed);
        Assert.True(okUnconfirmed.ChecksumVerified);
        Assert.Equal("SHA256SUMS", okUnconfirmed.ChecksumAssetUsed);
        Assert.False(okUnconfirmed.MotwCleared);
        Assert.True(MotwManager.HasMotw(artifactPath));

        // 2. Explicit user confirmation -> MOTW Zone.Identifier ADS is cleanly removed.
        Assert.True(pipeline.ClearMotwIfConfirmed(artifactPath, userConfirmed: true));
        Assert.False(MotwManager.HasMotw(artifactPath));

        // 3. Tampered checksum -> MUST ABORT IMMEDIATELY!
        string tamperedHash = new string('f', 64);
        var failedTampered = await pipeline.VerifyArchiveAsync(new SupplyChainVerificationRequest
        {
            DownloadedFilePath = artifactPath,
            AssetName = "ripgrep-14.1.1-x86_64-pc-windows-msvc.zip",
            ComputedSha256Hex = tamperedHash,
            SiblingReleaseAssets = siblingAssets,
            RequireChecksum = false,
            ConfirmedMotwRemoval = true
        });

        Assert.False(failedTampered.Passed);
        Assert.Contains("MISMATCH", failedTampered.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ChecksumParserSupportsGnuBsdAndBareSidecarFormats()
    {
        string hash = "a3f5c8d2e1b049678899aabbccddeeff00112233445566778899aabbccddeeff";

        Assert.Equal(hash, ChecksumVerifier.ParseExpectedSha256($"{hash} *./tool-win64.zip", "tool-win64.zip"));
        Assert.Equal(hash, ChecksumVerifier.ParseExpectedSha256($"SHA256 (tool-win64.zip) = {hash.ToUpperInvariant()}", "tool-win64.zip"));
        Assert.Equal(hash, ChecksumVerifier.ParseExpectedSha256(hash, "tool-win64.zip", allowBareSingleHash: true));
        Assert.Null(ChecksumVerifier.ParseExpectedSha256(hash, "tool-win64.zip", allowBareSingleHash: false));
    }

    [Fact]
    public void AuthenticodeInspectorDistinguishesSignedMicrosoftBinaryAndUnsignedBinary()
    {
        var inspector = new AuthenticodeInspector();

        // Check an unsigned file (freshly written temp file / non-signed PE)
        Directory.CreateDirectory(_tempRoot);
        string dummyExe = Path.Combine(_tempRoot, "unsigned.exe");
        File.WriteAllBytes(dummyExe, [0x4D, 0x5A, 0x90, 0x00]);
        var unsignedResult = inspector.InspectFile(dummyExe);
        Assert.Equal(AuthenticodeStatus.Unsigned, unsignedResult.Status);

        // Check a Microsoft-signed embedded Authenticode binary (MpCmdRun.exe if present on host).
        var defender = new DefenderScanner();
        string? mpCmdRun = defender.ResolveMpCmdRunPath();
        if (mpCmdRun is not null)
        {
            var signedResult = inspector.InspectFile(mpCmdRun);
            Assert.Equal(AuthenticodeStatus.Trusted, signedResult.Status);
            Assert.False(string.IsNullOrWhiteSpace(signedResult.PublisherName));
        }
    }

    private sealed class StaticTextHandler(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(text, Encoding.UTF8, "text/plain")
            });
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
