using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

/// <summary>
/// Result produced by local visual photo classification or screenshot fast-path heuristics.
/// </summary>
public sealed record PhotoClassificationResult(
    MediaCategory Category,
    float Confidence,
    float[] AllSimilarities,
    string ModelVersion,
    long InferenceDurationMs,
    string? ExplanationSummary = null);

/// <summary>
/// Abstraction for local offline visual classification over preprocessed 224x224 RGB tensors.
/// </summary>
public interface IPhotoClassifier
{
    bool IsAvailable => true;

    string ModelId { get; }

    string ModelVersion { get; }

    string ModelSha256 { get; }

    float ConfidenceThreshold { get; }

    Task<PhotoClassificationResult> ClassifyAsync(float[] hwcPixels, CancellationToken cancellationToken);
}
