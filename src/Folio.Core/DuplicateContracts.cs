using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

public enum DuplicateDetectionStage
{
    SizeCandidatesIdentified,
    Hashing,
    GroupsFormed
}

public enum DuplicateHashErrorReason
{
    PathGuardRejected,
    ReparsePointBlocked,
    SizeChangedSinceScan,
    FileTooLarge,
    AccessDenied,
    IoError
}

/// <summary>
/// Sanitized per-file duplicate hashing failure record referencing only <see cref="ScannedFile.Id"/>.
/// </summary>
public sealed record DuplicateHashError(
    Guid ScannedFileId,
    DuplicateHashErrorReason Reason);

public sealed record DuplicateDetectionProgress(
    DuplicateDetectionStage Stage,
    int FilesHashed,
    int TotalToHash,
    int GroupsFound);

public sealed record DuplicateSummary(
    Guid SessionId,
    int TotalCandidatesInspected,
    int TotalHashesComputed,
    int TotalDuplicateGroups,
    long TotalWastedBytes,
    IReadOnlyList<DuplicateHashError> HashErrors);

public sealed record DuplicateLibraryTotals(
    int TotalDuplicateGroups,
    long TotalWastedBytes);

/// <summary>
/// Size-filtered exact SHA-256 duplicate detection service (never deletes or marks user files for deletion).
/// </summary>
public interface IDuplicateDetectionService
{
    Task<DuplicateSummary> DetectDuplicatesAsync(
        Guid sessionId,
        IProgress<DuplicateDetectionProgress>? progress,
        CancellationToken cancellationToken);
}
