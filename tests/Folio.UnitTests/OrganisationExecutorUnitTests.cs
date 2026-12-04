using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Organisation;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.UnitTests;

public sealed class OrganisationExecutorUnitTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _destDir;
    private readonly string _dbRoot;

    public OrganisationExecutorUnitTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_exec_unit_").FullName;
        _sourceDir = Path.Join(_tempRoot, "Src");
        _destDir = Path.Join(_tempRoot, "Dst");
        _dbRoot = Path.Join(_tempRoot, "Db");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_destDir);
        Directory.CreateDirectory(_dbRoot);
    }

    [Fact]
    public void IsCrossVolume_ComparesVolumeSerialNumbersAccurately()
    {
        Assert.False(OrganisationBatchExecutor.IsCrossVolume(0xAABB1122u, 0xAABB1122u));
        Assert.True(OrganisationBatchExecutor.IsCrossVolume(0xAABB1122u, 0xCCDD3344u));
    }

    [Fact]
    public async Task ExecuteAsync_WhenPostCopySha256Mismatches_MarksEntryFailedAndRemovesCorruptDestinationFile()
    {
        (
            ScanSessionRepository sessionRepo,
            RootFolderRepository rootRepo,
            _,
            ClassificationResultRepository classRepo,
            OrganisationBatchRepository batchRepo,
            RedactedLogger logger,
            Guid batchId,
            string destFilePath) = await PrepareSingleEntryBatchAsync(OrganisationMode.Copy);

        var executor = new OrganisationBatchExecutor(
            batchRepo,
            sessionRepo,
            rootRepo,
            classRepo,
            logger,
            async (sourceHandle, destinationPath, ct) =>
            {
                await using (var fs = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await fs.WriteAsync(Encoding.ASCII.GetBytes("corrupt-dest-bytes"), ct);
                }

                // Return wrong SHA-256 hash simulating post-copy corruption!
                return new string('f', 64);
            });

        ExecutionResult result = await executor.ExecuteAsync(batchId, progress: null, CancellationToken.None);

        Assert.Equal(BatchStatus.Failed, result.Batch.Status);
        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.False(File.Exists(destFilePath));

        IReadOnlyList<JournalEntry> entries = await batchRepo.GetJournalEntriesForBatchAsync(batchId, CancellationToken.None);
        Assert.Single(entries);
        Assert.Equal(JournalEntryStatus.Failed, entries[0].Status);
        Assert.Equal("ERR_SHA256_MISMATCH", entries[0].ErrorCode);
    }

    [Fact]
    public async Task UndoAsync_WhenDestinationFileModifiedAfterMove_SkipsWithoutOverwriting()
    {
        (
            _,
            _,
            _,
            _,
            OrganisationBatchRepository batchRepo,
            RedactedLogger logger,
            Guid batchId,
            string destFilePath) = await PrepareSingleEntryBatchAsync(OrganisationMode.Move, simulateAlreadyMoved: true);

        await File.WriteAllBytesAsync(destFilePath, Encoding.UTF8.GetBytes("user-edited-after-move"));

        var undoService = new UndoService(batchRepo, logger);
        UndoResult undoResult = await undoService.UndoAsync(batchId, progress: null, CancellationToken.None);

        Assert.Equal(0, undoResult.FilesRestored);
        Assert.Equal(1, undoResult.FilesSkipped);
        Assert.True(File.Exists(destFilePath));

        IReadOnlyList<JournalEntry> entries = await batchRepo.GetJournalEntriesForBatchAsync(batchId, CancellationToken.None);
        Assert.Equal(JournalUndoStatus.UndoSkippedModified, entries[0].UndoStatus);
    }

    private async Task<(
        ScanSessionRepository SessionRepo,
        RootFolderRepository RootRepo,
        ScannedFileRepository FileRepo,
        ClassificationResultRepository ClassRepo,
        OrganisationBatchRepository BatchRepo,
        RedactedLogger Logger,
        Guid BatchId,
        string DestFilePath)> PrepareSingleEntryBatchAsync(OrganisationMode mode, bool simulateAlreadyMoved = false)
    {
        var paths = new AppDataPaths(_dbRoot);
        var logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);
        var batchRepo = new OrganisationBatchRepository(factory);

        byte[] content = Encoding.UTF8.GetBytes("known-original-payload-bytes");
        string srcPath = Path.Join(_sourceDir, "item.txt");
        if (!simulateAlreadyMoved)
        {
            await File.WriteAllBytesAsync(srcPath, content);
        }

        string destPath = Path.Join(_destDir, "item.txt");
        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(content));

        var inspector = new PathGuard([]);
        inspector.TryInspectRootCandidate(_sourceDir, allowReparsePoints: false, out PathGuardResult rootGuard);
        RootFolder root = await rootRepo.AddOrEnableAsync(rootGuard.CanonicalPath!, "Src", CancellationToken.None);

        var session = new ScanSession(
            Guid.NewGuid(),
            root.Id,
            ScanSessionStatus.Completed,
            1,
            1,
            0,
            0,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        await sessionRepo.CreateAsync(session, CancellationToken.None);

        uint volSerial = 0;
        ulong fileIndex = 0;
        if (!simulateAlreadyMoved)
        {
            var fileGuard = new PathGuard([root.CanonicalPath], false);
            Assert.True(fileGuard.TryResolveSafe(srcPath, false, out PathGuardResult fg));
            srcPath = fg.CanonicalPath!;
            volSerial = fg.Identity!.VolumeSerialNumber;
            fileIndex = fg.Identity!.FileIndex;
        }

        var scanned = new ScannedFile(
            Guid.NewGuid(),
            session.Id,
            root.Id,
            srcPath,
            "item.txt",
            "item.txt",
            ".txt",
            MediaKind.Miscellaneous,
            "UNKNOWN",
            false,
            content.Length,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            volSerial,
            fileIndex,
            expectedHash,
            null,
            null,
            null,
            null,
            FileScanStatus.Inspected,
            null,
            DateTimeOffset.UtcNow);
        await fileRepo.UpsertBatchAsync([scanned], CancellationToken.None);

        var batchId = Guid.NewGuid();
        var batch = new OrganisationBatch(
            batchId,
            mode,
            _destDir,
            simulateAlreadyMoved ? BatchStatus.Completed : BatchStatus.PreFlightValidated,
            1,
            simulateAlreadyMoved ? 1 : 0,
            0,
            content.Length,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            simulateAlreadyMoved ? DateTimeOffset.UtcNow : null,
            null);
        await batchRepo.InsertBatchAsync(batch, CancellationToken.None);

        var entry = new JournalEntry(
            Guid.NewGuid(),
            batchId,
            scanned.Id,
            mode,
            srcPath,
            volSerial,
            fileIndex,
            expectedHash,
            content.Length,
            destPath,
            simulateAlreadyMoved ? destPath : null,
            CollisionRenamed: false,
            simulateAlreadyMoved ? JournalEntryStatus.Verified : JournalEntryStatus.Planned,
            ErrorCode: null,
            DateTimeOffset.UtcNow);
        await batchRepo.InsertJournalEntriesAsync([entry], CancellationToken.None);

        return (sessionRepo, rootRepo, fileRepo, classRepo, batchRepo, logger, batchId, destPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
