using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaInspect;
using Folio.MediaWorker;
using Folio.Organisation;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Folio.IntegrationTests;

/// <summary>
/// Process-relative throughput benchmarks for scanner traversal, WIC named-pipe thumbnailing,
/// duplicate detection, and transactional copy execution (Task 5.5A).
/// </summary>
[Trait("Category", "Performance")]
public sealed class PerformanceBenchmarks : IDisposable
{
    private readonly string _tempRoot;
    private readonly ITestOutputHelper _output;

    public PerformanceBenchmarks(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Directory.CreateTempSubdirectory("folio_perf_").FullName;
    }

    [Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]
    public async Task Benchmark1_ScannerThroughput_1000SyntheticFiles_Under10SecondsAnd50MbDelta()
    {
        string scanDir = Path.Join(_tempRoot, "ScanTree");
        string dbDir = Path.Join(_tempRoot, "ScanDb");
        Directory.CreateDirectory(scanDir);
        Directory.CreateDirectory(dbDir);

        for (int i = 0; i < 1000; i++)
        {
            string sub = Path.Join(scanDir, string.Create(CultureInfo.InvariantCulture, $"folder_{i / 50:D2}"));
            Directory.CreateDirectory(sub);
            string ext = (i % 4) switch
            {
                0 => ".jpg",
                1 => ".png",
                2 => ".mp4",
                _ => ".pdf",
            };
            await File.WriteAllBytesAsync(Path.Join(sub, string.Create(CultureInfo.InvariantCulture, $"IMG_{i:D4}{ext}")), []);
        }

        (SqliteConnectionFactory factory, RedactedLogger logger) = await InitializeDatabaseAsync(dbDir);
        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);

        var pathGuard = new PathGuard([]);
        Assert.True(pathGuard.TryInspectRootCandidate(scanDir, false, out PathGuardResult rootCheck));
        RootFolder root = await rootRepo.AddOrEnableAsync(rootCheck.CanonicalPath!, "ScanTree", CancellationToken.None);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baselineMem = GC.GetTotalMemory(true);
        long peakMem = baselineMem;

        var sw = Stopwatch.StartNew();
        ScanSession result = await scanner.ScanAsync(root, new ScanOptions(), progress: null, CancellationToken.None);
        sw.Stop();

        peakMem = Math.Max(peakMem, GC.GetTotalMemory(false));
        long deltaBytes = Math.Max(0L, peakMem - baselineMem);

        _output.WriteLine($"Benchmark 1 (Scan 1000 files): {sw.Elapsed.TotalMilliseconds:F1} ms, Managed Delta: {deltaBytes / (1024.0 * 1024.0):F2} MB");

        Assert.Equal(ScanSessionStatus.Completed, result.Status);
        Assert.Equal(1000, result.DiscoveredCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Scan exceeded 10s budget: {sw.Elapsed}");
        Assert.True(deltaBytes < 50L * 1024L * 1024L, $"Managed memory delta exceeded 50 MB: {deltaBytes}");
    }

    [Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]
    public async Task Benchmark2_ThumbnailPipelineThroughput_100SequentialJpegs_Under30Seconds()
    {
        string thumbDir = Path.Join(_tempRoot, "Thumbs");
        Directory.CreateDirectory(thumbDir);

        string seedBmpPath = Path.Join(thumbDir, "seed.bmp");
        await File.WriteAllBytesAsync(seedBmpPath, CreateSolidRedBmp(100, 100));

        // Synthesize a valid 100x100 red JPEG via WIC once for the 100-item JPEG benchmark.
        var localGen = new ThumbnailGenerator();
        ThumbnailResponse seedJpeg = await localGen.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), seedBmpPath, 100, DetectedType.Bmp),
            CancellationToken.None);
        Assert.True(seedJpeg.Success && seedJpeg.JpegBytes is not null);

        string jpegPath = Path.Join(thumbDir, "red_100x100.jpg");
        await File.WriteAllBytesAsync(jpegPath, seedJpeg.JpegBytes!);

        string workerExePath = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        Assert.True(File.Exists(workerExePath), "Folio.MediaWorker.exe missing from test directory.");

        string pipeId = string.Create(CultureInfo.InvariantCulture, $"perf_{Environment.ProcessId}_{Guid.NewGuid():N}");
        using Process? worker = Process.Start(new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeId}",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        });
        Assert.NotNull(worker);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using var channel = new NamedPipeWorkerChannel(pipeId);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                ThumbnailResponse response = await channel.RequestThumbnailAsync(
                    new ThumbnailRequest(Guid.NewGuid(), jpegPath, 240, DetectedType.Jpeg),
                    cts.Token);
                Assert.True(response.Success, response.ErrorMessage);
            }
            sw.Stop();

            _output.WriteLine($"Benchmark 2 (100 sequential JPEG thumbnails): {sw.Elapsed.TotalMilliseconds:F1} ms ({sw.Elapsed.TotalMilliseconds / 100.0:F2} ms/thumb)");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"100 thumbnails exceeded 30s budget: {sw.Elapsed}");

            await channel.DisposeAsync();
            await worker!.WaitForExitAsync(cts.Token);
        }
        finally
        {
            if (!worker!.HasExited)
            {
                worker.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]
    public async Task Benchmark3_DuplicateDetectionThroughput_500Files_100UniqueAnd100GroupsOf4_Under60Seconds()
    {
        string mediaDir = Path.Join(_tempRoot, "DupMedia");
        string dbDir = Path.Join(_tempRoot, "DupDb");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(dbDir);

        // 100 unique files (different deterministic byte lengths / contents)
        for (int u = 0; u < 100; u++)
        {
            byte[] data = new byte[1024 + u * 7];
            Array.Fill(data, (byte)(u & 0xFF));
            await File.WriteAllBytesAsync(Path.Join(mediaDir, string.Create(CultureInfo.InvariantCulture, $"unique_{u:D3}.bin")), data);
        }

        // 100 duplicate groups of 4 copies each (400 files total) sharing unique fixed group payloads
        for (int g = 0; g < 100; g++)
        {
            byte[] data = new byte[4096];
            BinaryPrimitives.WriteInt32LittleEndian(data, g + 1);
            data[100] = (byte)(g & 0xFF);
            for (int c = 0; c < 4; c++)
            {
                await File.WriteAllBytesAsync(Path.Join(mediaDir, string.Create(CultureInfo.InvariantCulture, $"dup_{g:D3}_copy_{c}.jpg")), data);
            }
        }

        (SqliteConnectionFactory factory, RedactedLogger logger) = await InitializeDatabaseAsync(dbDir);
        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var dupRepo = new DuplicateGroupRepository(factory);
        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);
        var dupService = new DuplicateDetectionService(sessionRepo, rootRepo, fileRepo, dupRepo, logger);

        Assert.True(new PathGuard([]).TryInspectRootCandidate(mediaDir, false, out PathGuardResult rootRes));
        RootFolder root = await rootRepo.AddOrEnableAsync(rootRes.CanonicalPath!, "DupMedia", CancellationToken.None);
        ScanSession session = await scanner.ScanAsync(root, new ScanOptions(), null, CancellationToken.None);

        var sw = Stopwatch.StartNew();
        DuplicateSummary summary = await dupService.DetectDuplicatesAsync(session.Id, null, CancellationToken.None);
        sw.Stop();

        _output.WriteLine($"Benchmark 3 (500 files duplicate detect -> {summary.TotalDuplicateGroups} groups): {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(100, summary.TotalDuplicateGroups);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"Duplicate detection exceeded 60s budget: {sw.Elapsed}");
    }

    [Fact(Skip = "Performance benchmark — run manually with dotnet test --filter Category=Performance")]
    public async Task Benchmark4_OrganisationExecutorThroughput_Copy100Files_Under30Seconds()
    {
        string sourceDir = Path.Join(_tempRoot, "OrgSource");
        string destDir = Path.Join(_tempRoot, "OrgDest");
        string dbDir = Path.Join(_tempRoot, "OrgDb");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(dbDir);

        byte[] sampleBmp = CreateSolidRedBmp(32, 32);
        for (int i = 0; i < 100; i++)
        {
            byte[] variant = (byte[])sampleBmp.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(variant.AsSpan(54, 4), i);
            await File.WriteAllBytesAsync(Path.Join(sourceDir, string.Create(CultureInfo.InvariantCulture, $"photo_{i:D3}.bmp")), variant);
        }

        (SqliteConnectionFactory factory, RedactedLogger logger) = await InitializeDatabaseAsync(dbDir);
        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);
        var dupRepo = new DuplicateGroupRepository(factory);
        var batchRepo = new OrganisationBatchRepository(factory);

        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);
        var inspect = new MediaClassificationOrchestrator(
            new MagicByteInspector(),
            new ImageMetadataExtractor(),
            new VideoMetadataExtractor(),
            fileRepo,
            classRepo,
            logger);

        Assert.True(new PathGuard([]).TryInspectRootCandidate(sourceDir, false, out PathGuardResult rootRes));
        RootFolder root = await rootRepo.AddOrEnableAsync(rootRes.CanonicalPath!, "OrgSource", CancellationToken.None);
        ScanSession session = await scanner.ScanAsync(root, new ScanOptions(), null, CancellationToken.None);
        IReadOnlyList<ScannedFile> files = await fileRepo.GetRecentAsync(1000, CancellationToken.None);
        foreach (ScannedFile f in files)
        {
            await inspect.InspectAsync(f, CancellationToken.None);
        }

        var planner = new OrganisationBatchPlanner(sessionRepo, rootRepo, fileRepo, classRepo, dupRepo, batchRepo, logger);
        var executor = new OrganisationBatchExecutor(batchRepo, sessionRepo, rootRepo, classRepo, logger);

        var sw = Stopwatch.StartNew();
        OrganisationPlanResult plan = await planner.PlanAsync(session.Id, new OrganisationOptions(OrganisationMode.Copy, destDir), CancellationToken.None);
        ExecutionResult execResult = await executor.ExecuteAsync(plan.Batch.Id, null, CancellationToken.None);
        sw.Stop();

        _output.WriteLine($"Benchmark 4 (Plan + Copy 100 files): {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(BatchStatus.Completed, execResult.Batch.Status);
        Assert.Equal(100, execResult.SucceededCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"100-file Copy exceeded 30s budget: {sw.Elapsed}");
    }

    private static async Task<(SqliteConnectionFactory Factory, RedactedLogger Logger)> InitializeDatabaseAsync(string dbDir)
    {
        var paths = new AppDataPaths(dbDir);
        paths.EnsureDirectoriesCreated();
        var logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        var migrator = new DatabaseMigrator(factory, logger);
        await migrator.InitializeAndMigrateAsync(CancellationToken.None);
        return (factory, logger);
    }

    private static byte[] CreateSolidRedBmp(int width, int height)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int fileSize = 54 + pixelBytes;
        byte[] bmp = new byte[fileSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + x * 3;
                bmp[px] = 0;
                bmp[px + 1] = 0;
                bmp[px + 2] = 255;
            }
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
