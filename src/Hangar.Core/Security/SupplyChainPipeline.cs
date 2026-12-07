using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Security;

/// <summary>
/// Enforces the end-to-end Hangar supply-chain security pipeline:
/// 1. Checksum asset auto-discovery and SHA-256 verification (abort immediately on mismatch).
/// 2. Optional Windows Defender on-demand scan (abort immediately on threat detection).
/// 3. Authenticode WinVerifyTrust inspection of extracted binaries.
/// 4. Strict MOTW compliance: only clears Zone.Identifier ADS after verification passes AND explicit user confirmation.
/// </summary>
public sealed class SupplyChainPipeline(
    ChecksumVerifier checksumVerifier,
    AuthenticodeInspector authenticodeInspector,
    DefenderScanner defenderScanner,
    AuditLogger auditLogger) : ISupplyChainVerifier
{
    public async Task<SupplyChainVerificationResult> VerifyArchiveAsync(
        SupplyChainVerificationRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Apply Internet Zone MOTW tag on the downloaded archive initially if not already present,
        // ensuring MOTW remains intact unless verification passes AND user confirms removal.
        try
        {
            if (File.Exists(request.DownloadedFilePath) && !MotwManager.HasMotw(request.DownloadedFilePath))
            {
                MotwManager.ApplyInternetZoneMotw(request.DownloadedFilePath);
            }
        }
        catch
        {
            // Non-NTFS volumes may not support ADS; continue safely.
        }

        // 1. Checksum verification (ABORT IMMEDIATELY on mismatch)
        progress?.Report(new OperationProgress("security", $"Verifying SHA-256 checksum for {request.AssetName}..."));
        var csResult = await checksumVerifier.VerifyAsync(
            request.AssetName,
            request.ComputedSha256Hex,
            request.ExpectedSha256Hex,
            request.SiblingReleaseAssets,
            cancellationToken);

        if (csResult.MismatchDetected)
        {
            await auditLogger.RecordAsync(
                "security_check",
                AuditOutcome.Aborted,
                PackageProviderKind.Portable,
                request.AssetName,
                details: new Dictionary<string, string>
                {
                    ["expected_sha256"] = csResult.ExpectedSha256 ?? string.Empty,
                    ["actual_sha256"] = csResult.ActualSha256,
                    ["checksum_asset"] = csResult.ChecksumAssetName ?? string.Empty
                },
                errorMessage: csResult.Message,
                cancellationToken: cancellationToken);

            return new SupplyChainVerificationResult(
                Passed: false,
                ChecksumVerified: false,
                ExpectedSha256: csResult.ExpectedSha256,
                ActualSha256: csResult.ActualSha256,
                ChecksumAssetUsed: csResult.ChecksumAssetName,
                DefenderStatus: DefenderScanStatus.Skipped,
                MotwCleared: false,
                FailureReason: csResult.Message);
        }

        if (request.RequireChecksum && !csResult.Verified)
        {
            string reason = $"Checksum verification is required, but no matching SHA-256 entry was found for '{request.AssetName}'.";
            await auditLogger.RecordAsync(
                "security_check",
                AuditOutcome.Aborted,
                PackageProviderKind.Portable,
                request.AssetName,
                errorMessage: reason,
                cancellationToken: cancellationToken);

            return new SupplyChainVerificationResult(
                Passed: false,
                ChecksumVerified: false,
                ExpectedSha256: null,
                ActualSha256: csResult.ActualSha256,
                ChecksumAssetUsed: null,
                DefenderStatus: DefenderScanStatus.Skipped,
                MotwCleared: false,
                FailureReason: reason);
        }

        // 2. Optional Windows Defender on-demand scan
        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        if (request.RunDefenderScan)
        {
            progress?.Report(new OperationProgress("security", $"Scanning {request.AssetName} with Windows Defender..."));
            var scan = await defenderScanner.ScanFileAsync(request.DownloadedFilePath, cancellationToken);
            defenderStatus = scan.Status;

            if (scan.Status == DefenderScanStatus.ThreatDetected)
            {
                await auditLogger.RecordAsync(
                    "security_check",
                    AuditOutcome.Aborted,
                    PackageProviderKind.Portable,
                    request.AssetName,
                    errorMessage: scan.Message,
                    cancellationToken: cancellationToken);

                return new SupplyChainVerificationResult(
                    Passed: false,
                    ChecksumVerified: csResult.Verified,
                    ExpectedSha256: csResult.ExpectedSha256,
                    ActualSha256: csResult.ActualSha256,
                    ChecksumAssetUsed: csResult.ChecksumAssetName,
                    DefenderStatus: defenderStatus,
                    MotwCleared: false,
                    FailureReason: scan.Message);
            }
        }

        // 3. MOTW removal ONLY after all checks pass AND explicit user confirmation.
        bool motwCleared = MotwManager.ClearMotwIfConfirmed(request.DownloadedFilePath, request.ConfirmedMotwRemoval);

        await auditLogger.RecordAsync(
            "security_check",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            request.AssetName,
            details: new Dictionary<string, string>
            {
                ["checksum_verified"] = csResult.Verified.ToString(),
                ["sha256"] = csResult.ActualSha256,
                ["defender"] = defenderStatus.ToDbValue(),
                ["motw_cleared"] = motwCleared.ToString()
            },
            cancellationToken: cancellationToken);

        return new SupplyChainVerificationResult(
            Passed: true,
            ChecksumVerified: csResult.Verified,
            ExpectedSha256: csResult.ExpectedSha256,
            ActualSha256: csResult.ActualSha256,
            ChecksumAssetUsed: csResult.ChecksumAssetName,
            DefenderStatus: defenderStatus,
            MotwCleared: motwCleared);
    }

    public BinaryInspectionResult InspectExtractedBinaries(string extractedDirectory) =>
        authenticodeInspector.InspectDirectory(extractedDirectory);

    public bool ClearMotwIfConfirmed(string path, bool userConfirmed) =>
        MotwManager.ClearMotwIfConfirmed(path, userConfirmed);
}
