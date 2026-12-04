using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public interface IOrganisationBatchRepository
{
    Task InsertBatchAsync(OrganisationBatch batch, CancellationToken cancellationToken);

    Task UpdateBatchStatusAsync(
        Guid batchId,
        BatchStatus status,
        int completedFileCount,
        int failedFileCount,
        DateTimeOffset? approvedAtUtc,
        DateTimeOffset? completedAtUtc,
        DateTimeOffset? undoneAtUtc,
        CancellationToken cancellationToken);

    Task MarkBatchValidatedAsync(
        Guid batchId,
        int plannedFileCount,
        long totalPlannedBytes,
        CancellationToken cancellationToken);

    Task<OrganisationBatch?> GetBatchByIdAsync(Guid batchId, CancellationToken cancellationToken);

    Task<IReadOnlyList<OrganisationBatch>> GetHistoryBatchesAsync(CancellationToken cancellationToken);

    Task DeleteBatchAsync(Guid batchId, CancellationToken cancellationToken);

    Task InsertJournalEntriesAsync(IReadOnlyList<JournalEntry> entries, CancellationToken cancellationToken);

    Task<IReadOnlyList<JournalEntry>> GetJournalEntriesForBatchAsync(Guid batchId, CancellationToken cancellationToken);

    Task UpdateJournalEntryStateAsync(
        Guid entryId,
        JournalEntryStatus status,
        string? actualDestCanonicalPath,
        bool collisionRenamed,
        string? errorCode,
        JournalUndoStatus? undoStatus,
        DateTimeOffset? executedAtUtc,
        DateTimeOffset? verifiedAtUtc,
        CancellationToken cancellationToken);

    Task UpdateJournalEntrySourceHashAsync(
        Guid entryId,
        string sourceSha256Hex,
        CancellationToken cancellationToken);
}

public sealed class OrganisationBatchRepository : IOrganisationBatchRepository
{
    public const int JournalInsertTransactionBatchSize = 100;

    private readonly ISqliteConnectionFactory _connectionFactory;

    public OrganisationBatchRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task InsertBatchAsync(OrganisationBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO OrganisationBatch (
                    Id, Mode, DestinationRootCanonicalPath, Status,
                    PlannedFileCount, CompletedFileCount, FailedFileCount, TotalPlannedBytes,
                    CreatedAtUtc, ApprovedAtUtc, CompletedAtUtc, UndoneAtUtc)
                VALUES (
                    $id, $mode, $destRoot, $status,
                    $plannedCount, $completedCount, $failedCount, $totalBytes,
                    $createdAtUtc, $approvedAtUtc, $completedAtUtc, $undoneAtUtc);
                """;
            cmd.Parameters.AddWithValue("$id", batch.Id.ToString("N"));
            cmd.Parameters.AddWithValue("$mode", batch.Mode.ToString());
            cmd.Parameters.AddWithValue("$destRoot", batch.DestinationRootCanonicalPath);
            cmd.Parameters.AddWithValue("$status", batch.Status.ToString());
            cmd.Parameters.AddWithValue("$plannedCount", batch.PlannedFileCount);
            cmd.Parameters.AddWithValue("$completedCount", batch.CompletedFileCount);
            cmd.Parameters.AddWithValue("$failedCount", batch.FailedFileCount);
            cmd.Parameters.AddWithValue("$totalBytes", batch.TotalPlannedBytes);
            cmd.Parameters.AddWithValue("$createdAtUtc", batch.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$approvedAtUtc", FormatNullableTimestamp(batch.ApprovedAtUtc));
            cmd.Parameters.AddWithValue("$completedAtUtc", FormatNullableTimestamp(batch.CompletedAtUtc));
            cmd.Parameters.AddWithValue("$undoneAtUtc", FormatNullableTimestamp(batch.UndoneAtUtc));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(tx).ConfigureAwait(false);
            throw;
        }
    }

    public async Task UpdateBatchStatusAsync(
        Guid batchId,
        BatchStatus status,
        int completedFileCount,
        int failedFileCount,
        DateTimeOffset? approvedAtUtc,
        DateTimeOffset? completedAtUtc,
        DateTimeOffset? undoneAtUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE OrganisationBatch
                SET Status = $status,
                    CompletedFileCount = $completedCount,
                    FailedFileCount = $failedCount,
                    ApprovedAtUtc = COALESCE($approvedAtUtc, ApprovedAtUtc),
                    CompletedAtUtc = COALESCE($completedAtUtc, CompletedAtUtc),
                    UndoneAtUtc = COALESCE($undoneAtUtc, UndoneAtUtc)
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", status.ToString());
            cmd.Parameters.AddWithValue("$completedCount", completedFileCount);
            cmd.Parameters.AddWithValue("$failedCount", failedFileCount);
            cmd.Parameters.AddWithValue("$approvedAtUtc", FormatNullableTimestamp(approvedAtUtc));
            cmd.Parameters.AddWithValue("$completedAtUtc", FormatNullableTimestamp(completedAtUtc));
            cmd.Parameters.AddWithValue("$undoneAtUtc", FormatNullableTimestamp(undoneAtUtc));
            cmd.Parameters.AddWithValue("$id", batchId.ToString("N"));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(tx).ConfigureAwait(false);
            throw;
        }
    }

    public async Task MarkBatchValidatedAsync(
        Guid batchId,
        int plannedFileCount,
        long totalPlannedBytes,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE OrganisationBatch
                SET Status = $status,
                    PlannedFileCount = $plannedCount,
                    TotalPlannedBytes = $totalBytes
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", BatchStatus.PreFlightValidated.ToString());
            cmd.Parameters.AddWithValue("$plannedCount", plannedFileCount);
            cmd.Parameters.AddWithValue("$totalBytes", totalPlannedBytes);
            cmd.Parameters.AddWithValue("$id", batchId.ToString("N"));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(tx).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<OrganisationBatch?> GetBatchByIdAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, Mode, DestinationRootCanonicalPath, Status,
                PlannedFileCount, CompletedFileCount, FailedFileCount, TotalPlannedBytes,
                CreatedAtUtc, ApprovedAtUtc, CompletedAtUtc, UndoneAtUtc
            FROM OrganisationBatch
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", batchId.ToString("N"));

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadBatch(reader);
    }

    public async Task<IReadOnlyList<OrganisationBatch>> GetHistoryBatchesAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, Mode, DestinationRootCanonicalPath, Status,
                PlannedFileCount, CompletedFileCount, FailedFileCount, TotalPlannedBytes,
                CreatedAtUtc, ApprovedAtUtc, CompletedAtUtc, UndoneAtUtc
            FROM OrganisationBatch
            WHERE Status IN ('Completed', 'PartialFailure', 'Failed', 'Undone', 'UndoFailed')
            ORDER BY COALESCE(CompletedAtUtc, CreatedAtUtc) DESC
            LIMIT 50;
            """;

        List<OrganisationBatch> batches = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            batches.Add(ReadBatch(reader));
        }

        return batches;
    }

    public async Task DeleteBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM OrganisationBatch WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", batchId.ToString("N"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InsertJournalEntriesAsync(IReadOnlyList<JournalEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        for (int offset = 0; offset < entries.Count; offset += JournalInsertTransactionBatchSize)
        {
            int count = Math.Min(JournalInsertTransactionBatchSize, entries.Count - offset);
            await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO JournalEntry (
                        Id, BatchId, ScannedFileId, OperationType, SourceCanonicalPath,
                        SourceVolumeSerialNumber, SourceFileIndex, SourceSha256Hex, SourceByteSize,
                        PlannedDestCanonicalPath, ActualDestCanonicalPath, CollisionRenamed,
                        Status, ErrorCode, UpdatedAtUtc, UndoStatus, ExecutedAtUtc, VerifiedAtUtc)
                    VALUES (
                        $id, $batchId, $scannedFileId, $operationType, $sourcePath,
                        $volSerial, $fileIndex, $sha256, $byteSize,
                        $plannedDest, $actualDest, $collisionRenamed,
                        $status, $errorCode, $updatedAtUtc, $undoStatus, $executedAtUtc, $verifiedAtUtc);
                    """;

                SqliteParameter pId = cmd.Parameters.Add("$id", SqliteType.Text);
                SqliteParameter pBatchId = cmd.Parameters.Add("$batchId", SqliteType.Text);
                SqliteParameter pScannedFileId = cmd.Parameters.Add("$scannedFileId", SqliteType.Text);
                SqliteParameter pOpType = cmd.Parameters.Add("$operationType", SqliteType.Text);
                SqliteParameter pSourcePath = cmd.Parameters.Add("$sourcePath", SqliteType.Text);
                SqliteParameter pVolSerial = cmd.Parameters.Add("$volSerial", SqliteType.Integer);
                SqliteParameter pFileIndex = cmd.Parameters.Add("$fileIndex", SqliteType.Integer);
                SqliteParameter pSha256 = cmd.Parameters.Add("$sha256", SqliteType.Text);
                SqliteParameter pByteSize = cmd.Parameters.Add("$byteSize", SqliteType.Integer);
                SqliteParameter pPlannedDest = cmd.Parameters.Add("$plannedDest", SqliteType.Text);
                SqliteParameter pActualDest = cmd.Parameters.Add("$actualDest", SqliteType.Text);
                SqliteParameter pCollision = cmd.Parameters.Add("$collisionRenamed", SqliteType.Integer);
                SqliteParameter pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
                SqliteParameter pErrorCode = cmd.Parameters.Add("$errorCode", SqliteType.Text);
                SqliteParameter pUpdatedAt = cmd.Parameters.Add("$updatedAtUtc", SqliteType.Text);
                SqliteParameter pUndoStatus = cmd.Parameters.Add("$undoStatus", SqliteType.Text);
                SqliteParameter pExecutedAt = cmd.Parameters.Add("$executedAtUtc", SqliteType.Text);
                SqliteParameter pVerifiedAt = cmd.Parameters.Add("$verifiedAtUtc", SqliteType.Text);
                cmd.Prepare();

                for (int i = 0; i < count; i++)
                {
                    JournalEntry e = entries[offset + i];
                    pId.Value = e.Id.ToString("N");
                    pBatchId.Value = e.BatchId.ToString("N");
                    pScannedFileId.Value = e.ScannedFileId.ToString("N");
                    pOpType.Value = e.OperationType.ToString();
                    pSourcePath.Value = e.SourceCanonicalPath;
                    pVolSerial.Value = (long)e.SourceVolumeSerialNumber;
                    pFileIndex.Value = unchecked((long)e.SourceFileIndex);
                    pSha256.Value = e.SourceSha256Hex;
                    pByteSize.Value = e.SourceByteSize;
                    pPlannedDest.Value = e.PlannedDestCanonicalPath;
                    pActualDest.Value = e.ActualDestCanonicalPath is not null ? e.ActualDestCanonicalPath : DBNull.Value;
                    pCollision.Value = e.CollisionRenamed ? 1L : 0L;
                    pStatus.Value = e.Status.ToString();
                    pErrorCode.Value = e.ErrorCode is not null ? e.ErrorCode : DBNull.Value;
                    pUpdatedAt.Value = e.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
                    pUndoStatus.Value = e.UndoStatus.HasValue ? e.UndoStatus.Value.ToString() : DBNull.Value;
                    pExecutedAt.Value = FormatNullableTimestamp(e.ExecutedAtUtc);
                    pVerifiedAt.Value = FormatNullableTimestamp(e.VerifiedAtUtc);

                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await RollbackQuietlyAsync(tx).ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task<IReadOnlyList<JournalEntry>> GetJournalEntriesForBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, BatchId, ScannedFileId, OperationType, SourceCanonicalPath,
                SourceVolumeSerialNumber, SourceFileIndex, SourceSha256Hex, SourceByteSize,
                PlannedDestCanonicalPath, ActualDestCanonicalPath, CollisionRenamed,
                Status, ErrorCode, UpdatedAtUtc, UndoStatus, ExecutedAtUtc, VerifiedAtUtc
            FROM JournalEntry
            WHERE BatchId = $batchId
            ORDER BY rowid ASC;
            """;
        cmd.Parameters.AddWithValue("$batchId", batchId.ToString("N"));

        List<JournalEntry> entries = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadJournalEntry(reader));
        }

        return entries;
    }

    public async Task UpdateJournalEntryStateAsync(
        Guid entryId,
        JournalEntryStatus status,
        string? actualDestCanonicalPath,
        bool collisionRenamed,
        string? errorCode,
        JournalUndoStatus? undoStatus,
        DateTimeOffset? executedAtUtc,
        DateTimeOffset? verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE JournalEntry
                SET Status = $status,
                    ActualDestCanonicalPath = COALESCE($actualDest, ActualDestCanonicalPath),
                    CollisionRenamed = $collisionRenamed,
                    ErrorCode = $errorCode,
                    UpdatedAtUtc = $updatedAtUtc,
                    UndoStatus = COALESCE($undoStatus, UndoStatus),
                    ExecutedAtUtc = COALESCE($executedAtUtc, ExecutedAtUtc),
                    VerifiedAtUtc = COALESCE($verifiedAtUtc, VerifiedAtUtc)
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", status.ToString());
            cmd.Parameters.AddWithValue("$actualDest", actualDestCanonicalPath is not null ? actualDestCanonicalPath : DBNull.Value);
            cmd.Parameters.AddWithValue("$collisionRenamed", collisionRenamed ? 1L : 0L);
            cmd.Parameters.AddWithValue("$errorCode", errorCode is not null ? errorCode : DBNull.Value);
            cmd.Parameters.AddWithValue("$updatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$undoStatus", undoStatus.HasValue ? undoStatus.Value.ToString() : DBNull.Value);
            cmd.Parameters.AddWithValue("$executedAtUtc", FormatNullableTimestamp(executedAtUtc));
            cmd.Parameters.AddWithValue("$verifiedAtUtc", FormatNullableTimestamp(verifiedAtUtc));
            cmd.Parameters.AddWithValue("$id", entryId.ToString("N"));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(tx).ConfigureAwait(false);
            throw;
        }
    }

    public async Task UpdateJournalEntrySourceHashAsync(
        Guid entryId,
        string sourceSha256Hex,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSha256Hex);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE JournalEntry
            SET SourceSha256Hex = $sha256,
                UpdatedAtUtc = $updatedAtUtc
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$sha256", sourceSha256Hex);
        cmd.Parameters.AddWithValue("$updatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$id", entryId.ToString("N"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static OrganisationBatch ReadBatch(SqliteDataReader reader) =>
        new(
            Guid.ParseExact(reader.GetString(0), "N"),
            Enum.Parse<OrganisationMode>(reader.GetString(1)),
            reader.GetString(2),
            Enum.Parse<BatchStatus>(reader.GetString(3)),
            checked((int)reader.GetInt64(4)),
            checked((int)reader.GetInt64(5)),
            checked((int)reader.GetInt64(6)),
            reader.GetInt64(7),
            DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture),
            reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture),
            reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture),
            reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture));

    private static JournalEntry ReadJournalEntry(SqliteDataReader reader) =>
        new(
            Guid.ParseExact(reader.GetString(0), "N"),
            Guid.ParseExact(reader.GetString(1), "N"),
            Guid.ParseExact(reader.GetString(2), "N"),
            Enum.Parse<OrganisationMode>(reader.GetString(3)),
            reader.GetString(4),
            (uint)reader.GetInt64(5),
            unchecked((ulong)reader.GetInt64(6)),
            reader.GetString(7),
            reader.GetInt64(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetInt64(11) == 1,
            Enum.Parse<JournalEntryStatus>(reader.GetString(12)),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            DateTimeOffset.Parse(reader.GetString(14), CultureInfo.InvariantCulture),
            reader.IsDBNull(15) ? null : Enum.Parse<JournalUndoStatus>(reader.GetString(15)),
            reader.IsDBNull(16) ? null : DateTimeOffset.Parse(reader.GetString(16), CultureInfo.InvariantCulture),
            reader.IsDBNull(17) ? null : DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture));

    private static object FormatNullableTimestamp(DateTimeOffset? value) =>
        value.HasValue ? value.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;

    private static async Task RollbackQuietlyAsync(SqliteTransaction tx)
    {
        try
        {
            if (tx.Connection is not null)
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // SQLite may implicitly roll back on connection error.
        }
    }
}
