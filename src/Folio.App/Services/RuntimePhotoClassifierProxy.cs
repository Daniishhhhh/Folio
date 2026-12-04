using System;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;

namespace Folio.App.Services;

/// <summary>
/// Thread-safe application-lifetime holder delegating to the verified ONNX classifier
/// loaded once off the UI thread at startup (Task 3.4).
/// </summary>
public sealed class RuntimePhotoClassifierProxy : IPhotoClassifier, IDisposable
{
    private IPhotoClassifier? _inner;
    private bool _disposed;

    public void SetClassifier(IPhotoClassifier? classifier)
    {
        if (_disposed)
        {
            (classifier as IDisposable)?.Dispose();
            return;
        }

        IPhotoClassifier? previous = Interlocked.Exchange(ref _inner, classifier);
        if (!ReferenceEquals(previous, classifier))
        {
            (previous as IDisposable)?.Dispose();
        }
    }

    public bool IsAvailable => !_disposed && Volatile.Read(ref _inner) is { IsAvailable: true };

    public string ModelId => Volatile.Read(ref _inner)?.ModelId ?? "siglip-unavailable";

    public string ModelVersion => Volatile.Read(ref _inner)?.ModelVersion ?? "unavailable";

    public string ModelSha256 => Volatile.Read(ref _inner)?.ModelSha256 ?? "UNAVAILABLE";

    public float ConfidenceThreshold => Volatile.Read(ref _inner)?.ConfidenceThreshold ?? 0.20f;

    public Task<PhotoClassificationResult> ClassifyAsync(float[] hwcPixels, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IPhotoClassifier? classifier = Volatile.Read(ref _inner);
        if (classifier is null || !classifier.IsAvailable)
        {
            throw new InvalidOperationException("SigLIP classifier is unavailable.");
        }

        return classifier.ClassifyAsync(hwcPixels, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IPhotoClassifier? inner = Interlocked.Exchange(ref _inner, null);
        (inner as IDisposable)?.Dispose();
    }
}
