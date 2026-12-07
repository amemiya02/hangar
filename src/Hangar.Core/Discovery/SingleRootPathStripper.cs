namespace Hangar.Core.Discovery;

public sealed record ArchivePathPlan(
    bool ShouldStripRoot,
    string? DetectedRootDirectory,
    IReadOnlyDictionary<string, string> EntryTargetMap);

/// <summary>
/// Analyzes archive entry trees prior to extraction to:
/// 1. Detect and strip single top-level root folders deterministically (e.g. "app-v1.2.3-win64/").
/// 2. Enforce strict Zip-Slip and Windows ADS/path-traversal validation on every entry.
/// </summary>
public static class SingleRootPathStripper
{
    public static ArchivePathPlan BuildExtractionPlan(
        IEnumerable<string> rawEntryPaths,
        bool? stripRootOverride = null)
    {
        ArgumentNullException.ThrowIfNull(rawEntryPaths);

        var normalizedEntries = new List<(string Raw, string[] Segments, bool IsDirectory)>();
        foreach (string raw in rawEntryPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            bool isDirectory = raw.EndsWith('/') || raw.EndsWith('\\');
            var segments = NormalizeAndValidateSegments(raw);
            if (segments.Length == 0)
            {
                continue;
            }

            if (IsJunkEntry(segments))
            {
                continue;
            }

            normalizedEntries.Add((raw, segments, isDirectory));
        }

        string? detectedRoot = DetectSingleRootDirectory(normalizedEntries);
        bool shouldStrip = stripRootOverride ?? (detectedRoot is not null);

        // Only strip when a single root actually exists; if stripRootOverride is true
        // on a flat archive (no single root), never corrupt filenames by slicing them.
        bool effectiveStrip = shouldStrip && detectedRoot is not null;

        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (raw, segments, isDirectory) in normalizedEntries)
        {
            string[] targetSegments = effectiveStrip ? segments[1..] : segments;
            if (targetSegments.Length == 0)
            {
                // The stripped root folder marker itself.
                continue;
            }

            string relativeTarget = string.Join(Path.DirectorySeparatorChar, targetSegments);
            if (isDirectory && !relativeTarget.EndsWith(Path.DirectorySeparatorChar))
            {
                relativeTarget += Path.DirectorySeparatorChar;
            }

            mapping[raw] = relativeTarget;
        }

        return new ArchivePathPlan(effectiveStrip, detectedRoot, mapping);
    }

    /// <summary>
    /// Resolves and verifies that a relative target path remains strictly inside destinationRoot.
    /// </summary>
    public static string ResolveSafeDestinationPath(string destinationRoot, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        string fullRoot = Path.GetFullPath(destinationRoot);
        string rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(candidate, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Archive entry '{relativePath}' escapes extraction root '{fullRoot}'.");
        }

        return candidate;
    }

    private static string? DetectSingleRootDirectory(
        List<(string Raw, string[] Segments, bool IsDirectory)> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        string? candidateRoot = null;
        bool hasChildUnderRoot = false;

        foreach (var (_, segments, isDirectory) in entries)
        {
            // A root-level file (e.g., "tool.exe" with 1 segment and not a directory) disqualifies single-root stripping.
            if (segments.Length == 1 && !isDirectory)
            {
                return null;
            }

            if (candidateRoot is null)
            {
                candidateRoot = segments[0];
            }
            else if (!string.Equals(candidateRoot, segments[0], StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (segments.Length > 1)
            {
                hasChildUnderRoot = true;
            }
        }

        return hasChildUnderRoot ? candidateRoot : null;
    }

    private static string[] NormalizeAndValidateSegments(string rawEntry)
    {
        if (rawEntry.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Archive entry '{rawEntry}' contains NUL byte.");
        }

        string unified = rawEntry.Replace('\\', '/');

        // Reject absolute roots, UNC paths, and drive-qualified paths.
        if (unified.StartsWith('/') || unified.StartsWith("//", StringComparison.Ordinal) ||
            (unified.Length >= 2 && unified[1] == ':'))
        {
            throw new InvalidOperationException($"Archive entry '{rawEntry}' uses an absolute or drive-rooted path.");
        }

        string[] rawParts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(rawParts.Length);

        foreach (string part in rawParts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                throw new InvalidOperationException($"Archive entry '{rawEntry}' contains path traversal segment '..'.");
            }

            // Block NTFS Alternate Data Stream colons or invalid Windows characters inside archive entry names.
            if (part.Contains(':', StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Archive entry '{rawEntry}' contains forbidden colon / ADS marker.");
            }

            clean.Add(part);
        }

        return [.. clean];
    }

    private static bool IsJunkEntry(string[] segments)
    {
        if (string.Equals(segments[0], "__MACOSX", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string leaf = segments[^1];
        return string.Equals(leaf, ".DS_Store", StringComparison.OrdinalIgnoreCase)
            || string.Equals(leaf, "Thumbs.db", StringComparison.OrdinalIgnoreCase);
    }
}
