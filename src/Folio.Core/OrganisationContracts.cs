using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

public enum PreFlightWarningKind
{
    InsufficientSpace,
    SourceFilesChanged
}

public enum PreFlightErrorKind
{
    DestinationInvalid,
    DestinationNotWritable,
    DestinationInsideSource,
    DestinationInsideSystemDirectory,
    NoFilesEligible
}

public sealed record PreFlightWarning(
    PreFlightWarningKind Kind,
    string Message);

public sealed record PreFlightError(
    PreFlightErrorKind Kind,
    string Message);

public sealed record OrganisationOptions(
    OrganisationMode OperationType,
    string DestinationRoot,
    bool IncludePhotos = true,
    bool IncludeVideos = true,
    bool IncludeDuplicates = true,
    bool IncludeDocuments = false,
    bool IncludeOther = false,
    bool PreserveOriginalStructure = false);

public sealed record CategoryPlanBreakdown(
    string SubfolderName,
    MediaKind MediaKind,
    int FileCount,
    long TotalBytes);

public sealed record OrganisationPlanResult(
    OrganisationBatch Batch,
    int TotalFiles,
    int TotalPhotosCount,
    int TotalVideosCount,
    int TotalDuplicatesCount,
    int ReviewRequiredCount,
    int ConflictUnresolvableCount,
    long TotalBytes,
    long AvailableDestinationBytes,
    IReadOnlyList<PreFlightWarning> Warnings,
    IReadOnlyList<PreFlightError> Errors,
    IReadOnlyList<CategoryPlanBreakdown> CategoryBreakdowns,
    IReadOnlyList<string> CollisionRenames,
    string DestinationStructurePreview);

public sealed record ExecutionProgress(
    int FilesCompleted,
    int TotalFiles,
    string CurrentFileName,
    long BytesCompleted,
    long TotalBytes,
    Guid? LatestCompletedScannedFileId = null,
    MediaCategory? LatestCompletedCategory = null);

public sealed record ExecutionResult(
    OrganisationBatch Batch,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<Guid> CompletedScannedFileIds,
    IReadOnlyList<string> Warnings);

public sealed record UndoProgress(
    int FilesProcessed,
    int TotalFiles,
    string CurrentFileName);

public sealed record UndoResult(
    Guid BatchId,
    BatchStatus FinalStatus,
    int FilesRestored,
    int FilesSkipped,
    int FilesFailed,
    IReadOnlyList<string> Warnings);

public interface IOrganisationBatchPlanner
{
    Task<OrganisationPlanResult> PlanAsync(
        Guid sessionId,
        OrganisationOptions options,
        CancellationToken ct);
}

public interface IOrganisationBatchExecutor
{
    Task<ExecutionResult> ExecuteAsync(
        Guid batchId,
        IProgress<ExecutionProgress>? progress,
        CancellationToken ct);
}

public interface IUndoService
{
    Task<UndoResult> UndoAsync(
        Guid batchId,
        IProgress<UndoProgress>? progress,
        CancellationToken ct);
}
