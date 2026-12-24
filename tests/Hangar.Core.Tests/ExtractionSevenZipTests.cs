using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class ExtractionSevenZipTests : IDisposable
{
    private static readonly string InstalledSevenZipDll = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.dll");

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-7z-test-{Guid.NewGuid():N}");
    private string MissingDll => Path.Combine(_tempRoot, "missing", "7z.dll");

    public ExtractionSevenZipTests() => Directory.CreateDirectory(_tempRoot);

    [Fact]
    public void NativeCallbackInterfacesReturnRawHresultsAndPropVariantHasItsNativeSize()
    {
        var comInterfaces = typeof(SevenZipNativeBindings).GetNestedTypes(BindingFlags.NonPublic)
            .Where(t => t.IsInterface && t.IsImport)
            .ToList();
        Assert.Equal(5, comInterfaces.Count);

        string[] translated = comInterfaces
            .SelectMany(t => t.GetMethods())
            .Where(m => m.ReturnType == typeof(int) && !m.MethodImplementationFlags.HasFlag(MethodImplAttributes.PreserveSig))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToArray();
        Assert.Empty(translated);

        var propVariant = typeof(SevenZipNativeBindings).GetNestedType("PropVariant", BindingFlags.NonPublic)!;
        Assert.Equal(24, Marshal.SizeOf(propVariant));
    }

    [Fact]
    public async Task NativeEngineExtractsSolidArchiveByteForByteEveryTime()
    {
        if (!File.Exists(InstalledSevenZipDll))
        {
            return; // Needs an installed 7-Zip; the managed engine is covered below.
        }

        string archive = WriteFixture();
        for (int i = 0; i < 50; i++)
        {
            string dest = Path.Combine(_tempRoot, $"native-{i}");
            var result = await new ArchiveExtractor(InstalledSevenZipDll).ExtractAsync(archive, dest);

            Assert.Equal("native-7z-dll", result.EngineUsed);
            AssertFixtureContents(result, dest);
        }
    }

    [Fact]
    public async Task ManagedEngineExtractsSolidArchiveByteForByte()
    {
        string dest = Path.Combine(_tempRoot, "managed");
        var result = await new ArchiveExtractor(MissingDll).ExtractAsync(WriteFixture(), dest);

        Assert.Equal("sharpcompress-7z", result.EngineUsed);
        AssertFixtureContents(result, dest);
    }

    [Fact]
    public async Task FallsBackToManagedEngineWhenNativeEngineRejectsTheArchive()
    {
        // A zip with a .7z name: 7z.dll refuses it as 7z, SharpCompress detects the real format.
        string archive = Path.Combine(_tempRoot, "really-a-zip.7z");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "a.txt", "b/c.txt" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        }

        string dest = Path.Combine(_tempRoot, "fallback");
        var result = await new ArchiveExtractor().ExtractAsync(archive, dest);

        Assert.Equal("sharpcompress-7z", result.EngineUsed);
        Assert.Equal(2, result.ExtractedFilesCount);
        Assert.Equal("b/c.txt", await File.ReadAllTextAsync(Path.Combine(dest, "b", "c.txt")));
    }

    [Theory]
    [InlineData(StoredArchiveBase64, 40)] // Inside a.txt, stored without compression.
    [InlineData(StoredArchiveBase64, 50)] // Inside tool.exe; a.txt before it is intact.
    [InlineData(SolidArchiveBase64, 100)] // Inside the LZMA stream shared by all files.
    [InlineData(SolidArchiveBase64, 500)]
    public async Task DamagedArchiveIsRefusedInsteadOfHandedToTheManagedEngine(string archiveBase64, int damagedOffset)
    {
        if (!File.Exists(InstalledSevenZipDll))
        {
            return;
        }

        string archive = WriteDamagedArchive("damaged.7z", archiveBase64, damagedOffset);
        string dest = Path.Combine(_tempRoot, "damaged");
        var progress = new RecordingProgress();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ArchiveExtractor(InstalledSevenZipDll).ExtractAsync(archive, dest, progress: progress));

        Assert.Contains("damaged.7z", error.Message);
        Assert.Contains("is damaged", error.Message);
        Assert.Empty(Directory.GetFiles(dest, "*", SearchOption.AllDirectories));
        Assert.DoesNotContain(progress.Reports, r => r.Message.Contains("built-in extractor") || r.Percentage >= 100.0);
    }

    [Fact]
    public async Task NoSingleDamagedByteEverYieldsWrongFilesWithSevenZipInstalled()
    {
        if (!File.Exists(InstalledSevenZipDll))
        {
            return;
        }

        var accepted = new List<int>();
        int length = Convert.FromBase64String(StoredArchiveBase64).Length;
        for (int offset = 0; offset < length; offset++)
        {
            string archive = WriteDamagedArchive($"damaged-{offset}.7z", StoredArchiveBase64, offset);
            string dest = Path.Combine(_tempRoot, $"sweep-{offset}");
            try
            {
                await new ArchiveExtractor(InstalledSevenZipDll).ExtractAsync(archive, dest);
            }
            catch (Exception)
            {
                continue; // Refusing the archive is always safe.
            }

            if (Directory.GetFiles(dest).Length != 2
                || await File.ReadAllTextAsync(Path.Combine(dest, "a.txt")) != "hello stored\n"
                || await File.ReadAllTextAsync(Path.Combine(dest, "tool.exe")) != "MZ stored tool")
            {
                accepted.Add(offset);
            }
        }

        Assert.Empty(accepted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsPercentageAndHonoursCancellation(bool native)
    {
        if (native && !File.Exists(InstalledSevenZipDll))
        {
            return;
        }

        string archive = WriteFixture();
        var extractor = new ArchiveExtractor(native ? InstalledSevenZipDll : MissingDll);

        var progress = new RecordingProgress();
        await extractor.ExtractAsync(archive, Path.Combine(_tempRoot, "progress"), progress: progress);
        progress.AssertThrottledAndComplete();

        using var cts = new CancellationTokenSource();
        var cancelling = new RecordingProgress(p =>
        {
            if (p.Percentage is not null)
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            extractor.ExtractAsync(archive, Path.Combine(_tempRoot, "cancelled"), progress: cancelling, cancellationToken: cts.Token));
    }

    private static void AssertFixtureContents(ExtractionResult result, string dest)
    {
        Assert.True(result.StrippedRoot);
        Assert.Equal(204, result.ExtractedFilesCount);
        Assert.Equal([Path.Combine(dest, "bin", "tool.exe")], result.ExtractedExecutables);
        Assert.True(Directory.Exists(Path.Combine(dest, "emptydir")));

        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(dest, "readme.txt")));
        Assert.Equal(0, new FileInfo(Path.Combine(dest, "empty.txt")).Length);
        Assert.Equal(Pattern(3000, 7), File.ReadAllBytes(Path.Combine(dest, "bin", "tool.exe")));
        Assert.Equal(Pattern(200_000, 253), File.ReadAllBytes(Path.Combine(dest, "data", "big.bin")));
        for (int i = 0; i < 200; i++)
        {
            Assert.Equal($"file {i}", File.ReadAllText(Path.Combine(dest, "many", $"f{i:D3}.txt")));
        }
    }

    private static byte[] Pattern(int length, int modulus) =>
        Enumerable.Range(0, length).Select(i => (byte)(i % modulus)).ToArray();

    private string WriteFixture()
    {
        string path = Path.Combine(_tempRoot, "fixture.7z");
        File.WriteAllBytes(path, Convert.FromBase64String(SolidArchiveBase64));
        return path;
    }

    private string WriteDamagedArchive(string fileName, string archiveBase64, int offset)
    {
        byte[] bytes = Convert.FromBase64String(archiveBase64);
        bytes[offset] ^= 0x01;
        string path = Path.Combine(_tempRoot, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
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

    // a.txt ("hello stored\n"), tool.exe ("MZ stored tool"). Created with: 7z a -t7z -mx=0 -mhc=off -mtm=off -mtc=off -mta=off
    private const string StoredArchiveBase64 =
        "N3q8ryccAARmHdlFGwAAAAAAAABeAAAAAAAAAOaZYHloZWxsbyBzdG9yZWQKTVogc3RvcmVkIHRvb2wBBAYAAgkNDgAHCwIAAQEAAQEADA0OAAgKARfb8ziNXUxzAAAFAhkFAAAAAAARHwBhAC4AdAB4AHQAAAB0AG8AbwBsAC4AZQB4AGUAAAAZABUKAQAgAAAAIAAAAAAA";

    // pkg-1.0/: readme.txt, empty.txt, emptydir/, bin/tool.exe (3000 bytes, i % 7), data/big.bin (200000 bytes, i % 253),
    // many/f000..f199.txt ("file <i>"). Created with: 7z a -t7z -ms=on -mtm=off -mx=9
    private const string SolidArchiveBase64 =
        """
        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
        BwsBAAEjAwEBBV0AMAAADKsKCgF8Xq0TAAA=
        """;
}

internal sealed class RecordingProgress(Action<OperationProgress>? onReport = null) : IProgress<OperationProgress>
{
    public List<OperationProgress> Reports { get; } = [];

    public void Report(OperationProgress value)
    {
        Reports.Add(value);
        onReport?.Invoke(value);
    }

    public void AssertThrottledAndComplete()
    {
        var percentages = Reports.Where(r => r.Percentage is not null).Select(r => r.Percentage!.Value).ToList();
        Assert.InRange(Reports.Count, 2, 200);
        Assert.Equal(percentages.Order(), percentages);
        Assert.Equal(100.0, percentages.LastOrDefault());
        Assert.Single(percentages, p => p >= 100.0);
    }
}
