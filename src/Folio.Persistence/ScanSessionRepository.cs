using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public interface IScanSessionRepository
{
    Task CreateAsync(ScanSession session, CancellationToken cancellationToken);
    Task UpdateAsync(ScanSession session, CancellationToken cancellationToken);
    Task<ScanSession?> GetLatestAsync(CancellationToken cancellationToken);
    Task<ScanSession?> GetByIdAsync(Guid sessionId, CancellationToken cancellationToken);
}

public sealed class ScanSessionRepository : IScanSessionRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public ScanSessionRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task CreateAsync(ScanSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ScanSession (
                Id, RootFolderId, Status, DiscoveredCount, ProcessedCount,
                SkippedAccessCount, SkippedSymlinkCount, StartedAtUtc, CompletedAtUtc)
            VALUES (
                $id, $rootFolderId, $status, $discoveredCount, $processedCount,
                $skippedAccessCount, $skippedSymlinkCount, $startedAtUtc, $completedAtUtc);
            """;

        BindSessionParameters(cmd, session);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(ScanSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE ScanSession
            SET Status = $status,
                DiscoveredCount = $discoveredCount,
                ProcessedCount = $processedCount,
                SkippedAccessCount = $skippedAccessCount,
                SkippedSymlinkCount = $skippedSymlinkCount,
                CompletedAtUtc = $completedAtUtc
            WHERE Id = $id;
            """;

        BindSessionParameters(cmd, session);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanSession?> GetLatestAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RootFolderId, Status, DiscoveredCount, ProcessedCount,
                   SkippedAccessCount, SkippedSymlinkCount, StartedAtUtc, CompletedAtUtc
            FROM ScanSession
            ORDER BY StartedAtUtc DESC
            LIMIT 1;
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? completedRaw = reader.IsDBNull(8) ? null : reader.GetString(8);
        return new ScanSession(
            Guid.ParseExact(reader.GetString(0), "N"),
            Guid.ParseExact(reader.GetString(1), "N"),
            Enum.Parse<ScanSessionStatus>(reader.GetString(2)),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
            completedRaw is null ? null : DateTimeOffset.Parse(completedRaw, CultureInfo.InvariantCulture));
    }

    public async Task<ScanSession?> GetByIdAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RootFolderId, Status, DiscoveredCount, ProcessedCount,
                   SkippedAccessCount, SkippedSymlinkCount, StartedAtUtc, CompletedAtUtc
            FROM ScanSession
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", sessionId.ToString("N"));

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? completedRaw = reader.IsDBNull(8) ? null : reader.GetString(8);
        return new ScanSession(
            Guid.ParseExact(reader.GetString(0), "N"),
            Guid.ParseExact(reader.GetString(1), "N"),
            Enum.Parse<ScanSessionStatus>(reader.GetString(2)),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
            completedRaw is null ? null : DateTimeOffset.Parse(completedRaw, CultureInfo.InvariantCulture));
    }

    private static void BindSessionParameters(SqliteCommand cmd, ScanSession session)
    {
        cmd.Parameters.AddWithValue("$id", session.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$rootFolderId", session.RootFolderId.ToString("N"));
        cmd.Parameters.AddWithValue("$status", session.Status.ToString());
        cmd.Parameters.AddWithValue("$discoveredCount", session.DiscoveredCount);
        cmd.Parameters.AddWithValue("$processedCount", session.ProcessedCount);
        cmd.Parameters.AddWithValue("$skippedAccessCount", session.SkippedAccessCount);
        cmd.Parameters.AddWithValue("$skippedSymlinkCount", session.SkippedSymlinkCount);
        cmd.Parameters.AddWithValue("$startedAtUtc", session.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue(
            "$completedAtUtc",
            session.CompletedAtUtc.HasValue
                ? session.CompletedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
    }
}
