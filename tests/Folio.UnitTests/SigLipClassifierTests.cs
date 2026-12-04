using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Inference;
using Folio.MediaInspect;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.UnitTests;

public sealed class SigLipClassifierTests : IDisposable
{
    private readonly string _tempRoot;

    public SigLipClassifierTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_siglip_unit_").FullName;
    }

    [Fact]
    public async Task ClassifyAsync_SyntheticGreyTensor_ReturnsValidResultWithoutNaN()
    {
        CategoryPrototypes prototypes = CreateDeterministicPrototypes();
        using var classifier = SigLipClassifier.CreateForTesting(
            _ =>
            {
                float[] emb = new float[768];
                for (int i = 0; i < 768; i++)
                {
                    emb[i] = prototypes.Embeddings[2, i]; // Matches GoldenHour row
                }

                return emb;
            },
            prototypes,
            confidenceThreshold: 0.20f);

        float[] hwcGrey = new float[SigLipClassifier.ExpectedInputFloats];
        Array.Fill(hwcGrey, 0.5f);

        PhotoClassificationResult result = await classifier.ClassifyAsync(hwcGrey, CancellationToken.None);

        Assert.False(float.IsNaN(result.Confidence));
        Assert.InRange(result.Confidence, 0.0f, 1.0f);
        Assert.Equal(MediaCategory.GoldenHour, result.Category);
        Assert.Equal(6, result.AllSimilarities.Length);
    }

    [Fact]
    public async Task ClassifyAsync_ZeroNormEmbedding_RoutesToReviewRequired()
    {
        CategoryPrototypes prototypes = CreateDeterministicPrototypes();
        using var classifier = SigLipClassifier.CreateForTesting(
            _ => new float[768],
            prototypes,
            confidenceThreshold: 0.20f);

        float[] hwc = new float[SigLipClassifier.ExpectedInputFloats];
        PhotoClassificationResult result = await classifier.ClassifyAsync(hwc, CancellationToken.None);

        Assert.Equal(MediaCategory.ReviewRequired, result.Category);
        Assert.Equal(0.0f, result.Confidence);
    }

    [Fact]
    public void TransposeHwcToNchw_MapsExactPixelAndChannelIndices()
    {
        float[] hwc = new float[SigLipClassifier.ExpectedInputFloats];
        const int plane = 224 * 224;

        // Pixel (h=0, w=0)
        hwc[0] = 0.11f;
        hwc[1] = 0.22f;
        hwc[2] = 0.33f;

        // Pixel (h=0, w=10)
        int p010 = 10 * 3;
        hwc[p010] = -0.44f;
        hwc[p010 + 1] = -0.55f;
        hwc[p010 + 2] = -0.66f;

        // Pixel (h=223, w=223)
        int pLast = (223 * 224 + 223) * 3;
        hwc[pLast] = 0.77f;
        hwc[pLast + 1] = 0.88f;
        hwc[pLast + 2] = 0.99f;

        float[] nchw = SigLipClassifier.TransposeHwcToNchw(hwc);

        Assert.Equal(0.11f, nchw[0], precision: 5);
        Assert.Equal(0.22f, nchw[plane + 0], precision: 5);
        Assert.Equal(0.33f, nchw[2 * plane + 0], precision: 5);

        Assert.Equal(-0.44f, nchw[10], precision: 5);
        Assert.Equal(-0.55f, nchw[plane + 10], precision: 5);
        Assert.Equal(-0.66f, nchw[2 * plane + 10], precision: 5);

        int lastOffset = 223 * 224 + 223;
        Assert.Equal(0.77f, nchw[lastOffset], precision: 5);
        Assert.Equal(0.88f, nchw[plane + lastOffset], precision: 5);
        Assert.Equal(0.99f, nchw[2 * plane + lastOffset], precision: 5);
    }

    [Fact]
    public void ClassifyAsync_DoesNotRetainIntermediateEmbeddingBuffers()
    {
        CategoryPrototypes prototypes = CreateDeterministicPrototypes();
        using var classifier = SigLipClassifier.CreateForTesting(
            _ => EnumerableEmbedding(prototypes),
            prototypes);

        WeakReference<float[]> weakTensor = RunOnceAndReturnWeakInput(classifier);

        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        GC.KeepAlive(classifier);
        Assert.False(weakTensor.TryGetTarget(out _));
    }

    [Fact]
    public async Task IsScreenshotFastPath_ReturnsScreenshots095AndSkipsIpcAndOnnx()
    {
        string dbPath = Path.Join(_tempRoot, "index.db");
        string pngPath = Path.Join(_tempRoot, "screen_1080p.png");
        await File.WriteAllBytesAsync(pngPath, BuildMinimalPng(1920, 1080));

        IRedactedLogger logger = new RedactedLogger(NullLogger.Instance);
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var classRepo = new ClassificationResultRepository(factory);

        RootFolder root = await rootRepo.AddOrEnableAsync(_tempRoot, "Root", CancellationToken.None);
        var session = new ScanSession(Guid.NewGuid(), root.Id, ScanSessionStatus.Running, 1, 1, 0, 0, DateTimeOffset.UtcNow, null);
        await sessionRepo.CreateAsync(session, CancellationToken.None);

        var file = new ScannedFile(
            Guid.NewGuid(), session.Id, root.Id, pngPath, "screen_1080p.png", "screen_1080p.png", ".png",
            MediaKind.Miscellaneous, "UNINSPECTED", false, new FileInfo(pngPath).Length,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, 1, null, null, null, null, null, FileScanStatus.Discovered, null, DateTimeOffset.UtcNow);
        await fileRepo.UpsertBatchAsync([file], CancellationToken.None);

        var mockChannel = new CountingWorkerChannel();
        var mockClassifier = new CountingPhotoClassifier();
        var orchestrator = new MediaClassificationOrchestrator(
            new MagicByteInspector(),
            new ImageMetadataExtractor(),
            new VideoMetadataExtractor(),
            fileRepo,
            classRepo,
            logger,
            mockClassifier,
            mockChannel);

        MediaInspectionResult result = await orchestrator.InspectAsync(file, CancellationToken.None);

        Assert.NotNull(result.PhotoClassification);
        Assert.Equal(MediaCategory.Screenshots, result.PhotoClassification!.Category);
        Assert.Equal(0.95f, result.PhotoClassification.Confidence, precision: 3);
        Assert.Equal("screenshot-heuristic-v1", result.PhotoClassification.ModelVersion);
        Assert.Equal(0, mockChannel.TensorRequestCount);
        Assert.Equal(0, mockClassifier.ClassifyCallCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<float[]> RunOnceAndReturnWeakInput(SigLipClassifier classifier)
    {
        float[] input = new float[SigLipClassifier.ExpectedInputFloats];
        input[0] = 0.25f;
        _ = classifier.ClassifyAsync(input, CancellationToken.None).GetAwaiter().GetResult();
        return new WeakReference<float[]>(input);
    }

    private static float[] EnumerableEmbedding(CategoryPrototypes prototypes)
    {
        float[] emb = new float[768];
        for (int i = 0; i < 768; i++)
        {
            emb[i] = prototypes.Embeddings[0, i];
        }

        return emb;
    }

    private static CategoryPrototypes CreateDeterministicPrototypes()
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
        for (int r = 0; r < 6; r++)
        {
            emb[r, r * 10] = 1.0f;
        }

        return new CategoryPrototypes(names, emb);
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

        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(type, data));
        s.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type)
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

        return crc ^ 0xFFFFFFFFu;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class CountingWorkerChannel : IWorkerChannel
    {
        public int TensorRequestCount { get; private set; }
        public bool IsConnected => true;

        public Task<ThumbnailResponse> RequestThumbnailAsync(ThumbnailRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ThumbnailResponse(request.RequestId, false, null, "Not used", 0));

        public Task<ClassificationTensorResponse> RequestTensorAsync(ClassificationTensorRequest request, CancellationToken cancellationToken)
        {
            TensorRequestCount++;
            return Task.FromResult(new ClassificationTensorResponse(request.RequestId, true, new float[150_528], null, 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingPhotoClassifier : IPhotoClassifier
    {
        public int ClassifyCallCount { get; private set; }
        public string ModelId => "mock";
        public string ModelVersion => "mock-v1";
        public string ModelSha256 => "MOCK";
        public float ConfidenceThreshold => 0.20f;

        public Task<PhotoClassificationResult> ClassifyAsync(float[] hwcPixels, CancellationToken cancellationToken)
        {
            ClassifyCallCount++;
            return Task.FromResult(new PhotoClassificationResult(MediaCategory.EverydayPhotos, 0.50f, new float[6], ModelVersion, 1));
        }
    }
}
