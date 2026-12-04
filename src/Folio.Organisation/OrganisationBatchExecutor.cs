using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Win32.SafeHandles;

namespace Folio.Organisation;

/// <summary>
/// Transactional journal-first file organisation executor implementing handle-based TOCTOU
/// checks, <c>FileMode.CreateNew</c> zero-overwrite copies, two-step copy-verify-delete moves
/// (zero <c>File.Move</c> calls), post-copy SHA-256 verification, and 500ms progress throttling
/// (Rules.md DATA-02..DATA-04, Task 4.6).
/// </summary>
public sealed class OrganisationBatchExecutor : IOrganisationBatchExecutor
{
    private const int ProgressThrottleMilliseconds = 500;

    private readonly IOrganisationBatchRepository _batchRepository;
    private readonly IScanSessionRepository _sessionRepository;
    private readonly IRootFolderRepository _rootFolderRepository;
    private readonly IClassificationResultRepository _classificationRepository;
    private readonly IRedactedLogger _logger;
    private readonly Func<SafeFileHandle, string, CancellationToken, Task<string>> _copyAndHashAsync;

    public OrganisationBatchExecutor(
        IOrganisationBatchRepository batchRepository,
        IScanSessionRepository sessionRepository,
        IRootFolderRepository rootFolderRepository,
        IClassificationResultRepository classificationRepository,
        IRedactedLogger logger)
        : this(
            batchRepository,
            sessionRepository,
            rootFolderRepository,
            classificationRepository,
            logger,
            OrganisationFileHelpers.CopyStreamCreateNewAndComputeSha256Async)
    {
    }

    internal OrganisationBatchExecutor(
        IOrganisationBatchRepository batchRepository,
        IScanSessionRepository sessionRepository,
        IRootFolderRepository rootFolderRepository,
        IClassificationResultRepository classificationRepository,
        IRedactedLogger logger,
        Func<SafeFileHandle, string, CancellationToken, Task<string>> copyAndHashOverrideAsync)
    {
        ArgumentNullException.ThrowIfNull(batchRepository);
        ArgumentNullException.ThrowIfNull(sessionRepository);
        ArgumentNullException.ThrowIfNull(rootFolderRepository);
        ArgumentNullException.ThrowIfNull(classificationRepository);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(copyAndHashOverrideAsync);

        _batchRepository = batchRepository;
        _sessionRepository = sessionRepository;
        _rootFolderRepository = rootFolderRepository;
        _classificationRepository = classificationRepository;
        _logger = logger;
        _copyAndHashAsync = copyAndHashOverrideAsync;
    }

    public static bool IsCrossVolume(uint sourceVolumeSerialNumber, uint destinationVolumeSerialNumber) =>
        sourceVolumeSerialNumber != destinationVolumeSerialNumber;

    public async Task<ExecutionResult> ExecuteAsync(
        Guid batchId,
        IProgress<ExecutionProgress>? progress,
        CancellationToken ct)
    {
        OrganisationBatch batch = await _batchRepository.GetBatchByIdAsync(batchId, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Organisation batch '{batchId}' does not exist.");

        if (batch.Status is not (BatchStatus.PreFlightValidated or BatchStatus.Approved))
        {
            throw new InvalidOperationException($"Batch '{batchId}' cannot transition from status '{batch.Status}'.");
        }

        IReadOnlyList<JournalEntry> entries = await _batchRepository
            .GetJournalEntriesForBatchAsync(batchId, CancellationToken.None)
            .ConfigureAwait(false);

        if (batch.Status == BatchStatus.PreFlightValidated)
        {
            DateTimeOffset approvedAt = DateTimeOffset.UtcNow;
            await _batchRepository.UpdateBatchStatusAsync(
                batchId,
                BatchStatus.Approved,
                completedFileCount: 0,
                failedFileCount: 0,
                approvedAtUtc: approvedAt,
                completedAtUtc: null,
                undoneAtUtc: null,
                CancellationToken.None).ConfigureAwait(false);
        }

        await _batchRepository.UpdateBatchStatusAsync(
            batchId,
            BatchStatus.Executing,
            completedFileCount: 0,
            failedFileCount: 0,
            approvedAtUtc: null,
            completedAtUtc: null,
            undoneAtUtc: null,
            CancellationToken.None).ConfigureAwait(false);

        IReadOnlyList<RootFolder> allRoots = await _rootFolderRepository.GetAllAsync(CancellationToken.None).ConfigureAwait(false);
        var rootGuardList = new List<string>();
        var rootInspector = new PathGuard([]);
        foreach (RootFolder rf in allRoots)
        {
            if (rootInspector.TryInspectRootCandidate(rf.CanonicalPath, allowReparsePoints: false, out PathGuardResult res) &&
                res.CanonicalPath is not null)
            {
                rootGuardList.Add(res.CanonicalPath);
            }
        }

        var sourceGuard = new PathGuard(rootGuardList, allowReparsePointsByDefault: false);
        IReadOnlyDictionary<Guid, ClassificationResult> classifications =
            await _classificationRepository.GetAllByFileIdAsync(CancellationToken.None).ConfigureAwait(false);

        List<JournalEntry> plannedEntries = entries.Where(e => e.Status == JournalEntryStatus.Planned).ToList();
        int totalCount = plannedEntries.Count;
        long totalBytes = plannedEntries.Sum(e => e.SourceByteSize);

        int succeededCount = 0;
        int failedCount = 0;
        long bytesCompleted = 0L;
        var completedFileIds = new List<Guid>();
        var warnings = new List<string>();
        Stopwatch throttleWatch = Stopwatch.StartNew();
        long lastReportMs = -ProgressThrottleMilliseconds;

        foreach (JournalEntry entry in plannedEntries)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            DateTimeOffset executedAt = DateTimeOffset.UtcNow;
            await _batchRepository.UpdateJournalEntryStateAsync(
                entry.Id,
                JournalEntryStatus.InProgress,
                actualDestCanonicalPath: null,
                collisionRenamed: entry.CollisionRenamed,
                errorCode: null,
                undoStatus: null,
                executedAtUtc: executedAt,
                verifiedAtUtc: null,
                CancellationToken.None).ConfigureAwait(false);

            (bool entryOk, string? actualDestPath, bool collisionRenamed, string? failErrorCode, string? warningMsg) =
                await ProcessSingleEntryAsync(entry, sourceGuard, ct).ConfigureAwait(false);

            if (warningMsg is not null)
            {
                warnings.Add(warningMsg);
            }

            if (entryOk)
            {
                await _batchRepository.UpdateJournalEntryStateAsync(
                    entry.Id,
                    JournalEntryStatus.Verified,
                    actualDestCanonicalPath: actualDestPath,
                    collisionRenamed: collisionRenamed,
                    errorCode: null,
                    undoStatus: null,
                    executedAtUtc: null,
                    verifiedAtUtc: DateTimeOffset.UtcNow,
                    CancellationToken.None).ConfigureAwait(false);

                succeededCount++;
                bytesCompleted += entry.SourceByteSize;
                completedFileIds.Add(entry.ScannedFileId);

                classifications.TryGetValue(entry.ScannedFileId, out ClassificationResult? cls);
                MediaCategory? cat = cls is null ? null : (cls.UserOverrideCategory ?? cls.PredictedCategory);

                long elapsed = throttleWatch.ElapsedMilliseconds;
                if (elapsed - lastReportMs >= ProgressThrottleMilliseconds || succeededCount + failedCount == totalCount)
                {
                    lastReportMs = elapsed;
                    progress?.Report(new ExecutionProgress(
                        succeededCount + failedCount,
                        totalCount,
                        DuplicateMemberLogic.ExtractLeafFileName(entry.SourceCanonicalPath),
                        bytesCompleted,
                        totalBytes,
                        entry.ScannedFileId,
                        cat));
                }
            }
            else
            {
                await _batchRepository.UpdateJournalEntryStateAsync(
                    entry.Id,
                    JournalEntryStatus.Failed,
                    actualDestCanonicalPath: actualDestPath,
                    collisionRenamed: collisionRenamed,
                    errorCode: failErrorCode ?? "ERR_UNKNOWN",
                    undoStatus: null,
                    executedAtUtc: null,
                    verifiedAtUtc: null,
                    CancellationToken.None).ConfigureAwait(false);

                failedCount++;
            }
        }

        BatchStatus finalStatus;
        bool wasCancelled = ct.IsCancellationRequested;
        if (wasCancelled)
        {
            finalStatus = succeededCount > 0 ? BatchStatus.PartialFailure : BatchStatus.Failed;
        }
        else if (failedCount == 0 && totalCount > 0)
        {
            finalStatus = BatchStatus.Completed;
        }
        else if (succeededCount > 0)
        {
            finalStatus = BatchStatus.PartialFailure;
        }
        else
        {
            finalStatus = BatchStatus.Failed;
        }

        DateTimeOffset completedUtc = DateTimeOffset.UtcNow;
        await _batchRepository.UpdateBatchStatusAsync(
            batchId,
            finalStatus,
            succeededCount,
            failedCount,
            approvedAtUtc: null,
            completedAtUtc: completedUtc,
            undoneAtUtc: null,
            CancellationToken.None).ConfigureAwait(false);

        OrganisationBatch updatedBatch = await _batchRepository.GetBatchByIdAsync(batchId, CancellationToken.None).ConfigureAwait(false)
            ?? (batch with { Status = finalStatus, CompletedFileCount = succeededCount, FailedFileCount = failedCount, CompletedAtUtc = completedUtc });

        progress?.Report(new ExecutionProgress(
            succeededCount + failedCount,
            totalCount,
            CurrentFileName: string.Empty,
            bytesCompleted,
            totalBytes));

        _logger.LogSafeInfo(
            "Organisation batch {BatchId} finished: status={Status}, succeeded={Succeeded}, failed={Failed}, cancelled={Cancelled}.",
            batchId,
            finalStatus,
            succeededCount,
            failedCount,
            wasCancelled);

        return new ExecutionResult(updatedBatch, succeededCount, failedCount, completedFileIds, warnings);
    }

    private async Task<(bool Ok, string? ActualDestPath, bool CollisionRenamed, string? ErrorCode, string? WarningMessage)> ProcessSingleEntryAsync(
        JournalEntry entry,
        PathGuard sourceGuard,
        CancellationToken ct)
    {
        // Step 2: Revalidate source TOCTOU identity & reparse status.
        if (!sourceGuard.TryResolveSafe(entry.SourceCanonicalPath, allowReparsePoints: false, out _))
        {
            return (false, null, entry.CollisionRenamed, "ERR_SOURCE_VALIDATION_FAILED", null);
        }

        if (!OrganisationFileHelpers.TryOpenValidatedReadHandle(
            entry.SourceCanonicalPath,
            out SafeFileHandle? sourceHandle,
            out ValidatedHandleMetadata meta,
            out _,
            out _))
        {
            return (false, null, entry.CollisionRenamed, "ERR_SOURCE_UNAVAILABLE", null);
        }

        string actualDestPath = entry.PlannedDestCanonicalPath;
        bool collisionRenamed = entry.CollisionRenamed;

        using (sourceHandle)
        {
            if (meta.VolumeSerialNumber != entry.SourceVolumeSerialNumber ||
                meta.FileIndex != entry.SourceFileIndex ||
                meta.ByteSize != entry.SourceByteSize)
            {
                return (false, null, collisionRenamed, "ERR_TOCTOU_MISMATCH", null);
            }

            try
            {
                // Step 3: Verify SHA-256 matches planned SourceSha256Hex.
                string actualSourceSha = await OrganisationFileHelpers
                    .ComputeHandleSha256HexAsync(sourceHandle, meta.ByteSize, ct)
                    .ConfigureAwait(false);

                if (!string.Equals(actualSourceSha, entry.SourceSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null, collisionRenamed, "ERR_SOURCE_HASH_MISMATCH", null);
                }

                // Step 4: Create destination directory and resolve any last-second collision safely.
                string? destDir = Path.GetDirectoryName(actualDestPath);
                if (string.IsNullOrWhiteSpace(destDir))
                {
                    return (false, null, collisionRenamed, "ERR_DEST_INVALID", null);
                }

                Directory.CreateDirectory(destDir);

                if (!TryResolveLateCollision(destDir, actualDestPath, collisionRenamed, out actualDestPath, out collisionRenamed))
                {
                    return (false, null, collisionRenamed, "ERR_DEST_COLLISION_LIMIT", null);
                }

                // Step 5: Execute FileMode.CreateNew copy + SHA-256 verification (ZERO overwrite: true, ZERO File.Move).
                string destSha = await _copyAndHashAsync(sourceHandle, actualDestPath, ct).ConfigureAwait(false);

                if (!string.Equals(destSha, entry.SourceSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogSafeWarning("Post-copy SHA-256 mismatch on journal entry {EntryId}; removing corrupted copy.", entry.Id);
                    bool cleanupOk = TryDeleteDestinationCopy(actualDestPath);
                    string code = cleanupOk ? "ERR_SHA256_MISMATCH" : "ERR_DEST_CORRUPT_CLEANUP_FAILED";
                    return (false, actualDestPath, collisionRenamed, code, "Post-copy SHA-256 mismatch detected and logged.");
                }
            }
            catch (OperationCanceledException)
            {
                if (File.Exists(actualDestPath))
                {
                    TryDeleteDestinationCopy(actualDestPath);
                }

                return (false, null, collisionRenamed, "ERR_CANCELLED_MID_FILE", null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogSafeWarning("Destination copy failed on journal entry {EntryId}: {ErrorType}.", entry.Id, ex.GetType().Name);
                return (false, null, collisionRenamed, $"ERR_COPY_{ex.GetType().Name}", null);
            }
        }

        // Step 5b: Move deletes verified source ONLY after destination copy & SHA-256 verification succeed.
        if (entry.OperationType == OrganisationMode.Move)
        {
            await _batchRepository.UpdateJournalEntryStateAsync(
                entry.Id,
                JournalEntryStatus.InProgress,
                actualDestCanonicalPath: actualDestPath,
                collisionRenamed: collisionRenamed,
                errorCode: "STAGE_SOURCE_DELETE_PENDING",
                undoStatus: null,
                executedAtUtc: null,
                verifiedAtUtc: null,
                CancellationToken.None).ConfigureAwait(false);

            if (!TryDeleteVerifiedMoveSource(entry.SourceCanonicalPath))
            {
                _logger.LogSafeWarning("Failed deleting Move source after verified copy on journal entry {EntryId}.", entry.Id);
                return (false, actualDestPath, collisionRenamed, "ERR_SOURCE_DELETE_FAILED",
                    "Destination copy verified, but original source deletion failed; recoverable with zero data loss.");
            }
        }

        return (true, actualDestPath, collisionRenamed, null, null);
    }

    private static bool TryResolveLateCollision(
        string targetDir,
        string plannedPath,
        bool existingCollisionFlag,
        out string finalPath,
        out bool collisionRenamed)
    {
        if (!File.Exists(plannedPath))
        {
            finalPath = plannedPath;
            collisionRenamed = existingCollisionFlag;
            return true;
        }

        string fileName = Path.GetFileName(plannedPath);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);

        for (int n = 1; n <= OrganisationBatchPlanner.MaxCollisionSuffix; n++)
        {
            string candidate = Path.Join(targetDir, string.Create(CultureInfo.InvariantCulture, $"{stem}_{n}{ext}"));
            if (!File.Exists(candidate))
            {
                finalPath = candidate;
                collisionRenamed = true;
                return true;
            }
        }

        finalPath = plannedPath;
        collisionRenamed = existingCollisionFlag;
        return false;
    }

    private bool TryDeleteDestinationCopy(string destinationPath)
    {
        try
        {
            if (File.Exists(destinationPath))
            {
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): File.Delete permitted in OrganisationBatchExecutor for post-copy SHA-256 mismatch corrupt cleanup.
                File.Delete(destinationPath);
#pragma warning restore RS0030
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogSafeWarning("Cleanup of corrupted copy failed ({0}).", ex.GetType().Name);
            return false;
        }
    }

    private bool TryDeleteVerifiedMoveSource(string sourcePath)
    {
        try
        {
            if (File.Exists(sourcePath))
            {
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): File.Delete permitted in OrganisationBatchExecutor ONLY after verified destination copy in Move.
                File.Delete(sourcePath);
#pragma warning restore RS0030
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogSafeWarning("Post-verify Move source deletion failed ({0}).", ex.GetType().Name);
            return false;
        }
    }
}
