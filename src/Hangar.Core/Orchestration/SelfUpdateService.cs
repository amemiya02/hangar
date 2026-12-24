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
    private const string BackupDirectoryName = ".__hangar_prev";

    private string StagingParentDirectory => Path.Combine(paths.CacheDirectory, "self-update");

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
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.1.2";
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

        // Without an explicit target nothing is relaunched: the CLI is done once its files are replaced.
        string? relaunchExe = string.IsNullOrWhiteSpace(relaunchExecutableOverride)
            ? null
            : Path.GetFullPath(relaunchExecutableOverride);

        // 1. Download release archive using resumable downloader.
        string downloadPath = Path.Combine(
            paths.DownloadsDirectory,
            $"hangar-selfupdate-{HangarPaths.SanitizeVersionSegment(checkResult.LatestVersion)}-{checkResult.SelectedAsset.Name}");

        progress?.Report(new OperationProgress("download", $"Downloading Hangar v{checkResult.LatestVersion}..."));
        var dl = await downloader.DownloadAsync(checkResult.SelectedAsset.DownloadUrl, downloadPath, progress, cancellationToken);

        // 2. Require a matching SHA-256 from the release API digest and/or SHA256SUMS before anything is unpacked or run.
        progress?.Report(new OperationProgress("verify", "Verifying SHA-256 checksum..."));
        string? refusal = await VerifyArchiveAsync(checkResult, dl.Sha256Hex, requireChecksum, cancellationToken);
        if (refusal is not null)
        {
            await auditLogger.RecordAsync(
                "self_update",
                AuditOutcome.Aborted,
                PackageProviderKind.Portable,
                "Hangar",
                checkResult.CurrentVersion,
                checkResult.LatestVersion,
                errorMessage: refusal,
                cancellationToken: cancellationToken);

            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, null, refusal);
        }

        // 3. Extract verified release into isolated staging directory inside %LocalAppData%\Hangar\cache\self-update\.
        string stagingRoot = Path.Combine(StagingParentDirectory, HangarPaths.SanitizeVersionSegment(checkResult.LatestVersion));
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
        progress?.Report(new OperationProgress("restart", $"Launching updater worker to apply v{checkResult.LatestVersion}..."));

        var psi = BuildUpdaterWorkerStartInfo(
            workerExe,
            Environment.ProcessId,
            stagingRoot,
            installDir,
            paths.RootDirectory,
            relaunchExe,
            PrivilegeService.ParseCommandLineOption(Environment.GetCommandLineArgs(), PrivilegeService.LangArgName));
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return new SelfUpdatePrepareResult(false, false, checkResult.LatestVersion, stagingRoot, "Failed to start self-update worker process.");
        }

        // The files are replaced after this process exits; the worker records the final outcome.
        await auditLogger.RecordAsync(
            "self_update",
            AuditOutcome.Deferred,
            PackageProviderKind.Portable,
            "Hangar",
            checkResult.CurrentVersion,
            checkResult.LatestVersion,
            new Dictionary<string, string>
            {
                ["sha256"] = dl.Sha256Hex,
                ["checksum_verified"] = bool.TrueString,
                ["staging"] = stagingRoot
            },
            cancellationToken: cancellationToken);

        return new SelfUpdatePrepareResult(
            Succeeded: true,
            RestartRequired: true,
            TargetVersion: checkResult.LatestVersion,
            StagingDirectory: stagingRoot,
            Message: relaunchExe is null
                ? $"Hangar v{checkResult.LatestVersion} verified and staged. The update completes in the background after this process exits."
                : $"Hangar v{checkResult.LatestVersion} verified and staged. Restarting to complete update...");
    }

    /// <summary>
    /// Returns why the archive must not be used, or null when a published SHA-256 vouches for it.
    /// </summary>
    private async Task<string?> VerifyArchiveAsync(
        SelfUpdateCheckResult checkResult,
        string sha256Hex,
        bool requireChecksumFile,
        CancellationToken cancellationToken)
    {
        const string digestPrefix = "sha256:";
        var asset = checkResult.SelectedAsset!;
        bool digestVerified = false;
        if (asset.Digest?.StartsWith(digestPrefix, StringComparison.OrdinalIgnoreCase) == true)
        {
            var digest = await checksumVerifier.VerifyAsync(
                asset.Name,
                sha256Hex,
                explicitExpectedSha256: asset.Digest[digestPrefix.Length..],
                cancellationToken: cancellationToken);
            if (digest.MismatchDetected)
            {
                return digest.Message;
            }

            digestVerified = digest.Verified;
        }

        var checksums = await checksumVerifier.VerifyAsync(
            asset.Name,
            sha256Hex,
            siblingReleaseAssets: checkResult.AllAssets,
            cancellationToken: cancellationToken);
        if (checksums.MismatchDetected)
        {
            return checksums.Message;
        }

        return checksums.Verified || (digestVerified && !requireChecksumFile)
            ? null
            : $"Hangar v{checkResult.LatestVersion} was not installed because its archive could not be verified: no matching SHA256SUMS entry{(requireChecksumFile ? string.Empty : " or release digest")}. {checksums.Message}";
    }

    /// <summary>
    /// Builds the worker launch. The staged (newer) hangar.exe parses these arguments, so existing ones must not change;
    /// --root and --lang are the CLI's global options.
    /// </summary>
    public static ProcessStartInfo BuildUpdaterWorkerStartInfo(
        string workerExecutable,
        int parentProcessId,
        string stagingDirectory,
        string installDirectory,
        string hangarRoot,
        string? relaunchExecutable,
        string? explicitLanguage)
    {
        var psi = new ProcessStartInfo
        {
            FileName = workerExecutable,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("self-update-apply");
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(parentProcessId.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--source");
        psi.ArgumentList.Add(stagingDirectory);
        psi.ArgumentList.Add("--target");
        psi.ArgumentList.Add(installDirectory);
        if (relaunchExecutable is not null)
        {
            psi.ArgumentList.Add("--relaunch");
            psi.ArgumentList.Add(relaunchExecutable);
        }

        psi.ArgumentList.Add(PrivilegeService.RootArgName);
        psi.ArgumentList.Add(hangarRoot);
        if (explicitLanguage is not null)
        {
            psi.ArgumentList.Add(PrivilegeService.LangArgName);
            psi.ArgumentList.Add(explicitLanguage);
        }

        return psi;
    }

    /// <summary>
    /// Deletes staged releases up to the current version. A worker cannot delete the directory it runs from,
    /// so this belongs at the next start; directories with a running executable are left for a later call.
    /// </summary>
    public int DeleteFinishedStagingDirectories(string? currentVersionOverride = null)
    {
        if (!Directory.Exists(StagingParentDirectory))
        {
            return 0;
        }

        string current = currentVersionOverride ?? GetCurrentVersion();
        int deleted = 0;
        foreach (string directory in Directory.GetDirectories(StagingParentDirectory))
        {
            string version = Path.GetFileName(directory);
            if (!Version.TryParse(version.Split('-')[0], out _) || CompareSemVer(version, current) > 0)
            {
                continue;
            }

            try
            {
                if (!ContainsRunningExecutable(directory))
                {
                    ReparsePointManager.SafeDeleteDirectory(directory);
                    deleted++;
                }
            }
            catch
            {
                // Best-effort staging cleanup; retried at the next start
            }
        }

        return deleted;
    }

    private static bool ContainsRunningExecutable(string directory)
    {
        foreach (string executable in Directory.EnumerateFiles(directory, "*.exe"))
        {
            try
            {
                // Windows refuses write access to the image of a running process.
                using var _ = new FileStream(executable, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Executed by the detached `hangar self-update-apply` worker process:
    /// waits for the old Hangar process to exit, replaces the installed files with the staged ones (all or nothing),
    /// records the outcome, relaunches Hangar when requested and cleans up staging.
    /// Returns 0 on success and 1 when the previous version was kept.
    /// </summary>
    public static async Task<int> ApplyStagedUpdateAsync(
        int waitForPid,
        string sourceStagingDir,
        string targetInstallDir,
        string? relaunchExecutablePath = null,
        bool deleteStagingAfterCopy = true,
        string? hangarRoot = null,
        string? explicitLanguage = null,
        TimeSpan? parentExitTimeout = null,
        CancellationToken cancellationToken = default)
    {
        string fullSource = Path.GetFullPath(sourceStagingDir);
        string fullTarget = Path.GetFullPath(targetInstallDir);

        if (!await WaitForParentExitAsync(waitForPid, parentExitTimeout ?? TimeSpan.FromSeconds(30), cancellationToken))
        {
            // Hangar is still open: relaunching would start a second instance.
            await RecordApplyOutcomeAsync(hangarRoot, fullTarget, $"Hangar (process {waitForPid}) did not exit in time; no files were changed.");
            return 1;
        }

        // Brief settle delay for Windows file handles / Defender scan locks to release cleanly.
        await Task.Delay(350, cancellationToken);

        string? error = null;
        try
        {
            SwapInstalledFiles(fullSource, fullTarget, cancellationToken);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        await RecordApplyOutcomeAsync(hangarRoot, fullTarget, error);

        if (!string.IsNullOrWhiteSpace(relaunchExecutablePath) && File.Exists(relaunchExecutablePath))
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = relaunchExecutablePath,
                Arguments = PrivilegeService.BuildRelaunchArguments(hangarRoot: hangarRoot, explicitLanguage: explicitLanguage),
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

        return error is null ? 0 : 1;
    }

    private static async Task<bool> WaitForParentExitAsync(int parentProcessId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (parentProcessId <= 0 || parentProcessId == Environment.ProcessId)
        {
            return true;
        }

        try
        {
            using var parent = Process.GetProcessById(parentProcessId);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await parent.WaitForExitAsync(timeoutCts.Token);
            return true;
        }
        catch (ArgumentException)
        {
            // Process already exited
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Records what really happened to the installed files. Never fails the update: the swap is already over.
    /// </summary>
    private static async Task RecordApplyOutcomeAsync(string? hangarRoot, string targetDir, string? error)
    {
        if (string.IsNullOrWhiteSpace(hangarRoot))
        {
            return;
        }

        try
        {
            var hangarPaths = new HangarPaths(hangarRoot);
            if (!File.Exists(hangarPaths.DatabasePath))
            {
                return;
            }

            await using var database = new HangarDatabase(hangarPaths.DatabasePath);
            using var audit = new AuditLogger(hangarPaths, new HangarRepository(database));
            await audit.RecordAsync(
                "self_update",
                error is null ? AuditOutcome.Success : AuditOutcome.Failed,
                PackageProviderKind.Portable,
                "Hangar",
                toVersion: NormalizeSemVer(GetCurrentVersion()),
                details: new Dictionary<string, string> { ["target"] = targetDir },
                errorMessage: error);
        }
        catch
        {
            // Best-effort audit
        }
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

    /// <summary>
    /// Replaces the installed files with the staged ones. Existing files are renamed aside first, which also works for
    /// running executables; if any file cannot be replaced, every change is undone and the exception is rethrown.
    /// </summary>
    private static void SwapInstalledFiles(string sourceDir, string targetDir, CancellationToken cancellationToken)
    {
        string backupRoot = Path.Combine(targetDir, BackupDirectoryName);
        string backupDir = Path.Combine(backupRoot, Guid.NewGuid().ToString("N"));
        var createdDirectories = new List<string>();
        var replacedFiles = new List<(string Installed, string? Backup)>();

        try
        {
            CreateDirectoryTracked(targetDir, createdDirectories);
            foreach (string stagedFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relativePath = Path.GetRelativePath(sourceDir, stagedFile);
                string installed = Path.Combine(targetDir, relativePath);
                CreateDirectoryTracked(Path.GetDirectoryName(installed)!, createdDirectories);

                string? backup = null;
                if (File.Exists(installed))
                {
                    backup = Path.Combine(backupDir, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    RunWithRetries(() => File.Move(installed, backup), installed);
                }

                replacedFiles.Add((installed, backup));
                RunWithRetries(() => File.Copy(stagedFile, installed, overwrite: true), installed);
            }
        }
        catch (Exception ex)
        {
            var notRestored = RestoreInstalledFiles(replacedFiles, createdDirectories);
            if (notRestored.Count > 0)
            {
                throw new IOException(
                    $"{ex.Message} These files could not be restored: {string.Join(", ", notRestored)}. The originals are in '{backupDir}'.",
                    ex);
            }

            DeleteBackup(backupDir);
            if (Directory.Exists(backupRoot) && !Directory.EnumerateFileSystemEntries(backupRoot).Any())
            {
                DeleteBackup(backupRoot);
            }

            throw;
        }

        // Images that are still running cannot be deleted; the next update removes them.
        DeleteBackup(backupRoot);
    }

    private static List<string> RestoreInstalledFiles(
        List<(string Installed, string? Backup)> replacedFiles,
        List<string> createdDirectories)
    {
        var notRestored = new List<string>();
        foreach (var (installed, backup) in Enumerable.Reverse(replacedFiles))
        {
            try
            {
                if (backup is not null)
                {
                    RunWithRetries(() => File.Move(backup, installed, overwrite: true), installed);
                }
                else
                {
                    RunWithRetries(() => File.Delete(installed), installed);
                }
            }
            catch (IOException)
            {
                notRestored.Add(installed);
            }
        }

        foreach (string directory in Enumerable.Reverse(createdDirectories))
        {
            try
            {
                Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An empty directory left behind is harmless.
            }
        }

        return notRestored;
    }

    private static void CreateDirectoryTracked(string directory, List<string> createdDirectories)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        if (Path.GetDirectoryName(directory) is { } parent)
        {
            CreateDirectoryTracked(parent, createdDirectories);
        }

        Directory.CreateDirectory(directory);
        createdDirectories.Add(directory);
    }

    private static void DeleteBackup(string directory)
    {
        try
        {
            ReparsePointManager.SafeDeleteDirectory(directory);
        }
        catch
        {
            // Best effort
        }
    }

    private static void RunWithRetries(Action fileOperation, string path)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                fileOperation();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == maxAttempts)
                {
                    throw new IOException($"Could not replace '{path}': {ex.Message}", ex);
                }

                Thread.Sleep(250 * attempt);
            }
        }
    }
}
