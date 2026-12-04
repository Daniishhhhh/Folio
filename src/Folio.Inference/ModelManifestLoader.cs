using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Security;

namespace Folio.Inference;

/// <summary>
/// Loads and cryptographically verifies bundled AI models against <c>models/manifest.json</c>
/// using fail-closed constant-time SHA-256 comparison (Rules.md SEC-07).
/// </summary>
public static class ModelManifestLoader
{
    public const string VisionEncoderModelName = "siglip-vision-encoder";
    public const string PrototypesModelName = "category-prototypes";
    public const string PlaceholderShaPrefix = "REPLACE_WITH_";
    public const string ModelNotConfiguredDebugMessage = "Model not yet configured — see MODEL_ACQUISITION.md";
    public const long MaxModelArtifactBytes = 2L * 1024L * 1024L * 1024L;

    public static bool IsPlaceholderSha256(string? sha256) =>
        !string.IsNullOrWhiteSpace(sha256) &&
        sha256.StartsWith(PlaceholderShaPrefix, StringComparison.Ordinal);

    public static bool ContainsUnconfiguredPlaceholders(ModelManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Models.Any(entry => IsPlaceholderSha256(entry.Sha256));
    }

    public static async Task<ModelManifest> LoadManifestMetadataAsync(
        string modelsDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
        {
            throw new ModelIntegrityException("manifest", "Model directory is unavailable.");
        }

        string manifestPath = Path.Join(modelsDirectory, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new ModelIntegrityException("manifest", "Model manifest file is missing.");
        }

        ModelManifest? manifest;
        try
        {
            await using FileStream manifestStream = new(
                manifestPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);

            manifest = await JsonSerializer.DeserializeAsync(
                manifestStream,
                FolioInferenceJsonContext.Default.ModelManifest,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new ModelIntegrityException("manifest", $"Model manifest could not be parsed ({ex.GetType().Name}).");
        }

        if (manifest is null || manifest.Models is null || manifest.Models.Count == 0 || string.IsNullOrWhiteSpace(manifest.ModelVersion))
        {
            throw new ModelIntegrityException("manifest", "Model manifest contains no valid model entries.");
        }

        ModelEntry? visionEntry = manifest.Models.FirstOrDefault(m =>
            string.Equals(m.Name, VisionEncoderModelName, StringComparison.Ordinal));
        ModelEntry? protoEntry = manifest.Models.FirstOrDefault(m =>
            string.Equals(m.Name, PrototypesModelName, StringComparison.Ordinal));

        if (visionEntry is null || protoEntry is null)
        {
            throw new ModelIntegrityException("manifest", "Model manifest is missing required vision encoder or prototype entries.");
        }

        foreach (ModelEntry entry in manifest.Models)
        {
            VerifySingleModelEntry(modelsDirectory, entry, cancellationToken);
        }

        return manifest;
    }

    public static async Task<(ModelManifest? Manifest, bool IsPlaceholder)> TryLoadAndVerifyAsync(
        string modelsDirectory,
        IRedactedLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ModelManifest manifest = await LoadManifestMetadataAsync(modelsDirectory, cancellationToken).ConfigureAwait(false);

        if (ContainsUnconfiguredPlaceholders(manifest))
        {
            logger?.LogSafeDebug(ModelNotConfiguredDebugMessage);
            return (null, true);
        }

        foreach (ModelEntry entry in manifest.Models)
        {
            await VerifySingleModelHashAsync(modelsDirectory, entry, cancellationToken).ConfigureAwait(false);
        }

        return (manifest, false);
    }

    public static async Task<ModelManifest> LoadAndVerifyAsync(
        string modelsDirectory,
        CancellationToken cancellationToken = default)
    {
        ModelManifest manifest = await LoadManifestMetadataAsync(modelsDirectory, cancellationToken).ConfigureAwait(false);

        if (ContainsUnconfiguredPlaceholders(manifest))
        {
            throw new ModelIntegrityException(VisionEncoderModelName, ModelNotConfiguredDebugMessage);
        }

        foreach (ModelEntry entry in manifest.Models)
        {
            await VerifySingleModelHashAsync(modelsDirectory, entry, cancellationToken).ConfigureAwait(false);
        }

        return manifest;
    }

    public static async Task<(bool Success, string? ErrorMessage)> VerifyAsync(
        string modelsDirectory,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _ = await LoadAndVerifyAsync(modelsDirectory, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (ModelIntegrityException ex)
        {
            return (false, ex.Message);
        }
    }

    public static string ResolveSafeArtifactPath(string modelsDirectory, ModelEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsDirectory);
        ArgumentNullException.ThrowIfNull(entry);

        if (string.IsNullOrWhiteSpace(entry.File) ||
            entry.File.Contains('/', StringComparison.Ordinal) ||
            entry.File.Contains('\\', StringComparison.Ordinal) ||
            entry.File.Contains("..", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(entry.File), entry.File, StringComparison.Ordinal))
        {
            throw new ModelIntegrityException(entry.Name, $"Invalid artifact filename declared for '{entry.Name}'.");
        }

        return Path.Join(modelsDirectory, entry.File);
    }

    private static void VerifySingleModelEntry(string modelsDirectory, ModelEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ModelIntegrityException("unknown", "Manifest contains an unnamed model entry.");
        }

        _ = ResolveSafeArtifactPath(modelsDirectory, entry);

        if (IsPlaceholderSha256(entry.Sha256))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(entry.Sha256) || entry.Sha256.Length != 64)
        {
            throw new ModelIntegrityException(entry.Name, $"Manifest declares malformed SHA-256 digest for '{entry.Name}'.");
        }
    }

    private static async Task VerifySingleModelHashAsync(
        string modelsDirectory,
        ModelEntry entry,
        CancellationToken cancellationToken)
    {
        byte[] expectedHashBytes;
        try
        {
            expectedHashBytes = Convert.FromHexString(entry.Sha256);
        }
        catch (FormatException)
        {
            throw new ModelIntegrityException(entry.Name, $"Manifest SHA-256 hex digest is invalid for '{entry.Name}'.");
        }

        if (expectedHashBytes.Length != 32)
        {
            throw new ModelIntegrityException(entry.Name, $"Manifest SHA-256 digest length is invalid for '{entry.Name}'.");
        }

        string filePath = ResolveSafeArtifactPath(modelsDirectory, entry);
        if (!File.Exists(filePath))
        {
            throw new ModelIntegrityException(entry.Name, $"Model artifact missing for '{entry.Name}'.");
        }

        byte[] actualHashBytes;
        try
        {
            await using FileStream stream = new(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: Sha256StreamHasher.ChunkBufferBytes,
                useAsync: true);

            actualHashBytes = await Sha256StreamHasher
                .ComputeHashBytesAsync(stream, MaxModelArtifactBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ModelIntegrityException(entry.Name, $"Failed reading model artifact '{entry.Name}' ({ex.GetType().Name}).");
        }

        if (!CryptographicOperations.FixedTimeEquals(actualHashBytes, expectedHashBytes))
        {
            throw new ModelIntegrityException(entry.Name, $"SHA-256 integrity verification failed for '{entry.Name}'.");
        }
    }
}
