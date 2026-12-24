using System.Formats.Tar;
using System.IO.Compression;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class ExtractionProgressTests : IDisposable
{
    private const int FileCount = 5000;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-extract-progress-{Guid.NewGuid():N}");

    public ExtractionProgressTests() => Directory.CreateDirectory(_tempRoot);

    [Fact]
    public async Task ZipWithThousandsOfFilesReportsABoundedNumberOfTimes()
    {
        string archive = Path.Combine(_tempRoot, "many.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            for (int i = 0; i < FileCount; i++)
            {
                using var stream = zip.CreateEntry($"d/{i}.txt", CompressionLevel.NoCompression).Open();
                stream.WriteByte((byte)i);
            }
        }

        await AssertProgressAsync(archive);
    }

    [Fact]
    public async Task TarGzReportsPercentageABoundedNumberOfTimes()
    {
        string archive = Path.Combine(_tempRoot, "many.tar.gz");
        await using (var gzip = new GZipStream(File.Create(archive), CompressionLevel.Fastest))
        await using (var tar = new TarWriter(gzip))
        {
            for (int i = 0; i < FileCount; i++)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, $"d/{i}.txt") { DataStream = new MemoryStream([(byte)i]) };
                await tar.WriteEntryAsync(entry);
            }
        }

        await AssertProgressAsync(archive);
    }

    private async Task AssertProgressAsync(string archive)
    {
        var progress = new RecordingProgress();
        var result = await new ArchiveExtractor().ExtractAsync(archive, Path.Combine(_tempRoot, "out"), progress: progress);

        Assert.Equal(FileCount, result.ExtractedFilesCount);
        progress.AssertThrottledAndComplete();
    }

    public void Dispose()
    {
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
