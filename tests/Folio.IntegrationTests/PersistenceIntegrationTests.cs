using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class PersistenceIntegrationTests
{
    private static RedactedLogger CreateTestLogger() => new(NullLogger.Instance);

    [Fact]
    public async Task Migrator_EnforcesWalFullSyncForeignKeys_AndIsIdempotent()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioDbTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            AppDataPaths paths = new(tempDir);
            SqliteConnectionFactory factory = new(paths.DatabasePath);
            DatabaseMigrator migrator = new(factory, CreateTestLogger());

            int currentVersion = await migrator.InitializeAndMigrateAsync(CancellationToken.None);
            int versionAgain = await migrator.InitializeAndMigrateAsync(CancellationToken.None);

            Assert.Equal(2, currentVersion);
            Assert.Equal(2, versionAgain);

            await using SqliteConnection conn = await factory.OpenConnectionAsync(CancellationToken.None);

            Assert.Equal("wal", await ScalarStringAsync(conn, "PRAGMA journal_mode;"));
            Assert.Equal(2L, await ScalarLongAsync(conn, "PRAGMA synchronous;"));
            Assert.Equal(1L, await ScalarLongAsync(conn, "PRAGMA foreign_keys;"));
            Assert.Equal(5000L, await ScalarLongAsync(conn, "PRAGMA busy_timeout;"));

            string[] expectedTables =
            [
                "SchemaVersion",
                "RootFolder",
                "ScanSession",
                "DuplicateGroup",
                "ScannedFile",
                "ClassificationResult",
                "OrganisationBatch",
                "JournalEntry"
            ];

            foreach (string table in expectedTables)
            {
                await using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
                cmd.Parameters.AddWithValue("$name", table);
                long count = Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                Assert.Equal(1L, count);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Repositories_Upsert1000FilesAtomically_AndEnforceForeignKeys()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioRepoTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            AppDataPaths paths = new(tempDir);
            SqliteConnectionFactory factory = new(paths.DatabasePath);
            DatabaseMigrator migrator = new(factory, CreateTestLogger());
            await migrator.InitializeAndMigrateAsync(CancellationToken.None);

            RootFolderRepository rootRepo = new(factory);
            ScanSessionRepository sessionRepo = new(factory);
            ScannedFileRepository fileRepo = new(factory);

            RootFolder root = await rootRepo.AddOrEnableAsync(@"\\?\C:\SamplePhotos", "SamplePhotos", CancellationToken.None);
            ScanSession session = new(
                Guid.NewGuid(),
                root.Id,
                ScanSessionStatus.Running,
                0,
                0,
                0,
                0,
                DateTimeOffset.UtcNow,
                null);
            await sessionRepo.CreateAsync(session, CancellationToken.None);

            List<ScannedFile> batch = new(1000);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            for (int i = 0; i < 1000; i++)
            {
                batch.Add(new ScannedFile(
                    Guid.NewGuid(),
                    session.Id,
                    root.Id,
                    $@"\\?\C:\SamplePhotos\img_{i:D4}.jpg",
                    $"img_{i:D4}.jpg",
                    $"img_{i:D4}.jpg",
                    ".jpg",
                    MediaKind.Miscellaneous,
                    "UNINSPECTED",
                    false,
                    1024 + i,
                    now,
                    now,
                    VolumeSerialNumber: 0xABCD1234u,
                    FileIndex: ulong.MaxValue - (ulong)i,
                    Sha256Hex: null,
                    DuplicateGroupId: null,
                    DurationSeconds: null,
                    ThumbnailKey: null,
                    ExifSummaryJson: null,
                    ScanStatus: FileScanStatus.Discovered,
                    ErrorCode: null,
                    DiscoveredAtUtc: now));
            }

            await fileRepo.UpsertBatchAsync(batch, CancellationToken.None);

            FileLibrarySummary summary = await fileRepo.GetSummaryAsync(CancellationToken.None);
            Assert.Equal(1000L, summary.TotalFiles);

            IReadOnlyList<ScannedFile> recent = await fileRepo.GetRecentAsync(10, CancellationToken.None);
            Assert.Equal(10, recent.Count);
            Assert.Equal(ulong.MaxValue, recent[0].FileIndex);

            // Foreign key constraint must reject orphaned ScanSessionId
            ScannedFile invalidFkFile = batch[0] with
            {
                Id = Guid.NewGuid(),
                ScanSessionId = Guid.NewGuid(),
                CanonicalPath = @"\\?\C:\SamplePhotos\orphan.jpg"
            };
            await Assert.ThrowsAsync<SqliteException>(() =>
                fileRepo.UpsertBatchAsync([invalidFkFile], CancellationToken.None));

            // Total file count must remain unchanged after failed batch
            FileLibrarySummary afterFailed = await fileRepo.GetSummaryAsync(CancellationToken.None);
            Assert.Equal(1000L, afterFailed.TotalFiles);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
