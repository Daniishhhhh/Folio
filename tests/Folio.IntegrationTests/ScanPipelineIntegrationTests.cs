using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaInspect;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class ScanPipelineIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mediaFolder;
    private readonly string _dbPath;

    public ScanPipelineIntegrationTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_pipeline_int_").FullName;
        _mediaFolder = Path.Join(_tempRoot, "UserMediaRoot");
        Directory.CreateDirectory(_mediaFolder);
        _dbPath = Path.Join(_tempRoot, "index.db");
    }

    [Fact]
    public async Task ScanOrchestrator_Mixed10FileDataset_PersistsAllMetadataAndClassifications()
    {
        for (int i = 0; i < 5; i++)
        {
            await File.WriteAllBytesAsync(
                Path.Join(_mediaFolder, $"photo_{i}.jpg"),
                BuildMinimalJpegWithGpsExif(1200, 900));
        }

        await File.WriteAllBytesAsync(
            Path.Join(_mediaFolder, "screen_0.png"),
            BuildMinimalPng(1920, 1080));
        await File.WriteAllBytesAsync(
            Path.Join(_mediaFolder, "graphic_1.png"),
            BuildMinimalPng(800, 600));
        await File.WriteAllBytesAsync(
            Path.Join(_mediaFolder, "clip_25s.mp4"),
            BuildMinimalMp4(timescale: 1000, durationUnits: 25_000));
        await File.WriteAllBytesAsync(
            Path.Join(_mediaFolder, "receipt.pdf"),
            Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<<>>\nendobj\n"));
        await File.WriteAllBytesAsync(
            Path.Join(_mediaFolder, "mystery.bin"),
            [0x13, 0x37, 0x99, 0xAA, 0xBB, 0xCC, 0x01, 0x02]);

        var logMessages = new ConcurrentQueue<string>();
        IRedactedLogger logger = new RedactedLogger(new CapturingLogger(logMessages));

        var connectionFactory = new SqliteConnectionFactory(_dbPath);
        var migrator = new DatabaseMigrator(connectionFactory, logger);
        await migrator.InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(connectionFactory);
        var sessionRepo = new ScanSessionRepository(connectionFactory);
        var fileRepo = new ScannedFileRepository(connectionFactory);
        var classRepo = new ClassificationResultRepository(connectionFactory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_mediaFolder, "UserMediaRoot", CancellationToken.None);
        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);
        var orchestratorImpl = new MediaClassificationOrchestrator(
            new MagicByteInspector(),
            new ImageMetadataExtractor(),
            new VideoMetadataExtractor(),
            fileRepo,
            classRepo,
            logger);
        var scanOrchestrator = new ScanOrchestrator(scanner, orchestratorImpl, logger);

        var reportedItems = new List<InspectedMediaItem>();
        var progress = new SynchronousProgress<ScanOrchestrationProgress>(p => reportedItems.AddRange(p.BatchItems));

        ScanOrchestrationSummary summary = await scanOrchestrator.ExecuteScanAsync(
            root,
            new ScanOptions(),
            progress,
            CancellationToken.None);

        Assert.Equal(ScanSessionStatus.Completed, summary.Session.Status);
        Assert.Equal(10, summary.InspectedCount);
        Assert.Equal(7, summary.PhotoCount);
        Assert.Equal(1, summary.VideoCount);
        Assert.Equal(2, summary.OtherCount);
        Assert.Equal(0, summary.ErrorCount);
        Assert.Equal(10, reportedItems.Count);

        FileLibrarySummary dbSummary = await fileRepo.GetSummaryAsync(CancellationToken.None);
        Assert.Equal(10, dbSummary.TotalFiles);
        Assert.Equal(7, dbSummary.PhotoCount);
        Assert.Equal(1, dbSummary.VideoCount);

        IReadOnlyList<ScannedFile> persistedFiles = await fileRepo.GetRecentAsync(50, CancellationToken.None);
        Assert.Equal(10, persistedFiles.Count);
        Assert.All(persistedFiles, f => Assert.Equal(FileScanStatus.Inspected, f.ScanStatus));

        ScannedFile? mp4File = persistedFiles.FirstOrDefault(f => f.FileName == "clip_25s.mp4");
        Assert.NotNull(mp4File);
        Assert.Equal(MediaKind.Video, mp4File!.DetectedMediaKind);
        Assert.NotNull(mp4File.DurationSeconds);
        Assert.InRange(mp4File.DurationSeconds!.Value, 24.9, 25.1);

        ClassificationResult? mp4Class = await classRepo.GetByScannedFileIdAsync(mp4File.Id, CancellationToken.None);
        Assert.NotNull(mp4Class);
        Assert.Equal(MediaCategory.BRoll, mp4Class!.PredictedCategory);
        Assert.False(mp4Class.IsLowConfidence);

        ScannedFile? unknownFile = persistedFiles.FirstOrDefault(f => f.FileName == "mystery.bin");
        Assert.NotNull(unknownFile);
        Assert.Equal(MediaKind.Miscellaneous, unknownFile!.DetectedMediaKind);
        Assert.Equal("UNKNOWN", unknownFile.SignatureFormat);

        ScannedFile? pngScreen = persistedFiles.FirstOrDefault(f => f.FileName == "screen_0.png");
        Assert.NotNull(pngScreen);
        Assert.NotNull(pngScreen!.ExifSummaryJson);
        Assert.Contains("\"IsScreenshot\":true", pngScreen.ExifSummaryJson!, StringComparison.Ordinal);

        Assert.All(logMessages, msg => Assert.DoesNotContain(_mediaFolder, msg, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ScanOrchestrator_500Photos_CompletesWithThrottledBatches()
    {
        byte[] sampleJpeg = BuildMinimalJpegWithGpsExif(640, 480);
        for (int i = 0; i < 500; i++)
        {
            await File.WriteAllBytesAsync(Path.Join(_mediaFolder, $"batch_{i:D4}.jpg"), sampleJpeg);
        }

        IRedactedLogger logger = new RedactedLogger(new CapturingLogger(new ConcurrentQueue<string>()));
        var connectionFactory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(connectionFactory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(connectionFactory);
        var sessionRepo = new ScanSessionRepository(connectionFactory);
        var fileRepo = new ScannedFileRepository(connectionFactory);
        var classRepo = new ClassificationResultRepository(connectionFactory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_mediaFolder, "Batch500", CancellationToken.None);
        var scanOrchestrator = new ScanOrchestrator(
            new FolderScannerService(sessionRepo, fileRepo, logger),
            new MediaClassificationOrchestrator(
                new MagicByteInspector(),
                new ImageMetadataExtractor(),
                new VideoMetadataExtractor(),
                fileRepo,
                classRepo,
                logger),
            logger);

        int callbackCount = 0;
        var collected = new List<InspectedMediaItem>();
        var progress = new SynchronousProgress<ScanOrchestrationProgress>(p =>
        {
            Interlocked.Increment(ref callbackCount);
            lock (collected)
            {
                collected.AddRange(p.BatchItems);
            }
        });

        ScanOrchestrationSummary summary = await scanOrchestrator.ExecuteScanAsync(
            root,
            new ScanOptions(),
            progress,
            CancellationToken.None);

        Assert.Equal(ScanSessionStatus.Completed, summary.Session.Status);
        Assert.Equal(500, summary.InspectedCount);
        Assert.Equal(500, summary.PhotoCount);
        Assert.Equal(500, collected.Count);
        Assert.True(callbackCount >= 1 && callbackCount < 100, $"Expected throttled UI progress batches, got {callbackCount}");
    }

    [Fact]
    public async Task ScanOrchestrator_WhenCancelled_PersistsCancelledSessionCleanly()
    {
        byte[] sampleJpeg = BuildMinimalJpegWithGpsExif(640, 480);
        for (int i = 0; i < 60; i++)
        {
            await File.WriteAllBytesAsync(Path.Join(_mediaFolder, $"cancel_{i:D3}.jpg"), sampleJpeg);
        }

        IRedactedLogger logger = new RedactedLogger(new CapturingLogger(new ConcurrentQueue<string>()));
        var connectionFactory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(connectionFactory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(connectionFactory);
        var sessionRepo = new ScanSessionRepository(connectionFactory);
        var fileRepo = new ScannedFileRepository(connectionFactory);
        var classRepo = new ClassificationResultRepository(connectionFactory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_mediaFolder, "CancelTest", CancellationToken.None);
        var scanOrchestrator = new ScanOrchestrator(
            new FolderScannerService(sessionRepo, fileRepo, logger),
            new MediaClassificationOrchestrator(
                new MagicByteInspector(),
                new ImageMetadataExtractor(),
                new VideoMetadataExtractor(),
                fileRepo,
                classRepo,
                logger),
            logger);

        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<ScanOrchestrationProgress>(p =>
        {
            if (p.InspectedCount > 0)
            {
                cts.Cancel();
            }
        });

        // Pre-cancel immediately after triggering first inspection or cancel right away to verify clean handling.
        cts.Cancel();

        ScanOrchestrationSummary summary = await scanOrchestrator.ExecuteScanAsync(
            root,
            new ScanOptions(),
            progress,
            cts.Token);

        Assert.Equal(ScanSessionStatus.Cancelled, summary.Session.Status);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            messages.Enqueue(formatter(state, exception));
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static byte[] BuildMinimalPng(uint width, uint height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] ihdrData = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(4, 4), height);
        ihdrData[8] = 8;
        ihdrData[9] = 2;
        WritePngChunk(ms, "IHDR"u8, ihdrData);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(chunkType);
        s.Write(data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(chunkType, data));
        s.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, chunkType);
        crc = UpdateCrc(crc, data);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return crc;
    }

    private static byte[] BuildMinimalJpegWithGpsExif(ushort width, ushort height)
    {
        byte[] tiff = new byte[80];
        tiff[0] = (byte)'I';
        tiff[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10), 0x8825);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(18), 26);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(26), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(30), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(32), 2);
        tiff[36] = (byte)'N';
        tiff[37] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(40), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(42), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(44), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(48), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(52), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(56), 37);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(60), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(64), 46);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(68), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(72), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(76), 1);

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        int app1Len = 2 + 6 + tiff.Length;
        ms.Write([0xFF, 0xE1, (byte)(app1Len >> 8), (byte)(app1Len & 0xFF)]);
        ms.Write("Exif\0\0"u8);
        ms.Write(tiff);
        ms.Write([0xFF, 0xC0, 0x00, 0x0B, 8]);
        ms.Write([(byte)(height >> 8), (byte)(height & 0xFF), (byte)(width >> 8), (byte)(width & 0xFF), 1, 1, 0x11, 0]);
        ms.Write([0xFF, 0xD9]);
        return ms.ToArray();
    }

    private static byte[] BuildMinimalMp4(uint timescale, uint durationUnits)
    {
        using var ms = new MemoryStream();
        WriteBoxHeader(ms, 20, "ftyp"u8);
        ms.Write("isom"u8);
        ms.Write([0, 0, 2, 0]);
        ms.Write("isom"u8);

        WriteBoxHeader(ms, 116, "moov"u8);
        WriteBoxHeader(ms, 108, "mvhd"u8);
        byte[] mvhdBody = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(16), durationUnits);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(20), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(mvhdBody.AsSpan(24), 0x0100);
        ms.Write(mvhdBody);
        return ms.ToArray();
    }

    private static void WriteBoxHeader(Stream s, int totalSize, ReadOnlySpan<byte> fourCc)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, totalSize);
        s.Write(len);
        s.Write(fourCc);
    }
}
