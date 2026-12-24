using Hangar.Core.Domain;

namespace Hangar.Core.Security;

public sealed record SupplyChainVerificationRequest
{
    public required string DownloadedFilePath { get; init; }
    public required string AssetName { get; init; }
    public required string ComputedSha256Hex { get; init; }
    public string? ExpectedSha256Hex { get; init; }
    public IReadOnlyList<ReleaseAsset> SiblingReleaseAssets { get; init; } = [];
    public bool RequireChecksum { get; init; }
    public bool RunDefenderScan { get; init; }
    public bool ConfirmedMotwRemoval { get; init; }
}

public sealed record SupplyChainVerificationResult(
    bool Passed,
    bool ChecksumVerified,
    string? ExpectedSha256,
    string ActualSha256,
    string? ChecksumAssetUsed,
    DefenderScanStatus DefenderStatus,
    bool MotwCleared,
    string? FailureReason = null,
    IReadOnlyList<string>? Warnings = null);

public sealed record BinaryInspectionResult(
    AuthenticodeStatus Status,
    string? PublisherName,
    string? Thumbprint,
    string? Message);

public interface ISupplyChainVerifier
{
    Task<SupplyChainVerificationResult> VerifyArchiveAsync(
        SupplyChainVerificationRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    BinaryInspectionResult InspectExtractedBinaries(string extractedDirectory);

    bool ClearMotwIfConfirmed(string path, bool userConfirmed);
}
