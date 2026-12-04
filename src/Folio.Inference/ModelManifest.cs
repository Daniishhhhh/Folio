using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Folio.Inference;

public sealed record ModelEntry(
    string Name,
    string File,
    string Sha256,
    string? LicenseId = null,
    int EmbeddingDim = 0,
    int[]? InputShape = null,
    string? InputName = null,
    string? OutputName = null,
    string[]? CategoryOrder = null,
    int? VectorDim = null,
    string? DownloadUrl = null,
    long? ExpectedBytes = null);

public sealed record ModelManifest(
    int SchemaVersion,
    IReadOnlyList<ModelEntry> Models,
    float ConfidenceThreshold,
    string ModelVersion);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ModelManifest))]
public sealed partial class FolioInferenceJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Exception thrown when an AI model manifest or model artifact fails integrity verification.
/// Never contains raw filesystem paths (Rules.md SEC-07, PRIV-01).
/// </summary>
public sealed class ModelIntegrityException : Exception
{
    public string ModelName { get; }

    public ModelIntegrityException()
        : this("unknown", "Model integrity verification failed.")
    {
    }

    public ModelIntegrityException(string modelName)
        : this(modelName, $"Model integrity verification failed for '{modelName}'.")
    {
    }

    public ModelIntegrityException(string modelName, string message)
        : base(message)
    {
        ModelName = string.IsNullOrWhiteSpace(modelName) ? "unknown" : modelName;
    }

    public ModelIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
        ModelName = "unknown";
    }
}
