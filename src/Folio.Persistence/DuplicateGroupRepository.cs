using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public sealed record DuplicateGroupWithMembers(
    DuplicateGroup Group,
    bool UserSelectedKeeper,
    IReadOnlyList<ScannedFile> Members);

public interface IDuplicateGroupRepository
{
    Task<DuplicateGroup> UpsertGroupAndAssignFilesAsync(
        string sha256Hex,
        long byteSize,
        IReadOnlyList<ScannedFile> groupFiles,
        CancellationToken cancellationToken);

    Task<DuplicateLibraryTotals> GetTotalsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<DuplicateGroupWithMembers>> GetGroupsWithMembersAsync(CancellationToken cancellationToken);

    Task UpdatePrimaryFileAsync(Guid groupId, Guid primaryFileId, CancellationToken cancellationToken);
}

public sealed class DuplicateGroupRepository : IDuplicateGroupRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public DuplicateGroupRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task<DuplicateGroup> UpsertGroupAndAssignFilesAsync(
        string sha256Hex,
        long byteSize,
        IReadOnlyList<ScannedFile> groupFiles,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        ArgumentNullException.ThrowIfNull(groupFiles);
        if (groupFiles.Count < 2)
        {
            throw new ArgumentException("A duplicate group requires at least two files.", nameof(groupFiles));
        }

        // Deterministic reference identifier matching Architecture.md §5.2 without ever deleting or hiding copies.
        Guid primaryFileId = groupFiles
            .OrderBy(f => f.CreatedUtc)
            .ThenBy(f => f.CanonicalPath, StringComparer.OrdinalIgnoreCase)
            .First()
            .Id;

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            Guid? existingId = null;
            DateTimeOffset createdUtc = DateTimeOffset.UtcNow;

            await using (SqliteCommand findCmd = connection.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = """
                    SELECT Id, CreatedAtUtc
                    FROM DuplicateGroup
                    WHERE Sha256Hex = $sha256Hex AND ByteSize = $byteSize;
                    """;
                findCmd.Parameters.AddWithValue("$sha256Hex", sha256Hex);
                findCmd.Parameters.AddWithValue("$byteSize", byteSize);

                await using SqliteDataReader reader = await findCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existingId = Guid.ParseExact(reader.GetString(0), "N");
                    createdUtc = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
                }
            }

            Guid groupId = existingId ?? Guid.NewGuid();
            if (existingId.HasValue)
            {
                await using SqliteCommand updateGroupCmd = connection.CreateCommand();
                updateGroupCmd.Transaction = tx;
                updateGroupCmd.CommandText = """
                    UPDATE DuplicateGroup
                    SET FileCount = $fileCount,
                        PrimaryFileId = $primaryFileId
                    WHERE Id = $id;
                    """;
                updateGroupCmd.Parameters.AddWithValue("$fileCount", groupFiles.Count);
                updateGroupCmd.Parameters.AddWithValue("$primaryFileId", primaryFileId.ToString("N"));
                updateGroupCmd.Parameters.AddWithValue("$id", groupId.ToString("N"));
                await updateGroupCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using SqliteCommand insertGroupCmd = connection.CreateCommand();
                insertGroupCmd.Transaction = tx;
                insertGroupCmd.CommandText = """
                    INSERT INTO DuplicateGroup (Id, Sha256Hex, ByteSize, FileCount, PrimaryFileId, CreatedAtUtc)
                    VALUES ($id, $sha256Hex, $byteSize, $fileCount, $primaryFileId, $createdAtUtc);
                    """;
                insertGroupCmd.Parameters.AddWithValue("$id", groupId.ToString("N"));
                insertGroupCmd.Parameters.AddWithValue("$sha256Hex", sha256Hex);
                insertGroupCmd.Parameters.AddWithValue("$byteSize", byteSize);
                insertGroupCmd.Parameters.AddWithValue("$fileCount", groupFiles.Count);
                insertGroupCmd.Parameters.AddWithValue("$primaryFileId", primaryFileId.ToString("N"));
                insertGroupCmd.Parameters.AddWithValue("$createdAtUtc", createdUtc.ToString("O", CultureInfo.InvariantCulture));
                await insertGroupCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand assignCmd = connection.CreateCommand())
            {
                assignCmd.Transaction = tx;
                assignCmd.CommandText = """
                    UPDATE ScannedFile
                    SET DuplicateGroupId = $groupId
                    WHERE Id = $fileId;
                    """;
                SqliteParameter pGroupId = assignCmd.Parameters.Add("$groupId", SqliteType.Text);
                SqliteParameter pFileId = assignCmd.Parameters.Add("$fileId", SqliteType.Text);
                pGroupId.Value = groupId.ToString("N");
                assignCmd.Prepare();

                foreach (ScannedFile member in groupFiles)
                {
                    pFileId.Value = member.Id.ToString("N");
                    await assignCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DuplicateGroup(groupId, sha256Hex, byteSize, groupFiles.Count, primaryFileId, createdUtc);
        }
        catch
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
                // Transaction may already be completed or rolled back implicitly by SQLite.
            }

            throw;
        }
    }

    public async Task<DuplicateLibraryTotals> GetTotalsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM((FileCount - 1) * ByteSize), 0)
            FROM DuplicateGroup
            WHERE FileCount >= 2;
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new DuplicateLibraryTotals(0, 0);
        }

        return new DuplicateLibraryTotals(
            checked((int)reader.GetInt64(0)),
            reader.GetInt64(1));
    }

    public async Task<IReadOnlyList<DuplicateGroupWithMembers>> GetGroupsWithMembersAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        List<(DuplicateGroup Group, bool UserSelectedKeeper)> groups = [];
        await using (SqliteCommand groupCmd = connection.CreateCommand())
        {
            groupCmd.CommandText = """
                SELECT Id, Sha256Hex, ByteSize, FileCount, PrimaryFileId, CreatedAtUtc, UserSelectedKeeper
                FROM DuplicateGroup
                WHERE FileCount >= 2
                ORDER BY (FileCount - 1) * ByteSize DESC, CreatedAtUtc DESC;
                """;

            await using SqliteDataReader reader = await groupCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var group = new DuplicateGroup(
                    Guid.ParseExact(reader.GetString(0), "N"),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    checked((int)reader.GetInt64(3)),
                    Guid.ParseExact(reader.GetString(4), "N"),
                    DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture));
                bool userSelected = reader.GetInt64(6) == 1;
                groups.Add((group, userSelected));
            }
        }

        if (groups.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, List<ScannedFile>> membersByGroup = [];
        await using (SqliteCommand memberCmd = connection.CreateCommand())
        {
            memberCmd.CommandText = """
                SELECT
                    Id, ScanSessionId, RootFolderId, CanonicalPath, RelativePath, FileName, Extension,
                    DetectedMediaKind, SignatureFormat, ExtensionMismatch, ByteSize, CreatedUtc, ModifiedUtc,
                    VolumeSerialNumber, FileIndex, Sha256Hex, DuplicateGroupId, DurationSeconds,
                    ThumbnailKey, ExifSummaryJson, ScanStatus, ErrorCode, DiscoveredAtUtc
                FROM ScannedFile
                WHERE DuplicateGroupId IS NOT NULL
                  AND ScanStatus IN ('Discovered', 'Inspected')
                ORDER BY CreatedUtc ASC, FileName ASC;
                """;

            await using SqliteDataReader reader = await memberCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ScannedFile member = ScannedFileRepository.ReadScannedFile(reader);
                if (!member.DuplicateGroupId.HasValue)
                {
                    continue;
                }

                if (!membersByGroup.TryGetValue(member.DuplicateGroupId.Value, out List<ScannedFile>? list))
                {
                    list = [];
                    membersByGroup[member.DuplicateGroupId.Value] = list;
                }

                list.Add(member);
            }
        }

        List<DuplicateGroupWithMembers> results = [];
        foreach ((DuplicateGroup group, bool userSelected) in groups)
        {
            if (membersByGroup.TryGetValue(group.Id, out List<ScannedFile>? members) && members.Count >= 2)
            {
                results.Add(new DuplicateGroupWithMembers(group, userSelected, members));
            }
        }

        return results;
    }

    public async Task UpdatePrimaryFileAsync(Guid groupId, Guid primaryFileId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE DuplicateGroup
            SET PrimaryFileId = $primaryFileId,
                UserSelectedKeeper = 1
            WHERE Id = $groupId;
            """;
        cmd.Parameters.AddWithValue("$primaryFileId", primaryFileId.ToString("N"));
        cmd.Parameters.AddWithValue("$groupId", groupId.ToString("N"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
