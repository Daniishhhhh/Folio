using System;

namespace Folio.Core;

public sealed record RootFolder(
    Guid Id,
    string CanonicalPath,
    string DisplayName,
    bool IsEnabled,
    DateTimeOffset AddedAtUtc);

public sealed record ScanSession(
    Guid Id,
    Guid RootFolderId,
    ScanSessionStatus Status,
    long DiscoveredCount,
    long ProcessedCount,
    long SkippedAccessCount,
    long SkippedSymlinkCount,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record ScannedFile(
    Guid Id,
    Guid ScanSessionId,
    Guid RootFolderId,
    string CanonicalPath,
    string RelativePath,
    string FileName,
    string Extension,
    MediaKind DetectedMediaKind,
    string SignatureFormat,
    bool ExtensionMismatch,
    long ByteSize,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc,
    uint VolumeSerialNumber,
    ulong FileIndex,
    string? Sha256Hex,
    Guid? DuplicateGroupId,
    double? DurationSeconds,
    string? ThumbnailKey,
    string? ExifSummaryJson,
    FileScanStatus ScanStatus,
    string? ErrorCode,
    DateTimeOffset DiscoveredAtUtc);

public sealed record ClassificationResult(
    Guid Id,
    Guid ScannedFileId,
    string ModelId,
    string ModelVersion,
    string ModelSha256,
    MediaCategory PredictedCategory,
    double ConfidenceScore,
    bool IsLowConfidence,
    double ConfidenceThreshold,
    string ExplanationSummary,
    string TopCandidatesJson,
    string SignalBreakdownJson,
    MediaCategory? UserOverrideCategory,
    DateTimeOffset ClassifiedAtUtc);

public sealed record DuplicateGroup(
    Guid Id,
    string Sha256Hex,
    long ByteSize,
    int FileCount,
    Guid PrimaryFileId,
    DateTimeOffset CreatedAtUtc);

public sealed record OrganisationBatch(
    Guid Id,
    OrganisationMode Mode,
    string DestinationRootCanonicalPath,
    BatchStatus Status,
    int PlannedFileCount,
    int CompletedFileCount,
    int FailedFileCount,
    long TotalPlannedBytes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? UndoneAtUtc);

public sealed record JournalEntry(
    Guid Id,
    Guid BatchId,
    Guid ScannedFileId,
    OrganisationMode OperationType,
    string SourceCanonicalPath,
    uint SourceVolumeSerialNumber,
    ulong SourceFileIndex,
    string SourceSha256Hex,
    long SourceByteSize,
    string PlannedDestCanonicalPath,
    string? ActualDestCanonicalPath,
    bool CollisionRenamed,
    JournalEntryStatus Status,
    string? ErrorCode,
    DateTimeOffset UpdatedAtUtc,
    JournalUndoStatus? UndoStatus = null,
    DateTimeOffset? ExecutedAtUtc = null,
    DateTimeOffset? VerifiedAtUtc = null);

public sealed record SafeFileIdentity(
    string CanonicalPath,
    uint VolumeSerialNumber,
    ulong FileIndex,
    long ByteSize,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc,
    bool IsDirectory,
    bool IsReparsePoint);

public sealed record PathGuardResult(
    bool Success,
    string? CanonicalPath,
    SafeFileIdentity? Identity,
    PathGuardError Error,
    int Win32ErrorCode)
{
    public static PathGuardResult Failure(PathGuardError error, int win32ErrorCode = 0) =>
        new(false, null, null, error, win32ErrorCode);
}

public sealed record MagicByteResult(
    DetectedType DetectedType,
    string DeclaredExtension,
    bool ExtensionMatchesMagic,
    byte[] Raw16Bytes,
    int BytesRead);

/// <summary>
/// Sanitized image metadata summary. GPS coordinates are strictly omitted per Rules.md PRIV-03.
/// </summary>
public sealed record ImageMetadata(
    uint PixelWidth,
    uint PixelHeight,
    double AspectRatio,
    DateTimeOffset? CaptureDateTime,
    string? CameraModel,
    string? ExposureTime,
    bool IsScreenshot,
    bool HasGpsData);

public sealed record VideoMetadata(
    double? DurationSeconds,
    uint? VideoWidth,
    uint? VideoHeight,
    double? FrameRate,
    string? VideoCodec,
    DateTimeOffset? FileCreatedAt);

public sealed record MediaInspectionResult(
    Guid ScannedFileId,
    MagicByteResult MagicByteResult,
    MediaKind DetectedMediaKind,
    ImageMetadata? ImageMetadata,
    VideoMetadata? VideoMetadata,
    VideoCategory? VideoCategory,
    DateTimeOffset InspectedAtUtc,
    long InspectionDurationMs,
    PhotoClassificationResult? PhotoClassification = null);
