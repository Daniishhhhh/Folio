using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;

namespace Folio.Inference;

/// <summary>
/// Consent-gated model acquisition service resolving download URLs strictly from <c>manifest.json</c>
/// and verifying downloaded files with constant-time SHA-256 before completion (Sprint 4 Conflict 1 Ruling, Option A).
/// </summary>
public sealed class ModelDownloadService : IModelDownloadService, IDisposable
{
    private const int DownloadChunkBytes = 64 * 1024;

#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): HttpClient singleton permitted ONLY in ModelDownloadService.
    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
#pragma warning restore RS0030

    private readonly IRedactedLogger _logger;

    public ModelDownloadService(IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): HttpClient singleton permitted ONLY in ModelDownloadService.
        _httpClient = SharedHttpClient;
#pragma warning restore RS0030
        _ownsHttpClient = false;
        _logger = logger;
    }

#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): internal mock handler constructor wraps HttpClient ONLY inside ModelDownloadService.
    internal ModelDownloadService(HttpMessageHandler messageHandler, IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(messageHandler);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClient = new HttpClient(messageHandler, disposeHandler: false);
        _ownsHttpClient = true;
        _logger = logger;
    }
#pragma warning restore RS0030

    public async Task<ModelDownloadResult> DownloadAsync(
        string destinationDirectory,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new ModelDownloadResult(false, "Destination model directory is invalid.");
        }

        Directory.CreateDirectory(destinationDirectory);

        string destManifestPath = Path.Join(destinationDirectory, "manifest.json");
        if (!File.Exists(destManifestPath))
        {
            string bundledManifest = Path.Join(AppContext.BaseDirectory, "models", "manifest.json");
            if (File.Exists(bundledManifest))
            {
                File.Copy(bundledManifest, destManifestPath);
            }
        }

        ModelManifest manifest;
        try
        {
            manifest = await ModelManifestLoader.LoadManifestMetadataAsync(destinationDirectory, ct).ConfigureAwait(false);
        }
        catch (ModelIntegrityException ex)
        {
            return new ModelDownloadResult(false, ex.Message);
        }

        if (ModelManifestLoader.ContainsUnconfiguredPlaceholders(manifest))
        {
            return new ModelDownloadResult(
                false,
                "Model checksums in manifest.json are unconfigured placeholders. See docs/MODEL_ACQUISITION.md.");
        }

        long estimatedTotalBytes = 0L;
        foreach (ModelEntry entry in manifest.Models)
        {
            if (string.IsNullOrWhiteSpace(entry.DownloadUrl) ||
                !Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return new ModelDownloadResult(false, $"Manifest download URL missing or invalid for '{entry.Name}'.");
            }

            if (entry.ExpectedBytes is > 0)
            {
                estimatedTotalBytes += entry.ExpectedBytes.Value;
            }
        }

        List<string> createdPaths = [];
        long aggregateBytes = 0L;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DownloadChunkBytes);

        try
        {
            foreach (ModelEntry entry in manifest.Models)
            {
                ct.ThrowIfCancellationRequested();

                string targetPath = ModelManifestLoader.ResolveSafeArtifactPath(destinationDirectory, entry);
                string partPath = string.Concat(targetPath, ".download");
                createdPaths.Add(partPath);

                Uri downloadUri = new(entry.DownloadUrl!, UriKind.Absolute);

#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): HttpClient request permitted ONLY in ModelDownloadService.
                using HttpResponseMessage response = await _httpClient
                    .GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
#pragma warning restore RS0030

                response.EnsureSuccessStatusCode();

                long entryTotal = response.Content.Headers.ContentLength ?? entry.ExpectedBytes ?? 0L;
                long reportedTotal = estimatedTotalBytes > 0 ? estimatedTotalBytes : entryTotal;
                long entryReceived = 0L;

                await using (Stream contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var fileStream = new FileStream(
                    partPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    DownloadChunkBytes,
                    useAsync: true))
                {
                    while (true)
                    {
                        int read = await contentStream.ReadAsync(buffer.AsMemory(0, DownloadChunkBytes), ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        if (entryReceived + read > ModelManifestLoader.MaxModelArtifactBytes)
                        {
                            throw new InvalidDataException($"Downloaded artifact '{entry.Name}' exceeded size limit.");
                        }

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        entryReceived += read;
                        aggregateBytes += read;
                        progress?.Report(new ModelDownloadProgress(entry.File, aggregateBytes, reportedTotal));
                    }

                    await fileStream.FlushAsync(ct).ConfigureAwait(false);
                }

                createdPaths.Add(targetPath);
                if (File.Exists(targetPath))
                {
                    File.Replace(partPath, targetPath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(partPath, targetPath);
                }
            }

            (bool verified, string? verifyError) = await ModelManifestLoader.VerifyAsync(destinationDirectory, ct).ConfigureAwait(false);
            if (!verified)
            {
                CleanupArtifacts(createdPaths, _logger);
                _logger.LogSafeWarning("Downloaded model integrity verification failed; partial artifacts removed.");
                return new ModelDownloadResult(false, verifyError ?? "Downloaded files failed SHA-256 verification.");
            }

            _logger.LogSafeInfo("Model artifacts downloaded and SHA-256 verified cleanly.");
            return new ModelDownloadResult(true, null);
        }
        catch (OperationCanceledException)
        {
            CleanupArtifacts(createdPaths, _logger);
            return new ModelDownloadResult(false, "Model download was cancelled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or TaskCanceledException)
        {
            CleanupArtifacts(createdPaths, _logger);
            _logger.LogSafeWarning("Model download failed ({0}); partial artifacts removed.", ex.GetType().Name);
            return new ModelDownloadResult(false, $"Model download failed ({ex.GetType().Name}). Check internet connection and retry.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): HttpClient disposal ONLY inside ModelDownloadService.
            _httpClient.Dispose();
#pragma warning restore RS0030
        }
    }

    private static void CleanupArtifacts(IReadOnlyList<string> paths, IRedactedLogger logger)
    {
        foreach (string path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): File.Delete permitted ONLY in ModelDownloadService for corrupt/failed partial cleanup.
                    File.Delete(path);
#pragma warning restore RS0030
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogSafeWarning("Failed deleting incomplete model download artifact ({0}).", ex.GetType().Name);
            }
        }
    }

#pragma warning disable RS0030 // Sprint 4 Conflict 1 Ruling (Option A): HttpClient creation permitted ONLY in ModelDownloadService.
    private static HttpClient CreateDefaultHttpClient() =>
        new()
        {
            Timeout = TimeSpan.FromMinutes(15),
        };
#pragma warning restore RS0030
}
