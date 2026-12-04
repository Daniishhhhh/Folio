using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public sealed record FileLibrarySummary(
    long TotalFiles,
    long PhotoCount,
    long VideoCount,
    long DocumentCount,
    long MiscellaneousCount);

public interface IScannedFileRepository
{
    Task<IReadOnlyList<ScannedFile>> UpsertBatchAsync(IReadOnlyList<ScannedFile> files, CancellationToken cancellationToken);
    Task UpdateInspectionResultAsync(
        Guid scannedFileId,
        MediaKind detectedMediaKind,
        string signatureFormat,
        bool extensionMismatch,
        double? durationSeconds,
        string? exifSummaryJson,
        FileScanStatus scanStatus,
        string? errorCode,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ScannedFile>> GetAccessibleBySessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task UpdateSha256HashAsync(Guid scannedFileId, string sha256Hex, CancellationToken cancellationToken);
    Task MarkInaccessibleAsync(Guid scannedFileId, FileScanStatus status, string errorCode, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScannedFile>> GetHashedBySessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<FileLibrarySummary> GetSummaryAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ScannedFile>> GetRecentAsync(int limit, CancellationToken cancellationToken);
}

public sealed class ScannedFileRepository : IScannedFileRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public ScannedFileRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyList<ScannedFile>> UpsertBatchAsync(IReadOnlyList<ScannedFile> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            return [];
        }

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ScannedFile (
                    Id, ScanSessionId, RootFolderId, CanonicalPath, RelativePath, FileName, Extension,
                    DetectedMediaKind, SignatureFormat, ExtensionMismatch, ByteSize, CreatedUtc, ModifiedUtc,
                    VolumeSerialNumber, FileIndex, Sha256Hex, DuplicateGroupId, DurationSeconds,
                    ThumbnailKey, ExifSummaryJson, ScanStatus, ErrorCode, DiscoveredAtUtc)
                VALUES (
                    $id, $scanSessionId, $rootFolderId, $canonicalPath, $relativePath, $fileName, $extension,
                    $detectedMediaKind, $signatureFormat, $extensionMismatch, $byteSize, $createdUtc, $modifiedUtc,
                    $volumeSerialNumber, $fileIndex, $sha256Hex, $duplicateGroupId, $durationSeconds,
                    $thumbnailKey, $exifSummaryJson, $scanStatus, $errorCode, $discoveredAtUtc)
                ON CONFLICT(RootFolderId, CanonicalPath) DO UPDATE SET
                    ScanSessionId = excluded.ScanSessionId,
                    RelativePath = excluded.RelativePath,
                    FileName = excluded.FileName,
                    Extension = excluded.Extension,
                    ByteSize = excluded.ByteSize,
                    CreatedUtc = excluded.CreatedUtc,
                    ModifiedUtc = excluded.ModifiedUtc,
                    VolumeSerialNumber = excluded.VolumeSerialNumber,
                    FileIndex = excluded.FileIndex,
                    ScanStatus = excluded.ScanStatus,
                    ErrorCode = excluded.ErrorCode,
                    DiscoveredAtUtc = excluded.DiscoveredAtUtc
                RETURNING Id;
                """;

            SqliteParameter pId = cmd.Parameters.Add("$id", SqliteType.Text);
            SqliteParameter pSessionId = cmd.Parameters.Add("$scanSessionId", SqliteType.Text);
            SqliteParameter pRootId = cmd.Parameters.Add("$rootFolderId", SqliteType.Text);
            SqliteParameter pCanonicalPath = cmd.Parameters.Add("$canonicalPath", SqliteType.Text);
            SqliteParameter pRelativePath = cmd.Parameters.Add("$relativePath", SqliteType.Text);
            SqliteParameter pFileName = cmd.Parameters.Add("$fileName", SqliteType.Text);
            SqliteParameter pExtension = cmd.Parameters.Add("$extension", SqliteType.Text);
            SqliteParameter pMediaKind = cmd.Parameters.Add("$detectedMediaKind", SqliteType.Text);
            SqliteParameter pSignatureFormat = cmd.Parameters.Add("$signatureFormat", SqliteType.Text);
            SqliteParameter pExtensionMismatch = cmd.Parameters.Add("$extensionMismatch", SqliteType.Integer);
            SqliteParameter pByteSize = cmd.Parameters.Add("$byteSize", SqliteType.Integer);
            SqliteParameter pCreatedUtc = cmd.Parameters.Add("$createdUtc", SqliteType.Text);
            SqliteParameter pModifiedUtc = cmd.Parameters.Add("$modifiedUtc", SqliteType.Text);
            SqliteParameter pVolumeSerial = cmd.Parameters.Add("$volumeSerialNumber", SqliteType.Integer);
            SqliteParameter pFileIndex = cmd.Parameters.Add("$fileIndex", SqliteType.Integer);
            SqliteParameter pSha256 = cmd.Parameters.Add("$sha256Hex", SqliteType.Text);
            SqliteParameter pDupGroupId = cmd.Parameters.Add("$duplicateGroupId", SqliteType.Text);
            SqliteParameter pDuration = cmd.Parameters.Add("$durationSeconds", SqliteType.Real);
            SqliteParameter pThumbnailKey = cmd.Parameters.Add("$thumbnailKey", SqliteType.Text);
            SqliteParameter pExifJson = cmd.Parameters.Add("$exifSummaryJson", SqliteType.Text);
            SqliteParameter pScanStatus = cmd.Parameters.Add("$scanStatus", SqliteType.Text);
            SqliteParameter pErrorCode = cmd.Parameters.Add("$errorCode", SqliteType.Text);
            SqliteParameter pDiscoveredAt = cmd.Parameters.Add("$discoveredAtUtc", SqliteType.Text);

            cmd.Prepare();

            List<ScannedFile> persisted = new(files.Count);

            foreach (ScannedFile file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                pId.Value = file.Id.ToString("N");
                pSessionId.Value = file.ScanSessionId.ToString("N");
                pRootId.Value = file.RootFolderId.ToString("N");
                pCanonicalPath.Value = file.CanonicalPath;
                pRelativePath.Value = file.RelativePath;
                pFileName.Value = file.FileName;
                pExtension.Value = file.Extension;
                pMediaKind.Value = file.DetectedMediaKind.ToString();
                pSignatureFormat.Value = file.SignatureFormat;
                pExtensionMismatch.Value = file.ExtensionMismatch ? 1 : 0;
                pByteSize.Value = file.ByteSize;
                pCreatedUtc.Value = file.CreatedUtc.ToString("O", CultureInfo.InvariantCulture);
                pModifiedUtc.Value = file.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture);
                pVolumeSerial.Value = (long)file.VolumeSerialNumber;
                pFileIndex.Value = unchecked((long)file.FileIndex);
                pSha256.Value = (object?)file.Sha256Hex ?? DBNull.Value;
                pDupGroupId.Value = file.DuplicateGroupId.HasValue ? file.DuplicateGroupId.Value.ToString("N") : DBNull.Value;
                pDuration.Value = file.DurationSeconds.HasValue ? file.DurationSeconds.Value : DBNull.Value;
                pThumbnailKey.Value = (object?)file.ThumbnailKey ?? DBNull.Value;
                pExifJson.Value = (object?)file.ExifSummaryJson ?? DBNull.Value;
                pScanStatus.Value = file.ScanStatus.ToString();
                pErrorCode.Value = (object?)file.ErrorCode ?? DBNull.Value;
                pDiscoveredAt.Value = file.DiscoveredAtUtc.ToString("O", CultureInfo.InvariantCulture);

                object? scalarId = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                Guid resolvedId = scalarId is string idStr ? Guid.ParseExact(idStr, "N") : file.Id;
                persisted.Add(resolvedId == file.Id ? file : file with { Id = resolvedId });
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return persisted;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task UpdateInspectionResultAsync(
        Guid scannedFileId,
        MediaKind detectedMediaKind,
        string signatureFormat,
        bool extensionMismatch,
        double? durationSeconds,
        string? exifSummaryJson,
        FileScanStatus scanStatus,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signatureFormat);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE ScannedFile
            SET DetectedMediaKind = $detectedMediaKind,
                SignatureFormat = $signatureFormat,
                ExtensionMismatch = $extensionMismatch,
                DurationSeconds = $durationSeconds,
                ExifSummaryJson = $exifSummaryJson,
                ScanStatus = $scanStatus,
                ErrorCode = $errorCode
            WHERE Id = $id;
            """;

        cmd.Parameters.AddWithValue("$id", scannedFileId.ToString("N"));
        cmd.Parameters.AddWithValue("$detectedMediaKind", detectedMediaKind.ToString());
        cmd.Parameters.AddWithValue("$signatureFormat", signatureFormat);
        cmd.Parameters.AddWithValue("$extensionMismatch", extensionMismatch ? 1 : 0);
        cmd.Parameters.AddWithValue("$durationSeconds", durationSeconds.HasValue ? durationSeconds.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$exifSummaryJson", (object?)exifSummaryJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$scanStatus", scanStatus.ToString());
        cmd.Parameters.AddWithValue("$errorCode", (object?)errorCode ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileLibrarySummary> GetSummaryAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN DetectedMediaKind = 'Photo' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN DetectedMediaKind = 'Video' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN DetectedMediaKind = 'Document' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN DetectedMediaKind = 'Miscellaneous' THEN 1 ELSE 0 END), 0)
            FROM ScannedFile
            WHERE ScanStatus = 'Discovered' OR ScanStatus = 'Inspected';
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new FileLibrarySummary(0, 0, 0, 0, 0);
        }

        return new FileLibrarySummary(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4));
    }

    public async Task<IReadOnlyList<ScannedFile>> GetAccessibleBySessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, ScanSessionId, RootFolderId, CanonicalPath, RelativePath, FileName, Extension,
                DetectedMediaKind, SignatureFormat, ExtensionMismatch, ByteSize, CreatedUtc, ModifiedUtc,
                VolumeSerialNumber, FileIndex, Sha256Hex, DuplicateGroupId, DurationSeconds,
                ThumbnailKey, ExifSummaryJson, ScanStatus, ErrorCode, DiscoveredAtUtc
            FROM ScannedFile
            WHERE ScanSessionId = $sessionId
              AND ScanStatus IN ('Discovered', 'Inspected')
              AND ByteSize > 0
            ORDER BY ByteSize ASC, FileName ASC;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));

        return await ReadScannedFileListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateSha256HashAsync(Guid scannedFileId, string sha256Hex, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE ScannedFile
            SET Sha256Hex = $sha256Hex,
                DuplicateGroupId = NULL
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$sha256Hex", sha256Hex);
        cmd.Parameters.AddWithValue("$id", scannedFileId.ToString("N"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkInaccessibleAsync(Guid scannedFileId, FileScanStatus status, string errorCode, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE ScannedFile
            SET ScanStatus = $scanStatus,
                ErrorCode = $errorCode,
                DuplicateGroupId = NULL
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$scanStatus", status.ToString());
        cmd.Parameters.AddWithValue("$errorCode", errorCode);
        cmd.Parameters.AddWithValue("$id", scannedFileId.ToString("N"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScannedFile>> GetHashedBySessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, ScanSessionId, RootFolderId, CanonicalPath, RelativePath, FileName, Extension,
                DetectedMediaKind, SignatureFormat, ExtensionMismatch, ByteSize, CreatedUtc, ModifiedUtc,
                VolumeSerialNumber, FileIndex, Sha256Hex, DuplicateGroupId, DurationSeconds,
                ThumbnailKey, ExifSummaryJson, ScanStatus, ErrorCode, DiscoveredAtUtc
            FROM ScannedFile
            WHERE ScanSessionId = $sessionId
              AND Sha256Hex IS NOT NULL
              AND ScanStatus IN ('Discovered', 'Inspected')
            ORDER BY Sha256Hex ASC, CreatedUtc ASC, CanonicalPath ASC;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));

        return await ReadScannedFileListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScannedFile>> GetRecentAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, 0);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, ScanSessionId, RootFolderId, CanonicalPath, RelativePath, FileName, Extension,
                DetectedMediaKind, SignatureFormat, ExtensionMismatch, ByteSize, CreatedUtc, ModifiedUtc,
                VolumeSerialNumber, FileIndex, Sha256Hex, DuplicateGroupId, DurationSeconds,
                ThumbnailKey, ExifSummaryJson, ScanStatus, ErrorCode, DiscoveredAtUtc
            FROM ScannedFile
            ORDER BY DiscoveredAtUtc DESC, FileName ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        return await ReadScannedFileListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ScannedFile>> ReadScannedFileListAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        List<ScannedFile> results = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadScannedFile(reader));
        }

        return results;
    }

    internal static ScannedFile ReadScannedFile(SqliteDataReader reader) =>
        new(
            Guid.ParseExact(reader.GetString(0), "N"),
            Guid.ParseExact(reader.GetString(1), "N"),
            Guid.ParseExact(reader.GetString(2), "N"),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            Enum.Parse<MediaKind>(reader.GetString(7)),
            reader.GetString(8),
            reader.GetInt64(9) == 1,
            reader.GetInt64(10),
            DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture),
            (uint)reader.GetInt64(13),
            unchecked((ulong)reader.GetInt64(14)),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : Guid.ParseExact(reader.GetString(16), "N"),
            reader.IsDBNull(17) ? null : reader.GetDouble(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            Enum.Parse<FileScanStatus>(reader.GetString(20)),
            reader.IsDBNull(21) ? null : reader.GetString(21),
            DateTimeOffset.Parse(reader.GetString(22), CultureInfo.InvariantCulture));
}
