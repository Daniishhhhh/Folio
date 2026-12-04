using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Inference;
using Folio.MediaInspect;
using Folio.MediaWorker;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class TensorIpcAndInferenceTests : IDisposable
{
    private readonly string _tempRoot;

    public TensorIpcAndInferenceTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_tensor_int_").FullName;
    }

    [Fact]
    public async Task NamedPipeIpc_TensorExtractor_ExtractsNormalized224RgbPixelsAndSanitizesErrors()
    {
        string pipeId = $"tensor_{Guid.NewGuid():N}";
        string bmpPath = Path.Join(_tempRoot, "solid_rgb.bmp");
        await File.WriteAllBytesAsync(bmpPath, CreateSolidRgbBmp(300, 200, red: 255, green: 0, blue: 128));

        var server = new NamedPipeWorkerServer(
            pipeId,
            new ThumbnailGenerator(),
            logger: null,
            exitAfterClientDisconnect: false,
            tensorExtractor: new TensorExtractor());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = server.RunAsync(cts.Token);

        await using var client = new NamedPipeWorkerChannel(pipeId);
        ClassificationTensorResponse response = await client.RequestTensorAsync(
            new ClassificationTensorRequest(Guid.NewGuid(), bmpPath, DetectedType.Bmp),
            cts.Token);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.NotNull(response.Float32Pixels);
        Assert.Equal(TensorExtractor.ExpectedFloatCount, response.Float32Pixels!.Length);

        float[] pixels = response.Float32Pixels;
        Assert.All(pixels, v => Assert.InRange(v, -1.0001f, 1.0001f));
        Assert.DoesNotContain(pixels, float.IsNaN);

        // Verify RGB channel ordering (first pixel R=255->+1.0, G=0->-1.0, B=128->~+0.0039)
        Assert.InRange(pixels[0], 0.98f, 1.001f);
        Assert.InRange(pixels[1], -1.001f, -0.98f);
        Assert.InRange(pixels[2], -0.02f, 0.03f);

        string pdfPath = Path.Join(_tempRoot, "SecretTaxReturn.pdf");
        await File.WriteAllBytesAsync(pdfPath, Encoding.ASCII.GetBytes("%PDF-1.7\n"));
        ClassificationTensorResponse badResp = await client.RequestTensorAsync(
            new ClassificationTensorRequest(Guid.NewGuid(), pdfPath, DetectedType.Pdf),
            cts.Token);

        Assert.False(badResp.Success);
        Assert.Null(badResp.Float32Pixels);
        Assert.DoesNotContain("SecretTaxReturn", badResp.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await client.DisposeAsync();
        await cts.CancelAsync();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
    }

    [Fact]
    public async Task TryLoadVerifiedAsync_WhenModelFilesAbsent_FailsClosedGracefullyWithoutCrashing()
    {
        IRedactedLogger logger = new RedactedLogger(NullLogger.Instance);
        (SigLipClassifier? classifier, bool isAvailable) = await SigLipClassifier.TryLoadVerifiedAsync(
            _tempRoot,
            logger,
            preferDirectMl: false,
            CancellationToken.None);

        Assert.False(isAvailable);
        Assert.Null(classifier);
    }

    [Fact]
    public async Task ClassificationPipeline_Mixed10Files_PersistsAll10AndSkipsInferenceForScreenshots()
    {
        string mediaDir = Path.Join(_tempRoot, "Photos");
        Directory.CreateDirectory(mediaDir);
        string dbPath = Path.Join(_tempRoot, "index.db");

        // 5 PNG screenshots (1920x1080 -> IsScreenshot = true)
        for (int i = 0; i < 5; i++)
        {
            await File.WriteAllBytesAsync(Path.Join(mediaDir, $"screen_{i}.png"), BuildMinimalPng(1920, 1080));
        }

        // 3 regular non-screenshot 3:2 photos + 1 MP4 + 1 PDF = 5 others
        byte[] bmp = CreateSolidRgbBmp(300, 200, 200, 140, 40);
        for (int i = 0; i < 3; i++)
        {
            await File.WriteAllBytesAsync(Path.Join(mediaDir, $"photo_{i}.bmp"), bmp);
        }

        await File.WriteAllBytesAsync(Path.Join(mediaDir, "video.mp4"), BuildMinimalMp4(1000, 15_000));
        await File.WriteAllBytesAsync(Path.Join(mediaDir, "doc.pdf"), Encoding.ASCII.GetBytes("%PDF-1.4\n"));

        string pipeId = $"cls_{Guid.NewGuid():N}";
        var server = new NamedPipeWorkerServer(pipeId, new ThumbnailGenerator(), tensorExtractor: new TensorExtractor());
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task serverTask = server.RunAsync(serverCts.Token);

        await using var channel = new NamedPipeWorkerChannel(pipeId);
        using var sharedGate = new SemaphoreSlim(4, 4);

        var prototypes = CreateDummyPrototypes();
        using var classifier = SigLipClassifier.CreateForTesting(
            _ =>
            {
                float[] emb = new float[768];
                emb[2] = 1.0f; // Matches GoldenHour row
                return emb;
            },
            prototypes,
            confidenceThreshold: 0.20f);
        var trackingClassifier = new InvocationTrackingClassifier(classifier);

        IRedactedLogger logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);

        RootFolder root = await rootRepo.AddOrEnableAsync(mediaDir, "Photos", CancellationToken.None);
        var mediaOrchestrator = new MediaClassificationOrchestrator(
            new MagicByteInspector(),
            new ImageMetadataExtractor(),
            new VideoMetadataExtractor(),
            fileRepo,
            classRepo,
            logger,
            trackingClassifier,
            channel,
            sharedGate,
            deferNonScreenshotPhotoAi: false);

        var scanOrchestrator = new ScanOrchestrator(
            new FolderScannerService(sessionRepo, fileRepo, logger),
            mediaOrchestrator,
            logger);

        ScanOrchestrationSummary summary = await scanOrchestrator.ExecuteScanAsync(
            root,
            new ScanOptions(),
            progress: null,
            serverCts.Token);

        Assert.Equal(ScanSessionStatus.Completed, summary.Session.Status);
        Assert.Equal(10, summary.InspectedCount);
        Assert.Equal(8, summary.PhotoCount);
        Assert.Equal(1, summary.VideoCount);
        Assert.Equal(1, summary.OtherCount);

        // Single classifier used strictly for the 3 non-screenshot photos (the 5 screenshots used fast path).
        Assert.Equal(3, trackingClassifier.CallCount);

        IReadOnlyList<ScannedFile> files = await fileRepo.GetRecentAsync(20, CancellationToken.None);
        Assert.Equal(10, files.Count);

        foreach (ScannedFile file in files)
        {
            ClassificationResult? cls = await classRepo.GetByScannedFileIdAsync(file.Id, CancellationToken.None);
            Assert.NotNull(cls);
            Assert.False(string.IsNullOrWhiteSpace(cls!.ModelVersion));

            if (file.FileName.StartsWith("screen_", StringComparison.Ordinal))
            {
                Assert.Equal(MediaCategory.Screenshots, cls.PredictedCategory);
                Assert.Equal(0.95, cls.ConfidenceScore, precision: 3);
                Assert.Equal("screenshot-heuristic-v1", cls.ModelVersion);
            }
            else if (file.FileName.StartsWith("photo_", StringComparison.Ordinal))
            {
                Assert.Equal(MediaCategory.GoldenHour, cls.PredictedCategory);
            }
        }

        await channel.DisposeAsync();
        await serverCts.CancelAsync();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Expected shutdown.
        }
    }

    [Fact]
    [Trait("Category", "RequiresModel")]
    public async Task SigLipClassifier_WithVerifiedLocalModel_RunsAllGrey224TensorSuccessfully()
    {
        string modelsDir = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "models"));
        string onnxPath = Path.Join(modelsDir, "siglip-vision-encoder.onnx");
        string protoPath = Path.Join(modelsDir, "category-prototypes.bin");

        IRedactedLogger logger = new RedactedLogger(NullLogger.Instance);
        (ModelManifest? manifest, bool isPlaceholder) = await ModelManifestLoader
            .TryLoadAndVerifyAsync(modelsDir, logger, CancellationToken.None);
        if (isPlaceholder || manifest is null)
        {
            return; // Skip: model not yet acquired, see docs/MODEL_ACQUISITION.md
        }

        if (!File.Exists(onnxPath) || !File.Exists(protoPath))
        {
            // Model weights are excluded from git; verified safely when user places weights in models/.
            return;
        }

        (SigLipClassifier? classifier, bool isAvailable) = await SigLipClassifier.TryLoadVerifiedAsync(
            modelsDir,
            logger,
            preferDirectMl: false,
            CancellationToken.None);

        if (!isAvailable || classifier is null)
        {
            return;
        }

        using (classifier)
        {
            float[] greyTensor = new float[SigLipClassifier.ExpectedInputFloats];
            PhotoClassificationResult res = await classifier.ClassifyAsync(greyTensor, CancellationToken.None);

            Assert.False(float.IsNaN(res.Confidence));
            Assert.Equal(6, res.AllSimilarities.Length);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class InvocationTrackingClassifier(IPhotoClassifier inner) : IPhotoClassifier
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public string ModelId => inner.ModelId;
        public string ModelVersion => inner.ModelVersion;
        public string ModelSha256 => inner.ModelSha256;
        public float ConfidenceThreshold => inner.ConfidenceThreshold;

        public Task<PhotoClassificationResult> ClassifyAsync(float[] hwcPixels, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return inner.ClassifyAsync(hwcPixels, cancellationToken);
        }
    }

    private static CategoryPrototypes CreateDummyPrototypes()
    {
        string[] names =
        [
            "Screenshots",
            "NightAndMood",
            "GoldenHour",
            "SkyAndSea",
            "PortraitShots",
            "EverydayPhotos"
        ];
        float[,] emb = new float[6, 768];
        for (int i = 0; i < 6; i++)
        {
            emb[i, i] = 1.0f;
        }

        return new CategoryPrototypes(names, emb);
    }

    private static byte[] CreateSolidRgbBmp(int width, int height, byte red, byte green, byte blue)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int totalSize = 54 + pixelBytes;
        byte[] bmp = new byte[totalSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), totalSize);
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
                bmp[px] = blue;
                bmp[px + 1] = green;
                bmp[px + 2] = red;
            }
        }

        return bmp;
    }

    private static byte[] BuildMinimalPng(uint width, uint height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WritePngChunk(ms, "IHDR"u8, ihdr);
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

        uint crc = 0xFFFFFFFFu;
        foreach (byte b in chunkType)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        s.Write(crcBytes);
    }

    private static byte[] BuildMinimalMp4(uint timescale, uint durationUnits)
    {
        using var ms = new MemoryStream();
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, 20);
        ms.Write(len);
        ms.Write("ftyp"u8);
        ms.Write("isom"u8);
        ms.Write([0, 0, 2, 0]);
        ms.Write("isom"u8);

        BinaryPrimitives.WriteInt32BigEndian(len, 116);
        ms.Write(len);
        ms.Write("moov"u8);
        BinaryPrimitives.WriteInt32BigEndian(len, 108);
        ms.Write(len);
        ms.Write("mvhd"u8);
        byte[] mvhd = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(16), durationUnits);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(20), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(mvhd.AsSpan(24), 0x0100);
        ms.Write(mvhd);
        return ms.ToArray();
    }
}
