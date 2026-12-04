using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public interface IRootFolderRepository
{
    Task<RootFolder> AddOrEnableAsync(string canonicalPath, string displayName, CancellationToken cancellationToken);
    Task<IReadOnlyList<RootFolder>> GetAllAsync(CancellationToken cancellationToken);
    Task<RootFolder?> GetByIdAsync(Guid rootFolderId, CancellationToken cancellationToken);
    Task SetEnabledAsync(Guid rootFolderId, bool isEnabled, CancellationToken cancellationToken);
}

public sealed class RootFolderRepository : IRootFolderRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public RootFolderRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task<RootFolder> AddOrEnableAsync(string canonicalPath, string displayName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            RootFolder? existing = null;
            await using (SqliteCommand selectCmd = connection.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = """
                    SELECT Id, CanonicalPath, DisplayName, IsEnabled, AddedAtUtc
                    FROM RootFolder
                    WHERE CanonicalPath = $canonicalPath;
                    """;
                selectCmd.Parameters.AddWithValue("$canonicalPath", canonicalPath);

                await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existing = new RootFolder(
                        Guid.ParseExact(reader.GetString(0), "N"),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3) == 1,
                        DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture));
                }
            }

            if (existing is not null)
            {
                await using (SqliteCommand updateCmd = connection.CreateCommand())
                {
                    updateCmd.Transaction = tx;
                    updateCmd.CommandText = """
                        UPDATE RootFolder
                        SET IsEnabled = 1, DisplayName = $displayName
                        WHERE Id = $id;
                        """;
                    updateCmd.Parameters.AddWithValue("$displayName", displayName);
                    updateCmd.Parameters.AddWithValue("$id", existing.Id.ToString("N"));
                    await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return existing with { IsEnabled = true, DisplayName = displayName };
            }

            RootFolder created = new(
                Guid.NewGuid(),
                canonicalPath,
                displayName,
                IsEnabled: true,
                DateTimeOffset.UtcNow);

            await using (SqliteCommand insertCmd = connection.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO RootFolder (Id, CanonicalPath, DisplayName, IsEnabled, AddedAtUtc)
                    VALUES ($id, $canonicalPath, $displayName, 1, $addedAtUtc);
                    """;
                insertCmd.Parameters.AddWithValue("$id", created.Id.ToString("N"));
                insertCmd.Parameters.AddWithValue("$canonicalPath", created.CanonicalPath);
                insertCmd.Parameters.AddWithValue("$displayName", created.DisplayName);
                insertCmd.Parameters.AddWithValue("$addedAtUtc", created.AddedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return created;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<RootFolder>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, CanonicalPath, DisplayName, IsEnabled, AddedAtUtc
            FROM RootFolder
            ORDER BY AddedAtUtc ASC;
            """;

        List<RootFolder> results = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new RootFolder(
                Guid.ParseExact(reader.GetString(0), "N"),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3) == 1,
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
        }

        return results;
    }

    public async Task<RootFolder?> GetByIdAsync(Guid rootFolderId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, CanonicalPath, DisplayName, IsEnabled, AddedAtUtc
            FROM RootFolder
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", rootFolderId.ToString("N"));

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RootFolder(
            Guid.ParseExact(reader.GetString(0), "N"),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3) == 1,
            DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture));
    }

    public async Task SetEnabledAsync(Guid rootFolderId, bool isEnabled, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE RootFolder SET IsEnabled = $isEnabled WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$isEnabled", isEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", rootFolderId.ToString("N"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
