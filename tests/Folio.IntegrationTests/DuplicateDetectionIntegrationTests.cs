using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaInspect;
using Folio.Organisation;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class DuplicateDetectionIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mediaRoot;
    private readonly string _dbPath;

    public DuplicateDetectionIntegrationTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_dup_int_").FullName;
        _mediaRoot = Path.Join(_tempRoot, "Media");
        Directory.CreateDirectory(_mediaRoot);
        _dbPath = Path.Join(_tempRoot, "index.db");
    }

    [Fact]
    public async Task DetectDuplicates_GroupsThreeIdentical1KbFilesWithoutDeletingOrMisgroupingSameSizeDiffContent()
    {
        byte[] identical1Kb = new byte[1024];
        byte[] diff1KbA = new byte[1024];
        byte[] diff1KbB = new byte[1024];
        byte[] unique2Kb = new byte[2048];

        for (int i = 0; i < 1024; i++)
        {
            identical1Kb[i] = (byte)(i & 0xFF);
            diff1KbA[i] = (byte)((i * 7 + 3) & 0xFF);
            diff1KbB[i] = (byte)((i * 13 + 9) & 0xFF);
        }

        for (int i = 0; i < 2048; i++)
        {
            unique2Kb[i] = 0x5A;
        }

        string subDir = Path.Join(_mediaRoot, "NestedBackup");
        Directory.CreateDirectory(subDir);

        string dup1 = Path.Join(_mediaRoot, "copy_1.bin");
        string dup2 = Path.Join(_mediaRoot, "copy_2.bin");
        string dup3 = Path.Join(subDir, "copy_3.bin");
        string sameSizeA = Path.Join(_mediaRoot, "diff_a.bin");
        string sameSizeB = Path.Join(_mediaRoot, "diff_b.bin");
        string unique = Path.Join(_mediaRoot, "unique.bin");

        await File.WriteAllBytesAsync(dup1, identical1Kb);
        await File.WriteAllBytesAsync(dup2, identical1Kb);
        await File.WriteAllBytesAsync(dup3, identical1Kb);
        await File.WriteAllBytesAsync(sameSizeA, diff1KbA);
        await File.WriteAllBytesAsync(sameSizeB, diff1KbB);
        await File.WriteAllBytesAsync(unique, unique2Kb);

        IRedactedLogger logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);
        var dupGroupRepo = new DuplicateGroupRepository(factory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_mediaRoot, "Media", CancellationToken.None);

        var dupService = new DuplicateDetectionService(sessionRepo, rootRepo, fileRepo, dupGroupRepo, logger);
        var orchestrator = new ScanOrchestrator(
            new FolderScannerService(sessionRepo, fileRepo, logger),
            new MediaClassificationOrchestrator(
                new MagicByteInspector(),
                new ImageMetadataExtractor(),
                new VideoMetadataExtractor(),
                fileRepo,
                classRepo,
                logger),
            logger,
            dupService);

        var stagesObserved = new List<DuplicateDetectionStage>();
        var progress = new SyncProgress<ScanOrchestrationProgress>(p =>
        {
            if (p.DuplicateProgress is DuplicateDetectionProgress dp)
            {
                stagesObserved.Add(dp.Stage);
            }
        });

        ScanOrchestrationSummary summary = await orchestrator.ExecuteScanAsync(
            root,
            new ScanOptions(),
            progress,
            CancellationToken.None);

        Assert.Equal(ScanSessionStatus.Completed, summary.Session.Status);
        Assert.NotNull(summary.DuplicateSummary);

        DuplicateSummary dupSummary = summary.DuplicateSummary!;
        Assert.Equal(5, dupSummary.TotalCandidatesInspected);
        Assert.Equal(5, dupSummary.TotalHashesComputed);
        Assert.Equal(1, dupSummary.TotalDuplicateGroups);
        Assert.Equal(2 * 1024L, dupSummary.TotalWastedBytes);
        Assert.Empty(dupSummary.HashErrors);
        Assert.Contains(DuplicateDetectionStage.SizeCandidatesIdentified, stagesObserved);
        Assert.Contains(DuplicateDetectionStage.GroupsFormed, stagesObserved);

        // Verify SQLite rows directly.
        IReadOnlyList<ScannedFile> allFiles = await fileRepo.GetRecentAsync(20, CancellationToken.None);
        Assert.Equal(6, allFiles.Count);

        ScannedFile? uniqueRow = allFiles.FirstOrDefault(f => f.FileName == "unique.bin");
        Assert.NotNull(uniqueRow);
        Assert.Null(uniqueRow!.Sha256Hex);
        Assert.Null(uniqueRow.DuplicateGroupId);

        ScannedFile? diffARow = allFiles.FirstOrDefault(f => f.FileName == "diff_a.bin");
        ScannedFile? diffBRow = allFiles.FirstOrDefault(f => f.FileName == "diff_b.bin");
        Assert.NotNull(diffARow?.Sha256Hex);
        Assert.NotNull(diffBRow?.Sha256Hex);
        Assert.NotEqual(diffARow!.Sha256Hex, diffBRow!.Sha256Hex);
        Assert.Null(diffARow.DuplicateGroupId);
        Assert.Null(diffBRow.DuplicateGroupId);

        List<ScannedFile> copyRows = allFiles.Where(f => f.FileName.StartsWith("copy_", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, copyRows.Count);
        Assert.All(copyRows, f => Assert.NotNull(f.DuplicateGroupId));
        Guid groupId = copyRows[0].DuplicateGroupId!.Value;
        Assert.All(copyRows, f => Assert.Equal(groupId, f.DuplicateGroupId));

        await using SqliteConnection conn = await factory.OpenConnectionAsync(CancellationToken.None);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FileCount, ByteSize FROM DuplicateGroup WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", groupId.ToString("N"));
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(CancellationToken.None);
        Assert.True(await reader.ReadAsync(CancellationToken.None));
        Assert.Equal(3L, reader.GetInt64(0));
        Assert.Equal(1024L, reader.GetInt64(1));

        // Verify zero source modifications or deletions.
        Assert.Equal(identical1Kb, await File.ReadAllBytesAsync(dup1));
        Assert.Equal(identical1Kb, await File.ReadAllBytesAsync(dup2));
        Assert.Equal(identical1Kb, await File.ReadAllBytesAsync(dup3));
        Assert.Equal(diff1KbA, await File.ReadAllBytesAsync(sameSizeA));
        Assert.Equal(diff1KbB, await File.ReadAllBytesAsync(sameSizeB));
        Assert.Equal(unique2Kb, await File.ReadAllBytesAsync(unique));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
