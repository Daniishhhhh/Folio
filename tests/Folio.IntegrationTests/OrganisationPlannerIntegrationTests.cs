using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

public sealed class OrganisationPlannerIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _destDir;
    private readonly string _dbRoot;

    public OrganisationPlannerIntegrationTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_plan_int_").FullName;
        _sourceDir = Path.Join(_tempRoot, "Source");
        _destDir = Path.Join(_tempRoot, "Destination");
        _dbRoot = Path.Join(_tempRoot, "Db");

        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_destDir);
        Directory.CreateDirectory(_dbRoot);
    }

    [Fact]
    public async Task PlanAsync_DestinationInsideSource_ReturnsHardErrorAndBatchStatusFailed()
    {
        string nestedDest = Path.Join(_sourceDir, "NestedOrganised");
        Directory.CreateDirectory(nestedDest);

        await File.WriteAllBytesAsync(Path.Join(_sourceDir, "pic1.bmp"), CreateBmp(300, 200));

        (ScanSession session, OrganisationBatchPlanner planner, IOrganisationBatchRepository batchRepo) =
            await ScanSourceAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(OrganisationMode.Copy, nestedDest),
            CancellationToken.None);

        Assert.Equal(BatchStatus.Failed, plan.Batch.Status);
        Assert.Contains(plan.Errors, e => e.Kind == PreFlightErrorKind.DestinationInsideSource);

        OrganisationBatch? persisted = await batchRepo.GetBatchByIdAsync(plan.Batch.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(BatchStatus.Failed, persisted!.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(nestedDest));
    }

    [Fact]
    public async Task PlanAsync_ValidSession_CreatesJournalEntriesWithPlanTimeSha256AndZeroFilesCreatedAtDestination()
    {
        string subA = Path.Join(_sourceDir, "CamA");
        string subB = Path.Join(_sourceDir, "CamB");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        // Two distinct files sharing the same filename across subfolders -> resolves collision to _1 cleanly.
        await File.WriteAllBytesAsync(Path.Join(subA, "IMG_001.bmp"), CreateBmp(300, 200, blue: 10));
        await File.WriteAllBytesAsync(Path.Join(subB, "IMG_001.bmp"), CreateBmp(300, 200, blue: 240));
        await File.WriteAllTextAsync(Path.Join(_sourceDir, "notes.pdf"), "%PDF-1.4 sample doc", Encoding.ASCII);

        (ScanSession session, OrganisationBatchPlanner planner, IOrganisationBatchRepository batchRepo) =
            await ScanSourceAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(
                OrganisationMode.Copy,
                _destDir,
                IncludePhotos: true,
                IncludeVideos: true,
                IncludeDuplicates: true,
                IncludeDocuments: true,
                IncludeOther: true),
            CancellationToken.None);

        Assert.Empty(plan.Errors);
        Assert.Equal(BatchStatus.PreFlightValidated, plan.Batch.Status);
        Assert.Equal(3, plan.TotalFiles);
        Assert.Equal(3, plan.Batch.PlannedFileCount);
        Assert.Single(plan.CollisionRenames);

        IReadOnlyList<JournalEntry> entries = await batchRepo.GetJournalEntriesForBatchAsync(plan.Batch.Id, CancellationToken.None);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.Equal(JournalEntryStatus.Planned, e.Status);
            Assert.Equal(64, e.SourceSha256Hex.Length);
        });
        Assert.Contains(entries, e => e.CollisionRenamed && e.PlannedDestCanonicalPath.EndsWith("IMG_001_1.bmp", StringComparison.Ordinal));

        // Verify Planner does NOT touch or create any files/folders in DestinationRoot.
        Assert.Empty(Directory.EnumerateFileSystemEntries(_destDir));
    }

    [Fact]
    public async Task PlanAsync_When999PreExistingCollisionsAtDestination_ExcludesFileAsConflictUnresolvable()
    {
        await File.WriteAllBytesAsync(Path.Join(_sourceDir, "clash.bmp"), CreateBmp(300, 200));

        string clashTargetDir = Path.Join(_destDir, OrganisationBatchPlanner.RootSubfolderName, "Photos", "Review_Required");
        Directory.CreateDirectory(clashTargetDir);
        File.WriteAllBytes(Path.Join(clashTargetDir, "clash.bmp"), [1]);
        for (int n = 1; n <= OrganisationBatchPlanner.MaxCollisionSuffix; n++)
        {
            File.WriteAllBytes(Path.Join(clashTargetDir, $"clash_{n}.bmp"), [1]);
        }

        (ScanSession session, OrganisationBatchPlanner planner, _) = await ScanSourceAsync();

        OrganisationPlanResult plan = await planner.PlanAsync(
            session.Id,
            new OrganisationOptions(OrganisationMode.Copy, _destDir),
            CancellationToken.None);

        Assert.Equal(1, plan.ConflictUnresolvableCount);
        Assert.Equal(0, plan.Batch.PlannedFileCount);
        Assert.Equal(BatchStatus.PreFlightValidated, plan.Batch.Status);
    }

    private async Task<(ScanSession Session, OrganisationBatchPlanner Planner, IOrganisationBatchRepository BatchRepo)> ScanSourceAsync()
    {
        var paths = new AppDataPaths(_dbRoot);
        var logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        var migrator = new DatabaseMigrator(factory, logger);
        await migrator.InitializeAndMigrateAsync(CancellationToken.None);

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
        var scanOrchestrator = new ScanOrchestrator(scanner, inspector, logger, dupService);
        ScanOrchestrationSummary scanSummary = await scanOrchestrator.ExecuteScanAsync(root, new ScanOptions(), null, CancellationToken.None);

        var planner = new OrganisationBatchPlanner(sessionRepo, rootRepo, fileRepo, classRepo, dupRepo, batchRepo, logger);
        return (scanSummary.Session, planner, batchRepo);
    }

    private static byte[] CreateBmp(int width, int height, byte blue = 120)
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
            bmp[i] = blue;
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
