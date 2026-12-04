using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Inference;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.UnitTests;

public sealed class ModelAcquisitionTests : IDisposable
{
    private readonly string _tempDirectory;

    public ModelAcquisitionTests()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("folio_model_acq_").FullName;
    }

    private sealed class SyntheticHttpMessageHandler : HttpMessageHandler
    {
        private readonly byte[] _onnxBytes;
        private readonly byte[] _protoBytes;

        public SyntheticHttpMessageHandler(byte[] onnxBytes, byte[] protoBytes)
        {
            _onnxBytes = onnxBytes;
            _protoBytes = protoBytes;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            byte[] payload = uri.EndsWith("model.onnx", StringComparison.OrdinalIgnoreCase)
                ? _onnxBytes
                : _protoBytes;

            var content = new ByteArrayContent(payload);
            content.Headers.ContentLength = payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }

    [Fact]
    public async Task DownloadAsync_WithMockHttpClient_ReportsProgressFor1KbPayloadAndVerifiesHash()
    {
        byte[] onnxPayload = new byte[1024];
        RandomNumberGenerator.Fill(onnxPayload);
        byte[] protoPayload = new byte[512];
        RandomNumberGenerator.Fill(protoPayload);

        await WriteManifestAsync(
            _tempDirectory,
            Convert.ToHexString(SHA256.HashData(onnxPayload)).ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(protoPayload)).ToLowerInvariant());

        using var handler = new SyntheticHttpMessageHandler(onnxPayload, protoPayload);
        using var service = new ModelDownloadService(handler, new RedactedLogger(NullLogger.Instance));

        int progressEvents = 0;
        long lastBytesReceived = 0L;
        var progress = new SyncProgress<ModelDownloadProgress>(p =>
        {
            progressEvents++;
            lastBytesReceived = p.BytesReceived;
        });

        ModelDownloadResult result = await service.DownloadAsync(_tempDirectory, progress, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(progressEvents >= 2);
        Assert.Equal(1536, lastBytesReceived);
        Assert.True(File.Exists(Path.Join(_tempDirectory, "siglip-vision-encoder.onnx")));
        Assert.True(File.Exists(Path.Join(_tempDirectory, "category-prototypes.bin")));
    }

    [Fact]
    public async Task DownloadAsync_WhenHashVerificationFails_DeletesCorruptDownloadsAndReturnsFailure()
    {
        byte[] badOnnxPayload = Encoding.UTF8.GetBytes("corrupted-model-bytes");
        byte[] protoPayload = new byte[128];
        RandomNumberGenerator.Fill(protoPayload);

        string expectedOnnxSha = new('a', 64);
        string protoSha = Convert.ToHexString(SHA256.HashData(protoPayload)).ToLowerInvariant();
        await WriteManifestAsync(_tempDirectory, expectedOnnxSha, protoSha);

        using var handler = new SyntheticHttpMessageHandler(badOnnxPayload, protoPayload);
        using var service = new ModelDownloadService(handler, new RedactedLogger(NullLogger.Instance));

        ModelDownloadResult result = await service.DownloadAsync(_tempDirectory, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Join(_tempDirectory, "siglip-vision-encoder.onnx")));
        Assert.False(File.Exists(Path.Join(_tempDirectory, "siglip-vision-encoder.onnx.download")));
        Assert.False(File.Exists(Path.Join(_tempDirectory, "category-prototypes.bin")));
    }

    [Fact]
    public async Task NeverAskAgainPreference_PersistsToSettingsJsonAndSuppressesPromptOnNextStartup()
    {
        var paths = new AppDataPaths(_tempDirectory);
        var store = new UserSettingsStore(paths, new RedactedLogger(NullLogger.Instance));

        UserSettings initial = await store.LoadAsync(CancellationToken.None);
        Assert.False(initial.ModelAcquisitionDeclinedPermanently);
        Assert.True(ShouldPromptOnStartup(isModelAvailable: false, initial));

        await store.SaveAsync(
            new UserSettings(ModelAcquisitionDeclinedPermanently: true, LastModelAcquisitionPromptVersion: "siglip-v1"),
            CancellationToken.None);

        Assert.True(File.Exists(paths.SettingsFilePath));
        string rawStored = await File.ReadAllTextAsync(paths.SettingsFilePath);
        Assert.DoesNotContain("modelAcquisitionDeclinedPermanently", rawStored, StringComparison.Ordinal);
        Assert.ThrowsAny<JsonException>(() =>
        {
            using JsonDocument _ = JsonDocument.Parse(rawStored);
        });

        UserSettings reloaded = await store.LoadAsync(CancellationToken.None);
        Assert.True(reloaded.ModelAcquisitionDeclinedPermanently);
        Assert.Equal("siglip-v1", reloaded.LastModelAcquisitionPromptVersion);
        Assert.False(ShouldPromptOnStartup(isModelAvailable: false, reloaded));
    }

    private static bool ShouldPromptOnStartup(bool isModelAvailable, UserSettings settings) =>
        !isModelAvailable && !settings.ModelAcquisitionDeclinedPermanently;

    private static async Task WriteManifestAsync(string dir, string onnxSha256, string protoSha256)
    {
        var manifest = new ModelManifest(
            SchemaVersion: 1,
            Models:
            [
                new ModelEntry(
                    "siglip-vision-encoder",
                    "siglip-vision-encoder.onnx",
                    onnxSha256,
                    DownloadUrl: "https://example.invalid/onnx/model.onnx",
                    ExpectedBytes: 1024),
                new ModelEntry(
                    "category-prototypes",
                    "category-prototypes.bin",
                    protoSha256,
                    DownloadUrl: "https://example.invalid/category-prototypes.bin",
                    ExpectedBytes: 512),
            ],
            ConfidenceThreshold: 0.20f,
            ModelVersion: "siglip-v1");

        string json = JsonSerializer.Serialize(manifest, FolioInferenceJsonContext.Default.ModelManifest);
        await File.WriteAllTextAsync(Path.Join(dir, "manifest.json"), json);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
