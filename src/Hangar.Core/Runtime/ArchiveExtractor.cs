using System.Formats.Tar;
using System.IO.Compression;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using SharpCompress.Archives;
using SharpCompress.Compressors.Xz;

namespace Hangar.Core.Runtime;

public sealed record ExtractionResult(
    string DestinationDirectory,
    bool StrippedRoot,
    string? DetectedRootDirectory,
    int ExtractedFilesCount,
    IReadOnlyList<string> ExtractedExecutables,
    string EngineUsed);

/// <summary>
/// Deterministic archive extractor supporting .zip, .7z, .tar.gz/.tgz, .tar.xz/.txz,
/// and standalone .exe payloads using System.IO.Compression, native 7z.dll bindings,
/// and SharpCompress fallback with mandatory single-root stripping & Zip-Slip defense.
/// </summary>
public sealed class ArchiveExtractor(string? explicitSevenZipDllPath = null)
{
    public async Task<ExtractionResult> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        bool? stripRootOverride = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        string fullArchive = Path.GetFullPath(archivePath);
        string fullDest = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDest);

        string lower = fullArchive.ToLowerInvariant();
        progress?.Report(new OperationProgress("extract", $"Inspecting {Path.GetFileName(fullArchive)}..."));

        if (lower.EndsWith(".exe", StringComparison.Ordinal))
        {
            string targetExe = SingleRootPathStripper.ResolveSafeDestinationPath(fullDest, Path.GetFileName(fullArchive));
            await CopyFileAsync(fullArchive, targetExe, cancellationToken);
            return new ExtractionResult(fullDest, false, null, 1, [targetExe], "standalone-exe");
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            return await ExtractZipAsync(fullArchive, fullDest, stripRootOverride, progress, cancellationToken);
        }

        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            return await ExtractTarStreamAsync(
                fullArchive,
                fullDest,
                s => new GZipStream(s, CompressionMode.Decompress, leaveOpen: false),
                stripRootOverride,
                "system-tar-gz",
                progress,
                cancellationToken);
        }

        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            return await ExtractTarStreamAsync(
                fullArchive,
                fullDest,
                s => new XZStream(s),
                stripRootOverride,
                "sharpcompress-tar-xz",
                progress,
                cancellationToken);
        }

        if (lower.EndsWith(".7z", StringComparison.Ordinal))
        {
            return await ExtractSevenZipAsync(fullArchive, fullDest, stripRootOverride, progress, cancellationToken);
        }

        throw new NotSupportedException($"Unsupported archive format: '{Path.GetFileName(fullArchive)}'.");
    }

    private static async Task<ExtractionResult> ExtractZipAsync(
        string archivePath,
        string destinationDirectory,
        bool? stripRootOverride,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        var plan = SingleRootPathStripper.BuildExtractionPlan(
            zip.Entries.Select(e => e.FullName),
            stripRootOverride);

        int extracted = 0;
        var executables = new List<string>();
        var throttled = new PercentageReporter(progress);
        int index = 0;

        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;

            if (!plan.EntryTargetMap.TryGetValue(entry.FullName, out string? relTarget))
            {
                continue;
            }

            string targetPath = SingleRootPathStripper.ResolveSafeDestinationPath(destinationDirectory, relTarget);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await using (var entryStream = await entry.OpenAsync(cancellationToken))
            await using (var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await entryStream.CopyToAsync(outStream, cancellationToken);
            }

            extracted++;
            if (targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                executables.Add(targetPath);
            }

            throttled.Report($"Extracting {relTarget}", (double)index / zip.Entries.Count * 100.0);
        }

        throttled.Complete(extracted);
        return new ExtractionResult(
            destinationDirectory,
            plan.ShouldStripRoot,
            plan.DetectedRootDirectory,
            extracted,
            executables,
            "system-zip");
    }

    private static async Task<ExtractionResult> ExtractTarStreamAsync(
        string archivePath,
        string destinationDirectory,
        Func<Stream, Stream> decompressFactory,
        bool? stripRootOverride,
        string engineName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Each pass decompresses the whole archive, so each one accounts for half of the reported percentage.
        var throttled = new PercentageReporter(progress);

        // Pass 1: inspect all entry names for deterministic single-root stripping & Zip-Slip validation.
        var rawNames = new List<string>();
        await using (var rawStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        using (var decomp = decompressFactory(rawStream))
        await using (var reader = new TarReader(decomp, leaveOpen: false))
        {
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                string name = entry.EntryType == TarEntryType.Directory && !entry.Name.EndsWith('/')
                    ? entry.Name + "/"
                    : entry.Name;
                rawNames.Add(name);
                double inspected = (double)rawStream.Position / rawStream.Length * 50.0;
                throttled.Report($"Inspecting {Path.GetFileName(archivePath)} ({(int)inspected}%)...", inspected);
            }
        }

        var plan = SingleRootPathStripper.BuildExtractionPlan(rawNames, stripRootOverride);

        // Pass 2: stream entries safely into destinationDirectory.
        int extracted = 0;
        var executables = new List<string>();

        await using (var rawStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        using (var decomp = decompressFactory(rawStream))
        await using (var reader = new TarReader(decomp, leaveOpen: false))
        {
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = entry.EntryType == TarEntryType.Directory && !entry.Name.EndsWith('/')
                    ? entry.Name + "/"
                    : entry.Name;

                if (!plan.EntryTargetMap.TryGetValue(key, out string? relTarget))
                {
                    continue;
                }

                string targetPath = SingleRootPathStripper.ResolveSafeDestinationPath(destinationDirectory, relTarget);
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                // Refuse symlinks/hardlinks inside untrusted tarballs to prevent link-escape attacks.
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                {
                    continue;
                }

                if (entry.DataStream is null)
                {
                    continue;
                }

                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                await using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                await entry.DataStream.CopyToAsync(outStream, cancellationToken);
                extracted++;

                if (targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    executables.Add(targetPath);
                }

                throttled.Report($"Extracting {relTarget}", 50.0 + ((double)rawStream.Position / rawStream.Length * 50.0));
            }
        }

        throttled.Complete(extracted);
        return new ExtractionResult(
            destinationDirectory,
            plan.ShouldStripRoot,
            plan.DetectedRootDirectory,
            extracted,
            executables,
            engineName);
    }

    private Task<ExtractionResult> ExtractSevenZipAsync(
        string archivePath,
        string destinationDirectory,
        bool? stripRootOverride,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            // Prefer native 7z.dll COM bindings when available; fall back to managed SharpCompress otherwise.
            using var native7z = SevenZipNativeBindings.TryLoad(explicitSevenZipDllPath);
            if (native7z is not null && SevenZipNativeBindings.TryGetFormatClsid(archivePath, out Guid clsid))
            {
                var result = TryExtractWithNativeSevenZip(native7z, clsid, archivePath, destinationDirectory, stripRootOverride, progress, cancellationToken);
                if (result is not null)
                {
                    return result;
                }
            }

            return ExtractWithSharpCompress(archivePath, destinationDirectory, stripRootOverride, progress, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// Returns null when 7z.dll cannot handle the archive and throws <see cref="InvalidDataException"/> when it finds
    /// damaged data. Neither case leaves partial files behind.
    /// </summary>
    private static ExtractionResult? TryExtractWithNativeSevenZip(
        SevenZipNativeBindings native7z,
        Guid clsid,
        string archivePath,
        string destinationDirectory,
        bool? stripRootOverride,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SevenZipNativeBindings.SevenZipEntryInfo> entries;
        try
        {
            entries = native7z.ListEntries(archivePath, clsid);
        }
        catch (Exception ex)
        {
            ReportNativeFailure(progress, ex);
            return null;
        }

        var rawPaths = entries.Select(e => e.IsDirectory && !e.Path.EndsWith('/') ? e.Path + "/" : e.Path);
        var plan = SingleRootPathStripper.BuildExtractionPlan(rawPaths, stripRootOverride);

        var fileMap = new Dictionary<uint, string>();
        var executables = new List<string>();

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = entry.IsDirectory && !entry.Path.EndsWith('/') ? entry.Path + "/" : entry.Path;
            if (!plan.EntryTargetMap.TryGetValue(key, out string? relTarget))
            {
                continue;
            }

            string targetPath = SingleRootPathStripper.ResolveSafeDestinationPath(destinationDirectory, relTarget);
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(targetPath);
            }
            else
            {
                fileMap[entry.Index] = targetPath;
                if (targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    executables.Add(targetPath);
                }
            }
        }

        var throttled = new PercentageReporter(progress);
        try
        {
            native7z.ExtractMapped(
                archivePath,
                clsid,
                fileMap,
                percentage => throttled.Report($"Extracting {fileMap.Count} files via native 7z.dll ({(int)percentage}%)...", percentage),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (string partialFile in fileMap.Values.Where(File.Exists))
            {
                File.Delete(partialFile);
            }

            // SharpCompress does not verify the checksums of .7z entries, so it would accept the damaged files.
            if (ex is InvalidDataException)
            {
                throw;
            }

            ReportNativeFailure(progress, ex);
            return null;
        }

        throttled.Complete(fileMap.Count);
        return new ExtractionResult(
            destinationDirectory,
            plan.ShouldStripRoot,
            plan.DetectedRootDirectory,
            fileMap.Count,
            executables,
            "native-7z-dll");
    }

    private static void ReportNativeFailure(IProgress<OperationProgress>? progress, Exception ex) =>
        progress?.Report(new OperationProgress("extract", $"{ex.Message} Using the built-in extractor instead."));

    private static ExtractionResult ExtractWithSharpCompress(
        string archivePath,
        string destinationDirectory,
        bool? stripRootOverride,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var archive = ArchiveFactory.Open(archivePath);
        var archiveEntries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Key)).ToList();
        var rawEntries = archiveEntries.Select(e => e.IsDirectory && !e.Key!.EndsWith('/') ? e.Key + "/" : e.Key!);

        var plan = SingleRootPathStripper.BuildExtractionPlan(rawEntries, stripRootOverride);
        int extracted = 0;
        int index = 0;
        var executables = new List<string>();
        var throttled = new PercentageReporter(progress);

        foreach (var entry in archiveEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;

            string key = entry.IsDirectory && !entry.Key!.EndsWith('/') ? entry.Key + "/" : entry.Key!;
            if (!plan.EntryTargetMap.TryGetValue(key, out string? relTarget))
            {
                continue;
            }

            string targetPath = SingleRootPathStripper.ResolveSafeDestinationPath(destinationDirectory, relTarget);
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using (var entryStream = entry.OpenEntryStream())
            using (var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                entryStream.CopyTo(outStream);
            }

            extracted++;
            if (targetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                executables.Add(targetPath);
            }

            throttled.Report($"Extracting {relTarget}", (double)index / archiveEntries.Count * 100.0);
        }

        throttled.Complete(extracted);
        return new ExtractionResult(
            destinationDirectory,
            plan.ShouldStripRoot,
            plan.DetectedRootDirectory,
            extracted,
            executables,
            "sharpcompress-7z");
    }

    /// <summary>Forwards a report only when the whole percentage advances, so an archive causes about 100 reports at most.</summary>
    private sealed class PercentageReporter(IProgress<OperationProgress>? progress)
    {
        private int _lastPercentage = -1;

        public void Report(string message, double percentage)
        {
            int whole = Math.Min((int)percentage, 99);
            if (whole > _lastPercentage)
            {
                _lastPercentage = whole;
                progress?.Report(new OperationProgress("extract", message, whole));
            }
        }

        public void Complete(int fileCount) =>
            progress?.Report(new OperationProgress("extract", $"Extracted {fileCount} files", 100.0));
    }

    private static async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        string? parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await src.CopyToAsync(dst, cancellationToken);
    }
}
