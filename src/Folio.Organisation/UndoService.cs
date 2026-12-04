using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Microsoft.Win32.SafeHandles;

namespace Folio.Organisation;

/// <summary>
/// Reverses verified Move batches (hash-checked copy-verify-delete restore without overwriting
/// modified destination copies or occupied original locations) and removes explicitly user-confirmed
/// unedited FOLIO copies from Copy batches (Rules.md DATA-05, Task 4.6B).
/// </summary>
public sealed class UndoService : IUndoService
{
    private readonly IOrganisationBatchRepository _batchRepository;
    private readonly IRedactedLogger _logger;

    public UndoService(
        IOrganisationBatchRepository batchRepository,
        IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(batchRepository);
        ArgumentNullException.ThrowIfNull(logger);

        _batchRepository = batchRepository;
        _logger = logger;
    }

    public async Task<UndoResult> UndoAsync(
        Guid batchId,
        IProgress<UndoProgress>? progress,
        CancellationToken ct)
    {
        OrganisationBatch batch = await _batchRepository.GetBatchByIdAsync(batchId, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Organisation batch '{batchId}' does not exist.");

        if (batch.Status is not (BatchStatus.Completed or BatchStatus.PartialFailure))
        {
            throw new InvalidOperationException($"Batch '{batchId}' in state '{batch.Status}' is not eligible for Undo.");
        }

        IReadOnlyList<JournalEntry> allEntries = await _batchRepository
            .GetJournalEntriesForBatchAsync(batchId, CancellationToken.None)
            .ConfigureAwait(false);

        List<JournalEntry> verifiedEntries = allEntries
            .Where(e => e.Status == JournalEntryStatus.Verified)
            .Reverse()
            .ToList();

        await _batchRepository.UpdateBatchStatusAsync(
            batchId,
            BatchStatus.UndoPlanned,
            batch.CompletedFileCount,
            batch.FailedFileCount,
            approvedAtUtc: null,
            completedAtUtc: null,
            undoneAtUtc: null,
            CancellationToken.None).ConfigureAwait(false);

        await _batchRepository.UpdateBatchStatusAsync(
            batchId,
            BatchStatus.Undoing,
            batch.CompletedFileCount,
            batch.FailedFileCount,
            approvedAtUtc: null,
            completedAtUtc: null,
            undoneAtUtc: null,
            CancellationToken.None).ConfigureAwait(false);

        int restoredCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var warnings = new List<string>();
        int totalCount = verifiedEntries.Count;

        for (int index = 0; index < verifiedEntries.Count; index++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            JournalEntry entry = verifiedEntries[index];
            string leafName = DuplicateMemberLogic.ExtractLeafFileName(entry.SourceCanonicalPath);
            progress?.Report(new UndoProgress(index + 1, totalCount, leafName));

            string destPath = entry.ActualDestCanonicalPath ?? entry.PlannedDestCanonicalPath;

            if (!OrganisationFileHelpers.TryOpenValidatedReadHandle(
                destPath,
                out SafeFileHandle? destHandle,
                out ValidatedHandleMetadata destMeta,
                out _,
                out _))
            {
                await MarkUndoEntryAsync(
                    entry,
                    JournalEntryStatus.UndoFailed,
                    JournalUndoStatus.UndoFailed,
                    "ERR_UNDO_DEST_MISSING").ConfigureAwait(false);
                failedCount++;
                warnings.Add($"Could not access '{leafName}' at destination for Undo.");
                continue;
            }

            string currentDestSha;
            using (destHandle)
            {
                try
                {
                    currentDestSha = await OrganisationFileHelpers
                        .ComputeHandleSha256HexAsync(destHandle, destMeta.ByteSize, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    await MarkUndoEntryAsync(
                        entry,
                        JournalEntryStatus.UndoFailed,
                        JournalUndoStatus.UndoFailed,
                        "ERR_UNDO_DEST_READ_FAILED").ConfigureAwait(false);
                    failedCount++;
                    continue;
                }

                // Step 1: Never overwrite or delete files modified after organisation.
                if (!string.Equals(currentDestSha, entry.SourceSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    await MarkUndoEntryAsync(
                        entry,
                        entry.Status,
                        JournalUndoStatus.UndoSkippedModified,
                        "ERR_UNDO_SKIPPED_MODIFIED").ConfigureAwait(false);
                    skippedCount++;
                    warnings.Add($"Skipped '{leafName}': destination file was modified after organisation.");
                    continue;
                }

                if (batch.Mode == OrganisationMode.Move)
                {
                    // Step 2: Check original source path is free (zero overwrite).
                    if (File.Exists(entry.SourceCanonicalPath))
                    {
                        await MarkUndoEntryAsync(
                            entry,
                            entry.Status,
                            JournalUndoStatus.UndoSkippedConflict,
                            "ERR_UNDO_SOURCE_OCCUPIED").ConfigureAwait(false);
                        skippedCount++;
                        warnings.Add($"Skipped '{leafName}': original source location already has a file.");
                        continue;
                    }

                    // Step 3: Copy-verify back to original source using FileMode.CreateNew.
                    try
                    {
                        string? sourceParent = Path.GetDirectoryName(entry.SourceCanonicalPath);
                        if (!string.IsNullOrWhiteSpace(sourceParent))
                        {
                            Directory.CreateDirectory(sourceParent);
                        }

                        string restoredSha = await OrganisationFileHelpers
                            .CopyStreamCreateNewAndComputeSha256Async(destHandle, entry.SourceCanonicalPath, ct)
                            .ConfigureAwait(false);

                        if (!string.Equals(restoredSha, entry.SourceSha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.LogSafeWarning("Undo restore hash verification failed on entry {EntryId}.", entry.Id);
                            await MarkUndoEntryAsync(
                                entry,
                                JournalEntryStatus.UndoFailed,
                                JournalUndoStatus.UndoFailed,
                                "ERR_UNDO_RESTORE_HASH_MISMATCH").ConfigureAwait(false);
                            failedCount++;
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogSafeWarning("Undo restore failed on entry {EntryId}: {ErrorType}.", entry.Id, ex.GetType().Name);
                        await MarkUndoEntryAsync(
                            entry,
                            JournalEntryStatus.UndoFailed,
                            JournalUndoStatus.UndoFailed,
                            $"ERR_UNDO_{ex.GetType().Name}").ConfigureAwait(false);
                        failedCount++;
                        continue;
                    }
                }
            }

            // Step 4: Remove the FOLIO-created destination artifact only AFTER verified Move restore (or user-confirmed Copy-undo).
            if (!TryDeleteFolioCreatedArtifact(destPath))
            {
                await MarkUndoEntryAsync(
                    entry,
                    JournalEntryStatus.UndoFailed,
                    JournalUndoStatus.UndoFailed,
                    "ERR_UNDO_DEST_CLEANUP_FAILED").ConfigureAwait(false);
                failedCount++;
                warnings.Add($"Restored '{leafName}' cleanly, but could not remove the destination copy.");
                continue;
            }

            await MarkUndoEntryAsync(
                entry,
                JournalEntryStatus.RolledBack,
                JournalUndoStatus.Undone,
                errorCode: null).ConfigureAwait(false);
            restoredCount++;
        }

        BatchStatus finalBatchStatus = failedCount == 0 && !ct.IsCancellationRequested
            ? BatchStatus.Undone
            : BatchStatus.UndoFailed;

        DateTimeOffset? undoneTimestamp = finalBatchStatus == BatchStatus.Undone ? DateTimeOffset.UtcNow : null;
        await _batchRepository.UpdateBatchStatusAsync(
            batchId,
            finalBatchStatus,
            batch.CompletedFileCount,
            batch.FailedFileCount,
            approvedAtUtc: null,
            completedAtUtc: null,
            undoneAtUtc: undoneTimestamp,
            CancellationToken.None).ConfigureAwait(false);

        _logger.LogSafeInfo(
            "Undo finished for batch {BatchId}: status={Status}, restored={Restored}, skipped={Skipped}, failed={Failed}.",
            batchId,
            finalBatchStatus,
            restoredCount,
            skippedCount,
            failedCount);

        return new UndoResult(batchId, finalBatchStatus, restoredCount, skippedCount, failedCount, warnings);
    }

    private Task MarkUndoEntryAsync(
        JournalEntry entry,
        JournalEntryStatus status,
        JournalUndoStatus undoStatus,
        string? errorCode) =>
        _batchRepository.UpdateJournalEntryStateAsync(
            entry.Id,
            status,
            entry.ActualDestCanonicalPath,
            entry.CollisionRenamed,
            errorCode,
            undoStatus,
            executedAtUtc: null,
            verifiedAtUtc: null,
            CancellationToken.None);

    private bool TryDeleteFolioCreatedArtifact(string destPath)
    {
        try
        {
            if (File.Exists(destPath))
            {
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): File.Delete permitted ONLY in UndoService on unedited FOLIO-created destination copies.
                File.Delete(destPath);
#pragma warning restore RS0030
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogSafeWarning("Undo destination cleanup failed ({0}).", ex.GetType().Name);
            return false;
        }
    }
}
