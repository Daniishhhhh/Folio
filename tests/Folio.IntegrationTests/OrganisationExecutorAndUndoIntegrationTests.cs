using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

public sealed class OrganisationExecutorAndUndoIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _destDir;
    private readonly string _dbRoot;

    public OrganisationExecutorAndUndoIntegrationTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_exec_int_").FullName;
        _sourceDir = Path.Join(_tempRoot, "Source");
        _destDir = Path.Join(_tempRoot, "Destination");
        _dbRoot = Path.Join(_tempRoot, "Db");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_destDir);
        Directory.CreateDirectory(_dbRoot);
    }

    [Fact]
    public async Task CopyMode_PlansExecutesAndVerifiesAll5FilesWithOriginalsUntouched()
    {
        Dictionary<string, string> originalHashes = await CreateKnownPhotosAsync(5);

        (ScanSession session, var planner, var executor, _, var batchRepo) = await BuildPipelineAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(OrganisationMode.Copy, _destDir),
            CancellationToken.None);

        Assert.Equal(BatchStatus.PreFlightValidated, plan.Batch.Status);
        Assert.Equal(5, plan.Batch.PlannedFileCount);

        ExecutionResult result = await executor.ExecuteAsync(plan.Batch.Id, progress: null, CancellationToken.None);

        Assert.Equal(BatchStatus.Completed, result.Batch.Status);
        Assert.Equal(5, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);

        // Source files untouched in Copy mode.
        foreach (string srcPath in originalHashes.Keys)
        {
            Assert.True(File.Exists(srcPath));
        }

        IReadOnlyList<JournalEntry> entries = await batchRepo.GetJournalEntriesForBatchAsync(plan.Batch.Id, CancellationToken.None);
        Assert.Equal(5, entries.Count);

        foreach (JournalEntry entry in entries)
        {
            Assert.Equal(JournalEntryStatus.Verified, entry.Status);
            Assert.NotNull(entry.ExecutedAtUtc);
            Assert.NotNull(entry.VerifiedAtUtc);
            string destFile = entry.ActualDestCanonicalPath ?? entry.PlannedDestCanonicalPath;
            Assert.True(File.Exists(destFile));
            string actualDestHash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(destFile)));
            Assert.Equal(entry.SourceSha256Hex, actualDestHash);
        }
    }

    [Fact]
    public async Task MoveMode_DeletesSourcesAfterShaVerify_AndUndoRestoresAllFilesBackToOriginals()
    {
        Dictionary<string, string> originalHashes = await CreateKnownPhotosAsync(5);

        (ScanSession session, var planner, var executor, var undoService, var batchRepo) = await BuildPipelineAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(OrganisationMode.Move, _destDir),
            CancellationToken.None);

        ExecutionResult execResult = await executor.ExecuteAsync(plan.Batch.Id, progress: null, CancellationToken.None);

        Assert.Equal(BatchStatus.Completed, execResult.Batch.Status);
        Assert.Equal(5, execResult.SucceededCount);
        Assert.Equal(0, execResult.FailedCount);

        IReadOnlyList<JournalEntry> entriesAfterMove =
            await batchRepo.GetJournalEntriesForBatchAsync(plan.Batch.Id, CancellationToken.None);

        foreach (JournalEntry entry in entriesAfterMove)
        {
            Assert.Equal(JournalEntryStatus.Verified, entry.Status);
            Assert.False(File.Exists(entry.SourceCanonicalPath), "Move source should be removed after verification.");
            string destFile = entry.ActualDestCanonicalPath ?? entry.PlannedDestCanonicalPath;
            Assert.True(File.Exists(destFile));
            string actualDestHash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(destFile)));
            Assert.Equal(entry.SourceSha256Hex, actualDestHash);
        }

        UndoResult undoResult = await undoService.UndoAsync(plan.Batch.Id, progress: null, CancellationToken.None);

        Assert.Equal(BatchStatus.Undone, undoResult.FinalStatus);
        Assert.Equal(5, undoResult.FilesRestored);
        Assert.Equal(0, undoResult.FilesSkipped);
        Assert.Equal(0, undoResult.FilesFailed);

        IReadOnlyList<JournalEntry> entriesAfterUndo =
            await batchRepo.GetJournalEntriesForBatchAsync(plan.Batch.Id, CancellationToken.None);

        foreach (JournalEntry entry in entriesAfterUndo)
        {
            Assert.Equal(JournalEntryStatus.RolledBack, entry.Status);
            Assert.Equal(JournalUndoStatus.Undone, entry.UndoStatus);
            Assert.True(File.Exists(entry.SourceCanonicalPath));
            string destFile = entry.ActualDestCanonicalPath ?? entry.PlannedDestCanonicalPath;
            Assert.False(File.Exists(destFile));

            string restoredSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(entry.SourceCanonicalPath)));
            Assert.Equal(entry.SourceSha256Hex, restoredSha);
        }
    }

    [Fact]
    public async Task MidBatchCancellation_AfterTwoFiles_LeavesPartialFailureAndPreservesPlannedEntries()
    {
        await CreateKnownPhotosAsync(5);

        (ScanSession session, var planner, _, _, var batchRepo) = await BuildPipelineAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(OrganisationMode.Copy, _destDir),
            CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var interceptRepo = new CancelAfterVerifiedRepository(batchRepo, triggerAfterCount: 2, cts);
        var logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(new AppDataPaths(_dbRoot).DatabasePath);
        var executor = new OrganisationBatchExecutor(
            interceptRepo,
            new ScanSessionRepository(factory),
            new RootFolderRepository(factory),
            new ClassificationResultRepository(factory),
            logger);

        ExecutionResult result = await executor.ExecuteAsync(plan.Batch.Id, progress: null, cts.Token);

        Assert.Equal(BatchStatus.PartialFailure, result.Batch.Status);
        Assert.Equal(2, result.SucceededCount);

        IReadOnlyList<JournalEntry> entries = await batchRepo.GetJournalEntriesForBatchAsync(plan.Batch.Id, CancellationToken.None);
        Assert.Equal(5, entries.Count);
        Assert.Equal(2, entries.Count(e => e.Status == JournalEntryStatus.Verified));
        Assert.Equal(3, entries.Count(e => e.Status == JournalEntryStatus.Planned));
    }

    private sealed class CancelAfterVerifiedRepository : IOrganisationBatchRepository
    {
        private readonly IOrganisationBatchRepository _inner;
        private readonly int _triggerAfterCount;
        private readonly CancellationTokenSource _cts;
        private int _verifiedCount;

        public CancelAfterVerifiedRepository(IOrganisationBatchRepository inner, int triggerAfterCount, CancellationTokenSource cts)
        {
            _inner = inner;
            _triggerAfterCount = triggerAfterCount;
            _cts = cts;
        }

        public Task InsertBatchAsync(OrganisationBatch batch, CancellationToken cancellationToken) =>
            _inner.InsertBatchAsync(batch, cancellationToken);

        public Task UpdateBatchStatusAsync(Guid batchId, BatchStatus status, int completedFileCount, int failedFileCount, DateTimeOffset? approvedAtUtc, DateTimeOffset? completedAtUtc, DateTimeOffset? undoneAtUtc, CancellationToken cancellationToken) =>
            _inner.UpdateBatchStatusAsync(batchId, status, completedFileCount, failedFileCount, approvedAtUtc, completedAtUtc, undoneAtUtc, cancellationToken);

        public Task MarkBatchValidatedAsync(Guid batchId, int plannedFileCount, long totalPlannedBytes, CancellationToken cancellationToken) =>
            _inner.MarkBatchValidatedAsync(batchId, plannedFileCount, totalPlannedBytes, cancellationToken);

        public Task<OrganisationBatch?> GetBatchByIdAsync(Guid batchId, CancellationToken cancellationToken) =>
            _inner.GetBatchByIdAsync(batchId, cancellationToken);

        public Task<IReadOnlyList<OrganisationBatch>> GetHistoryBatchesAsync(CancellationToken cancellationToken) =>
            _inner.GetHistoryBatchesAsync(cancellationToken);

        public Task DeleteBatchAsync(Guid batchId, CancellationToken cancellationToken) =>
            _inner.DeleteBatchAsync(batchId, cancellationToken);

        public Task InsertJournalEntriesAsync(IReadOnlyList<JournalEntry> entries, CancellationToken cancellationToken) =>
            _inner.InsertJournalEntriesAsync(entries, cancellationToken);

        public Task<IReadOnlyList<JournalEntry>> GetJournalEntriesForBatchAsync(Guid batchId, CancellationToken cancellationToken) =>
            _inner.GetJournalEntriesForBatchAsync(batchId, cancellationToken);

        public async Task UpdateJournalEntryStateAsync(Guid entryId, JournalEntryStatus status, string? actualDestCanonicalPath, bool collisionRenamed, string? errorCode, JournalUndoStatus? undoStatus, DateTimeOffset? executedAtUtc, DateTimeOffset? verifiedAtUtc, CancellationToken cancellationToken)
        {
            await _inner.UpdateJournalEntryStateAsync(entryId, status, actualDestCanonicalPath, collisionRenamed, errorCode, undoStatus, executedAtUtc, verifiedAtUtc, cancellationToken).ConfigureAwait(false);
            if (status == JournalEntryStatus.Verified && Interlocked.Increment(ref _verifiedCount) >= _triggerAfterCount)
            {
                _cts.Cancel();
            }
        }

        public Task UpdateJournalEntrySourceHashAsync(Guid entryId, string sourceSha256Hex, CancellationToken cancellationToken) =>
            _inner.UpdateJournalEntrySourceHashAsync(entryId, sourceSha256Hex, cancellationToken);
    }

    private async Task<Dictionary<string, string>> CreateKnownPhotosAsync(int count)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string filePath = Path.Join(_sourceDir, $"shot_{i:D2}.bmp");
            byte[] data = CreateUniqueBmp(300, 200, (byte)(30 + i * 25));
            await File.WriteAllBytesAsync(filePath, data);
            hashes[filePath] = Convert.ToHexStringLower(SHA256.HashData(data));
        }

        return hashes;
    }

    private async Task<(
        ScanSession Session,
        OrganisationBatchPlanner Planner,
        OrganisationBatchExecutor Executor,
        UndoService UndoService,
        IOrganisationBatchRepository BatchRepo)> BuildPipelineAsync()
    {
        var paths = new AppDataPaths(_dbRoot);
        var logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);
        var dupRepo = new DuplicateGroupRepository(factory);
        var batchRepo = new OrganisationBatchRepository(factory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_sourceDir, "Source", CancellationToken.None);
        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);
        var dupService = new DuplicateDetectionService(sessionRepo, rootRepo, fileRepo, dupRepo, logger);
        var inspector = new MediaClassificationOrchestrator(
            new MagicByteInspector(),
            new ImageMetadataExtractor(),
            new VideoMetadataExtractor(),
            fileRepo,
            classRepo,
            logger);
        var orchestrator = new ScanOrchestrator(scanner, inspector, logger, dupService);
        ScanOrchestrationSummary scanSummary = await orchestrator.ExecuteScanAsync(root, new ScanOptions(), null, CancellationToken.None);

        var planner = new OrganisationBatchPlanner(sessionRepo, rootRepo, fileRepo, classRepo, dupRepo, batchRepo, logger);
        var executor = new OrganisationBatchExecutor(batchRepo, sessionRepo, rootRepo, classRepo, logger);
        var undoService = new UndoService(batchRepo, logger);
        return (scanSummary.Session, planner, executor, undoService, batchRepo);
    }

    private static byte[] CreateUniqueBmp(int width, int height, byte seed)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int fileSize = 54 + pixelBytes;
        byte[] bmp = new byte[fileSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(height).CopyTo(bmp, 22);
        BitConverter.GetBytes((short)1).CopyTo(bmp, 26);
        BitConverter.GetBytes((short)24).CopyTo(bmp, 28);
        BitConverter.GetBytes(pixelBytes).CopyTo(bmp, 34);

        for (int i = 54; i < bmp.Length; i += 3)
        {
            bmp[i] = seed;
            bmp[i + 1] = (byte)(seed + 17);
        }

        return bmp;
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
