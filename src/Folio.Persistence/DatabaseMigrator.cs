using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

/// <summary>
/// Versioned SQLite migration runner with startup quick_check and pre-migration backup (Rules.md DATA-06).
/// </summary>
public sealed class DatabaseMigrator
{
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IRedactedLogger _logger;

    public DatabaseMigrator(ISqliteConnectionFactory connectionFactory, IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public async Task<int> InitializeAndMigrateAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await VerifyIntegrityAsync(connection, cancellationToken).ConfigureAwait(false);
        int currentVersion = await GetCurrentVersionAsync(connection, cancellationToken).ConfigureAwait(false);

        List<(int Version, string Description, string Sql)> migrations = LoadEmbeddedMigrations();
        List<(int Version, string Description, string Sql)> pending = [];

        foreach ((int version, string description, string sql) in migrations)
        {
            if (version > currentVersion)
            {
                pending.Add((version, description, sql));
            }
        }

        if (pending.Count == 0)
        {
            _logger.LogSafeInfo("Database schema is up to date at version {Version}.", currentVersion);
            return currentVersion;
        }

        if (currentVersion > 0)
        {
            await CreatePreMigrationBackupAsync(connection, currentVersion, cancellationToken).ConfigureAwait(false);
        }

        foreach ((int version, string description, string sql) in pending)
        {
            await using SqliteTransaction tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using (SqliteCommand execCmd = connection.CreateCommand())
                {
                    execCmd.Transaction = tx;
                    execCmd.CommandText = sql;
                    await execCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (SqliteCommand verCmd = connection.CreateCommand())
                {
                    verCmd.Transaction = tx;
                    verCmd.CommandText = """
                        INSERT INTO SchemaVersion (Version, AppliedAtUtc, Description)
                        VALUES ($version, $appliedAtUtc, $description);
                        """;
                    verCmd.Parameters.AddWithValue("$version", version);
                    verCmd.Parameters.AddWithValue("$appliedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    verCmd.Parameters.AddWithValue("$description", description);
                    await verCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                currentVersion = version;
                _logger.LogSafeInfo("Applied database schema migration version {Version}.", version);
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
                    // Transaction may have already been rolled back implicitly by SQLite on error.
                }

                throw;
            }
        }

        return currentVersion;
    }

    private static async Task VerifyIntegrityAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        string status = Convert.ToString(result, CultureInfo.InvariantCulture) ?? string.Empty;

        if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SQLite PRAGMA quick_check failed with status '{status}'.");
        }
    }

    private static async Task<int> GetCurrentVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand existsCmd = connection.CreateCommand();
        existsCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SchemaVersion';";
        long tableExists = Convert.ToInt64(await existsCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (tableExists == 0)
        {
            return 0;
        }

        await using SqliteCommand maxCmd = connection.CreateCommand();
        maxCmd.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM SchemaVersion;";
        return Convert.ToInt32(await maxCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task CreatePreMigrationBackupAsync(SqliteConnection sourceConnection, int currentVersion, CancellationToken cancellationToken)
    {
        string backupPath = string.Concat(_connectionFactory.DatabasePath, ".v", currentVersion.ToString(CultureInfo.InvariantCulture), ".bak");
        int suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = string.Concat(_connectionFactory.DatabasePath, ".v", currentVersion.ToString(CultureInfo.InvariantCulture), "_", suffix.ToString(CultureInfo.InvariantCulture), ".bak");
            suffix++;
        }

        SqliteConnectionStringBuilder backupBuilder = new()
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        await using SqliteConnection backupConn = new(backupBuilder.ToString());
        await backupConn.OpenAsync(cancellationToken).ConfigureAwait(false);
        sourceConnection.BackupDatabase(backupConn);
        _logger.LogSafeInfo("Created pre-migration database backup prior to upgrading from version {Version}.", currentVersion);
    }

    private static List<(int Version, string Description, string Sql)> LoadEmbeddedMigrations()
    {
        Assembly assembly = typeof(DatabaseMigrator).Assembly;
        string[] names = assembly.GetManifestResourceNames();
        List<(int Version, string Description, string Sql)> result = [];

        foreach (string resourceName in names)
        {
            if (!resourceName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Resource suffix format: ...Migrations.001_InitialSchema.sql
            int migrationsMarker = resourceName.IndexOf(".Migrations.", StringComparison.Ordinal);
            string fileName = migrationsMarker >= 0
                ? resourceName.Substring(migrationsMarker + ".Migrations.".Length)
                : resourceName;

            int underscore = fileName.IndexOf('_', StringComparison.Ordinal);
            if (underscore <= 0 || !int.TryParse(fileName.AsSpan(0, underscore), NumberStyles.None, CultureInfo.InvariantCulture, out int version))
            {
                continue;
            }

            string description = Path.GetFileNameWithoutExtension(fileName[(underscore + 1)..]);
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            using StreamReader reader = new(stream);
            string sql = reader.ReadToEnd();
            result.Add((version, description, sql));
        }

        result.Sort((a, b) => a.Version.CompareTo(b.Version));
        return result;
    }
}
