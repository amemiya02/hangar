using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;

namespace Hangar.App.Tests;

/// <summary>An update that waits for a running app, with the real portable provider.</summary>
public sealed class PendingUpdateTests : AppTestBase
{
    protected override bool UseRealPortableProvider => true;

    [Fact]
    public void AnUpdateThatWaitsIsShownAndFinishedAfterTheAppIsClosed() => UiThread.Run(async () =>
    {
        Release("1.0");
        await Get<IPortableReleaseProvider>().InstallAsync(new PackageInstallRequest { PackageId = "o/tool", RepoUrl = "o/tool", ConfirmedMotwRemoval = true });
        Release("2.0");
        var updates = Get<UpdatesViewModel>();
        await updates.CheckUpdatesCommand.ExecuteAsync(null);
        var installed = Get<InstalledViewModel>();

        using (var app = Process.Start(new ProcessStartInfo(Path.Combine(Paths.GetAppCurrentJunction("tool"), "tool.exe"), "/q /k echo ready")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!)
        {
            try
            {
                await app.StandardOutput.ReadLineAsync();

                await updates.UpgradeSingleCommand.ExecuteAsync(updates.Updates[0]);

                Assert.Equal("close:o/tool", Assert.Single(Dialogs.Asked));
                Assert.Contains("unpacked, but the old one stays active", updates.StatusText, StringComparison.Ordinal);
                Assert.Single(updates.Updates);
                Assert.False(app.HasExited);
                await installed.RefreshCommand.ExecuteAsync(null);
                Assert.Equal(PackageInstallStatus.PendingSwap, installed.FilteredPackages.Single().Status);
                Assert.Equal("1.0", ActiveVersion());
            }
            finally
            {
                app.Kill();
                await app.WaitForExitAsync();
            }
        }

        await installed.FinishUpdateCommand.ExecuteAsync(installed.FilteredPackages.Single());

        Assert.Equal("2.0", ActiveVersion());
        Assert.Equal(PackageInstallStatus.Installed, installed.FilteredPackages.Single().Status);
        Assert.Empty(updates.Updates);
    });

    private string ActiveVersion() => File.ReadAllText(Path.Combine(Paths.GetAppCurrentJunction("tool"), "ver.txt"));

    private void Release(string version)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "tool.exe", CompressionLevel.Fastest);
            using var text = zip.CreateEntry("ver.txt").Open();
            text.Write(Encoding.ASCII.GetBytes(version));
        }

        byte[] archive = buffer.ToArray();
        byte[] release = JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = "v" + version,
            assets = new[] { new { name = "tool-win64.zip", browser_download_url = $"https://github.com/o/tool/releases/download/v{version}/tool-win64.zip" } }
        });
        Http.Respond = request => request.RequestUri!.AbsolutePath switch
        {
            string path when path.EndsWith("/releases/latest", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(release) },
            string path when path.EndsWith(".zip", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }
}
