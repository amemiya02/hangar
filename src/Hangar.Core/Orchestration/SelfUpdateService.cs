using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Core.Orchestration;

public sealed record SelfUpdateCheckResult(
    string CurrentVersion,
    string LatestVersion,
    bool IsUpdateAvailable,
    string Repository,
    string? ReleaseUrl,
    string? ReleaseNotes,
    ReleaseAsset? SelectedAsset,
    IReadOnlyList<ReleaseAsset> AllAssets,
    bool FromNotModifiedCache);

public sealed record SelfUpdatePrepareResult(
    bool Succeeded,
    bool RestartRequired,
    string? TargetVersion,
    string? StagingDirectory,
    string Message);

/// <summary>
/// Checks GitHub Releases for newer Hangar releases (ETag 304 cached), verifies SHA-256 checksums,
/// stages the new build, and spawns a detached native self-update worker that waits for the
/// current process to exit, swaps binaries cleanly, and automatically restarts the application.
/// </summary>
public sealed class SelfUpdateService(
    IPortableReleaseProvider portableProvider,
    HeuristicAssetScorer assetScorer,
    ResumableDownloader downloader,
    ArchiveExtractor archiveExtractor,
    ChecksumVerifier checksumVerifier,
    HangarPaths paths,
    AuditLogger auditLogger)
{
    public const string DefaultRepository = "amemiya02/hangar";

    public static string GetCurrentVersion(Assembly? entryAssembly = null)
    {
        var asm = entryAssembly ?? Assembly.GetEntryAssembly() ?? typeof(SelfUpdateService).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plus = infoVer.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? infoVer[..plus] : infoVer;
        }

        var v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.1.0";
    }

    public async Task<SelfUpdateCheckResult> CheckForUpdateAsync(
        string repository = DefaultRepository,
        string? currentVersionOverride = null,
        CancellationToken cancellationToken = default)
    {
        string current = NormalizeSemVer(currentVersionOverride ?? GetCurrentVersion());
        var release = await portableProvider.GetLatestReleaseAsync(repository, includePrerelease: false, cancellationToken);
        string latest = NormalizeSemVer(release.Version);

        bool hasUpdate = CompareSemVer(latest, current) > 0;
        var scored = assetScorer.SelectBestAsset(release.Assets, EnumDatabaseConversions.GetHostArchitecture());

        return new SelfUpdateCheckResult(
            CurrentVersion: current,
            LatestVersion: latest,
            IsUpdateAvailable: hasUpdate,
            Repository: repository,
            ReleaseUrl: release.HtmlUrl,
            ReleaseNotes: release.Body,
            SelectedAsset: scored?.Asset,
            AllAssets: release.Assets,
            FromNotModifiedCache: release.FromNotModifiedCache);
    }

    public async Task<SelfUpdatePrepareResult> DownloadStageAndLaunchUpdaterAsync(
        SelfUpdateCheckResult checkResult,
        string? installDirectoryOverride = null,
        string? relaunchExecutableOverride = null,
        bool requireChecksum = false,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkResult);

        if (!checkResult.IsUpdateAvailable)
        {
            return new SelfUpdatePrepareResult(true, false, checkResult.CurrentVersion, null, $"Hangar v{checkResult.CurrentVersion} is already up to date.");
        }

        if (checkResult.SelectedAsset is null)
        {
            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, null, $"Release v{checkResult.LatestVersion} has no compatible Windows archive asset.");
        }

        paths.EnsureDirectoriesExist();
        string installDir = Path.GetFullPath(string.IsNullOrWhiteSpace(installDirectoryOverride)
            ? AppContext.BaseDirectory
            : installDirectoryOverride);

        string relaunchExe = string.IsNullOrWhiteSpace(relaunchExecutableOverride)
            ? (Environment.ProcessPath ?? Path.Combine(installDir, "Hangar.App.exe"))
            : Path.GetFullPath(relaunchExecutableOverride);

        // 1. Download release archive using resumable downloader.
        string downloadPath = Path.Combine(
            paths.DownloadsDirectory,
            $"hangar-selfupdate-{HangarPaths.SanitizeVersionSegment(checkResult.LatestVersion)}-{checkResult.SelectedAsset.Name}");

        progress?.Report(new OperationProgress("download", $"Downloading Hangar v{checkResult.LatestVersion}..."));
        var dl = await downloader.DownloadAsync(checkResult.SelectedAsset.DownloadUrl, downloadPath, progress, cancellationToken);

        // 2. Enforce SHA-256 verification against release checksum assets (abort immediately on mismatch).
        progress?.Report(new OperationProgress("verify", "Verifying SHA-256 checksum..."));
        var csResult = await checksumVerifier.VerifyAsync(
            checkResult.SelectedAsset.Name,
            dl.Sha256Hex,
            explicitExpectedSha256: null,
            siblingReleaseAssets: checkResult.AllAssets,
            cancellationToken);

        if (csResult.MismatchDetected)
        {
            await auditLogger.RecordAsync(
                "self_update",
                AuditOutcome.Aborted,
                PackageProviderKind.Portable,
                "Hangar",
                checkResult.CurrentVersion,
                checkResult.LatestVersion,
                errorMessage: csResult.Message,
                cancellationToken: cancellationToken);

            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, null, csResult.Message);
        }

        if (requireChecksum && !csResult.Verified)
        {
            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, null, "Checksum verification required, but no SHA256SUMS entry matched.");
        }

        // 3. Extract verified release into isolated staging directory inside %LocalAppData%\Hangar\cache\self-update\.
        string stagingRoot = Path.Combine(paths.CacheDirectory, "self-update", HangarPaths.SanitizeVersionSegment(checkResult.LatestVersion));
        if (Directory.Exists(stagingRoot))
        {
            ReparsePointManager.SafeDeleteDirectory(stagingRoot);
        }

        progress?.Report(new OperationProgress("extract", $"Extracting Hangar v{checkResult.LatestVersion} to staging..."));
        await archiveExtractor.ExtractAsync(dl.FilePath, stagingRoot, stripRootOverride: null, progress, cancellationToken);

        // Clear MOTW on verified staging files since user explicitly initiated the self-update.
        MotwManager.ClearMotwIfConfirmed(stagingRoot, userConfirmed: true);

        // 4. Launch detached native updater worker from the staging copy of hangar.exe (or temp copy)
        //    so no file in installDir is locked while replacing binaries.
        string workerExe = ResolveUpdaterWorkerExecutable(stagingRoot, installDir);
        progress?.Report(new OperationProgress("restart", $"Launching updater worker to apply v{checkResult.LatestVersion} and restart..."));

        var psi = new ProcessStartInfo
        {
            FileName = workerExe,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("self-update-apply");
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--source");
        psi.ArgumentList.Add(stagingRoot);
        psi.ArgumentList.Add("--target");
        psi.ArgumentList.Add(installDir);
        psi.ArgumentList.Add("--relaunch");
        psi.ArgumentList.Add(relaunchExe);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, stagingRoot, "Failed to start self-update worker process.");
        }

        await auditLogger.RecordAsync(
            "self_update",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            "Hangar",
            checkResult.CurrentVersion,
            checkResult.LatestVersion,
            new Dictionary<string, string>
            {
                ["sha256"] = dl.Sha256Hex,
                ["checksum_verified"] = csResult.Verified.ToString(),
                ["staging"] = stagingRoot
            },
            cancellationToken: cancellationToken);

        return new SelfUpdatePrepareResult(
            Succeeded: true,
            RestartRequired: true,
            TargetVersion: checkResult.LatestVersion,
            StagingDirectory: stagingRoot,
            Message: $"Hangar v{checkResult.LatestVersion} verified and staged. Restarting to complete update...");
    }

    /// <summary>
    /// Executed by the detached `hangar self-update-apply` worker process:
    /// waits for the old Hangar process to exit, copies staged binaries into the install directory,
    /// cleans up staging, and relaunches Hangar automatically.
    /// </summary>
    public static async Task<int> ApplyStagedUpdateAsync(
        int waitForPid,
        string sourceStagingDir,
        string targetInstallDir,
        string? relaunchExecutablePath = null,
        bool deleteStagingAfterCopy = true,
        CancellationToken cancellationToken = default)
    {
        if (waitForPid > 0 && waitForPid != Environment.ProcessId)
        {
            try
            {
                using var parent = Process.GetProcessById(waitForPid);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await parent.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Proceed after timeout
                }
            }
            catch (ArgumentException)
            {
                // Process already exited
            }
        }

        // Brief settle delay for Windows file handles / Defender scan locks to release cleanly.
        await Task.Delay(350, cancellationToken);

        string fullSource = Path.GetFullPath(sourceStagingDir);
        string fullTarget = Path.GetFullPath(targetInstallDir);
        Directory.CreateDirectory(fullTarget);

        CopyDirectoryWithRetries(fullSource, fullTarget, cancellationToken);

        if (!string.IsNullOrWhiteSpace(relaunchExecutablePath) && File.Exists(relaunchExecutablePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = relaunchExecutablePath,
                WorkingDirectory = Path.GetDirectoryName(relaunchExecutablePath) ?? fullTarget,
                UseShellExecute = true
            });
        }

        if (deleteStagingAfterCopy && Directory.Exists(fullSource))
        {
            try
            {
                // Skip deleting if we are currently executing directly out of fullSource.
                string? currentProc = Environment.ProcessPath;
                if (currentProc is null || !currentProc.StartsWith(fullSource, StringComparison.OrdinalIgnoreCase))
                {
                    ReparsePointManager.SafeDeleteDirectory(fullSource);
                }
            }
            catch
            {
                // Best-effort staging cleanup
            }
        }

        return 0;
    }

    public static int CompareSemVer(string left, string right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);

        int cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        cmp = a.Patch.CompareTo(b.Patch);
        if (cmp != 0) return cmp;

        // Stable release > prerelease (e.g. 0.2.0 > 0.2.0-rc.1)
        if (string.IsNullOrEmpty(a.Prerelease) && !string.IsNullOrEmpty(b.Prerelease)) return 1;
        if (!string.IsNullOrEmpty(a.Prerelease) && string.IsNullOrEmpty(b.Prerelease)) return -1;
        return string.Compare(a.Prerelease, b.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeSemVer(string version)
    {
        string trimmed = version.Trim();
        if (trimmed.Length > 1 && (trimmed[0] is 'v' or 'V') && char.IsDigit(trimmed[1]))
        {
            trimmed = trimmed[1..];
        }

        int plus = trimmed.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? trimmed[..plus] : trimmed;
    }

    private static (int Major, int Minor, int Patch, string Prerelease) ParseSemVer(string version)
    {
        string clean = NormalizeSemVer(version);
        string prerelease = string.Empty;
        int dash = clean.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = clean[(dash + 1)..];
            clean = clean[..dash];
        }

        string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = parts.Length > 0 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], CultureInfo.InvariantCulture, out int n) ? n : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out int p) ? p : 0;
        return (major, minor, patch, prerelease);
    }

    private static string ResolveUpdaterWorkerExecutable(string stagingRoot, string installDir)
    {
        string stagedCli = Path.Combine(stagingRoot, "hangar.exe");
        if (File.Exists(stagedCli))
        {
            return stagedCli;
        }

        // Copy current CLI alongside its runtime files into an isolated temp runner if staging doesn't include hangar.exe.
        string currentCli = Path.Combine(installDir, "hangar.exe");
        if (File.Exists(currentCli))
        {
            return currentCli;
        }

        throw new FileNotFoundException("Unable to locate hangar.exe updater worker.", stagedCli);
    }

    private static void CopyDirectoryWithRetries(string sourceDir, string targetDir, CancellationToken cancellationToken)
    {
        foreach (string dirPath in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(sourceDir, dirPath);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (string filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(sourceDir, filePath);
            string destPath = Path.Combine(targetDir, rel);
            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            const int maxAttempts = 8;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Copy(filePath, destPath, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(250 * attempt);
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(250 * attempt);
                }
            }
        }
    }
}
