using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Inference;
using Xunit;

namespace Folio.UnitTests;

public sealed class ModelLoaderTests : IDisposable
{
    private readonly string _modelsDir;

    public ModelLoaderTests()
    {
        _modelsDir = Directory.CreateTempSubdirectory("folio_model_loader_").FullName;
    }

    [Fact]
    public async Task LoadAndVerifyAsync_ValidManifestAndDigests_PassesVerification()
    {
        byte[] fakeOnnx = new byte[4096];
        Random.Shared.NextBytes(fakeOnnx);
        byte[] fakeProto = BuildSyntheticPrototypeBytes(6, 768, normalized: true);

        string onnxPath = Path.Join(_modelsDir, "siglip-vision-encoder.onnx");
        string protoPath = Path.Join(_modelsDir, "category-prototypes.bin");
        await File.WriteAllBytesAsync(onnxPath, fakeOnnx);
        await File.WriteAllBytesAsync(protoPath, fakeProto);

        string onnxSha = Convert.ToHexStringLower(SHA256.HashData(fakeOnnx));
        string protoSha = Convert.ToHexStringLower(SHA256.HashData(fakeProto));

        await WriteManifestAsync(onnxSha, protoSha);

        ModelManifest manifest = await ModelManifestLoader.LoadAndVerifyAsync(_modelsDir, CancellationToken.None);

        Assert.Equal("siglip-v1", manifest.ModelVersion);
        Assert.Equal(0.20f, manifest.ConfidenceThreshold, precision: 4);
        Assert.Equal(2, manifest.Models.Count);
    }

    [Fact]
    public async Task LoadAndVerifyAsync_SingleByteTampered_ThrowsModelIntegrityExceptionWithoutPath()
    {
        byte[] fakeOnnx = new byte[4096];
        Random.Shared.NextBytes(fakeOnnx);
        byte[] fakeProto = BuildSyntheticPrototypeBytes(6, 768, normalized: true);

        string onnxPath = Path.Join(_modelsDir, "SecretVendorFolder_model.onnx");
        string protoPath = Path.Join(_modelsDir, "category-prototypes.bin");
        await File.WriteAllBytesAsync(onnxPath, fakeOnnx);
        await File.WriteAllBytesAsync(protoPath, fakeProto);

        string onnxSha = Convert.ToHexStringLower(SHA256.HashData(fakeOnnx));
        string protoSha = Convert.ToHexStringLower(SHA256.HashData(fakeProto));

        // Declare exact expected hash of untampered payload, then flip 1 byte on disk.
        var customManifest = new ModelManifest(
            SchemaVersion: 1,
            Models:
            [
                new ModelEntry("siglip-vision-encoder", "SecretVendorFolder_model.onnx", onnxSha, "Apache-2.0", 768, [1, 3, 224, 224], "pixel_values", "image_embeds"),
                new ModelEntry("category-prototypes", "category-prototypes.bin", protoSha, null, 0, null, null, null,
                    ["Screenshots", "NightAndMood", "GoldenHour", "SkyAndSea", "PortraitShots", "EverydayPhotos"], 768)
            ],
            ConfidenceThreshold: 0.20f,
            ModelVersion: "siglip-v1");

        await File.WriteAllTextAsync(
            Path.Join(_modelsDir, "manifest.json"),
            JsonSerializer.Serialize(customManifest, FolioInferenceJsonContext.Default.ModelManifest));

        fakeOnnx[123] ^= 0xFF;
        await File.WriteAllBytesAsync(onnxPath, fakeOnnx);

        ModelIntegrityException ex = await Assert.ThrowsAsync<ModelIntegrityException>(() =>
            ModelManifestLoader.LoadAndVerifyAsync(_modelsDir, CancellationToken.None));

        Assert.Equal("siglip-vision-encoder", ex.ModelName);
        Assert.DoesNotContain(_modelsDir, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretVendorFolder_model.onnx", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoadPrototypes_Synthetic6x768Matrix_EnforcesUnitL2NormPerRow()
    {
        // Deliberately write un-normalized vectors so PrototypeLoader normalizes each row.
        byte[] raw = BuildSyntheticPrototypeBytes(6, 768, normalized: false);
        string protoPath = Path.Join(_modelsDir, "category-prototypes.bin");
        File.WriteAllBytes(protoPath, raw);

        string[] categories =
        [
            "Screenshots",
            "NightAndMood",
            "GoldenHour",
            "SkyAndSea",
            "PortraitShots",
            "EverydayPhotos"
        ];

        CategoryPrototypes loaded = PrototypeLoader.LoadPrototypes(protoPath, 768, categories);

        Assert.Equal(6, loaded.CategoryCount);
        Assert.Equal(768, loaded.VectorDimension);

        for (int row = 0; row < 6; row++)
        {
            double sumSquares = 0.0;
            for (int col = 0; col < 768; col++)
            {
                float val = loaded.Embeddings[row, col];
                sumSquares += (double)val * val;
            }

            double norm = Math.Sqrt(sumSquares);
            Assert.InRange(Math.Abs(norm - 1.0), 0.0, 1e-5);
        }
    }

    [Fact]
    public async Task TryLoadVerifiedAsync_WhenPlaceholderShaPresent_FailsClosedLogsDebugWithoutThrowing()
    {
        await WriteManifestAsync(
            "REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT",
            "REPLACE_WITH_ACTUAL_SHA256_AFTER_EXPORT");

        var logger = new CapturingLogger();

        (SigLipClassifier? classifier, bool isAvailable) = await SigLipClassifier.TryLoadVerifiedAsync(
            _modelsDir,
            logger,
            preferDirectMl: false,
            CancellationToken.None);

        Assert.Null(classifier);
        Assert.False(isAvailable);
        Assert.Contains(logger.DebugMessages, msg => msg.Contains("Model not yet configured — see MODEL_ACQUISITION.md", StringComparison.Ordinal));
        Assert.Empty(logger.WarningMessages);
    }

    private sealed class CapturingLogger : Folio.Core.IRedactedLogger
    {
        public System.Collections.Generic.List<string> DebugMessages { get; } = [];
        public System.Collections.Generic.List<string> WarningMessages { get; } = [];

        public void LogSafeDebug(string messageTemplate, params object?[] args) =>
            DebugMessages.Add(args.Length == 0 ? messageTemplate : string.Format(System.Globalization.CultureInfo.InvariantCulture, messageTemplate, args));

        public void LogSafeInfo(string messageTemplate, params object?[] args) { }
        public void LogSafeWarning(string messageTemplate, params object?[] args) => WarningMessages.Add(messageTemplate);
        public void LogSafeError(Exception? exception, string messageTemplate, params object?[] args) { }
    }

    private Task WriteManifestAsync(string onnxSha, string protoSha)
    {
        var manifest = new ModelManifest(
            SchemaVersion: 1,
            Models:
            [
                new ModelEntry("siglip-vision-encoder", "siglip-vision-encoder.onnx", onnxSha, "Apache-2.0", 768, [1, 3, 224, 224], "pixel_values", "image_embeds"),
                new ModelEntry("category-prototypes", "category-prototypes.bin", protoSha, null, 0, null, null, null,
                    ["Screenshots", "NightAndMood", "GoldenHour", "SkyAndSea", "PortraitShots", "EverydayPhotos"], 768)
            ],
            ConfidenceThreshold: 0.20f,
            ModelVersion: "siglip-v1");

        return File.WriteAllTextAsync(
            Path.Join(_modelsDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, FolioInferenceJsonContext.Default.ModelManifest));
    }

    private static byte[] BuildSyntheticPrototypeBytes(int rows, int dim, bool normalized)
    {
        byte[] bytes = new byte[rows * dim * sizeof(float)];
        for (int r = 0; r < rows; r++)
        {
            float[] vec = new float[dim];
            double sumSq = 0.0;
            for (int c = 0; c < dim; c++)
            {
                float v = (float)(Math.Sin((r + 1) * (c + 1) * 0.13) + 2.0);
                vec[c] = v;
                sumSq += (double)v * v;
            }

            double scale = normalized ? 1.0 / Math.Sqrt(sumSq) : 3.5;
            for (int c = 0; c < dim; c++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(
                    bytes.AsSpan((r * dim + c) * sizeof(float), sizeof(float)),
                    (float)(vec[c] * scale));
            }
        }

        return bytes;
    }

    public void Dispose()
    {
        if (Directory.Exists(_modelsDir))
        {
            Directory.Delete(_modelsDir, recursive: true);
        }
    }
}
