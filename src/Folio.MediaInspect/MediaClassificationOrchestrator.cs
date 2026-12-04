using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;

namespace Folio.MediaInspect;

public interface IMediaClassificationOrchestrator
{
    bool IsClassificationAvailable { get; }

    Task<MediaInspectionResult> InspectAsync(ScannedFile file, CancellationToken cancellationToken);

    Task<PhotoClassificationResult> ClassifyAndPersistPhotoAsync(
        Guid scannedFileId,
        string canonicalPath,
        DetectedType detectedType,
        bool isScreenshot,
        CancellationToken cancellationToken);
}

/// <summary>
/// Coordinates header inspection, non-sensitive metadata extraction, screenshot heuristics,
/// local SigLIP photo classification, and persistence updates (Architecture.md §5).
/// </summary>
public sealed class MediaClassificationOrchestrator : IMediaClassificationOrchestrator
{
    private readonly IMagicByteInspector _magicInspector;
    private readonly IImageMetadataExtractor _imageExtractor;
    private readonly IVideoMetadataExtractor _videoExtractor;
    private readonly IScannedFileRepository _scannedFileRepository;
    private readonly IClassificationResultRepository _classificationRepository;
    private readonly IRedactedLogger _logger;
    private readonly IPhotoClassifier? _photoClassifier;
    private readonly IWorkerChannel? _workerChannel;
    private readonly SemaphoreSlim? _ipcGate;
    private readonly bool _deferNonScreenshotPhotoAi;

    public MediaClassificationOrchestrator(
        IMagicByteInspector magicInspector,
        IImageMetadataExtractor imageExtractor,
        IVideoMetadataExtractor videoExtractor,
        IScannedFileRepository scannedFileRepository,
        IClassificationResultRepository classificationRepository,
        IRedactedLogger logger,
        IPhotoClassifier? photoClassifier = null,
        IWorkerChannel? workerChannel = null,
        SemaphoreSlim? ipcConcurrencyGate = null,
        bool deferNonScreenshotPhotoAi = false)
    {
        ArgumentNullException.ThrowIfNull(magicInspector);
        ArgumentNullException.ThrowIfNull(imageExtractor);
        ArgumentNullException.ThrowIfNull(videoExtractor);
        ArgumentNullException.ThrowIfNull(scannedFileRepository);
        ArgumentNullException.ThrowIfNull(classificationRepository);
        ArgumentNullException.ThrowIfNull(logger);

        _magicInspector = magicInspector;
        _imageExtractor = imageExtractor;
        _videoExtractor = videoExtractor;
        _scannedFileRepository = scannedFileRepository;
        _classificationRepository = classificationRepository;
        _logger = logger;
        _photoClassifier = photoClassifier;
        _workerChannel = workerChannel;
        _ipcGate = ipcConcurrencyGate;
        _deferNonScreenshotPhotoAi = deferNonScreenshotPhotoAi;
    }

    public bool IsClassificationAvailable => _photoClassifier is { IsAvailable: true } && _workerChannel is not null;

    public async Task<MediaInspectionResult> InspectAsync(ScannedFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);

        Stopwatch sw = Stopwatch.StartNew();
        MagicByteResult magic = _magicInspector.Inspect(file.CanonicalPath);
        MediaKind mediaKind = MapDetectedTypeToMediaKind(magic.DetectedType);

        ImageMetadata? imageMetadata = null;
        VideoMetadata? videoMetadata = null;
        VideoCategory? videoCategory = null;
        PhotoClassificationResult? photoClassification = null;
        string? exifSummaryJson = null;

        if (mediaKind == MediaKind.Photo)
        {
            imageMetadata = await _imageExtractor.TryExtractAsync(file.CanonicalPath, magic.DetectedType, cancellationToken).ConfigureAwait(false);
            if (imageMetadata is not null)
            {
                exifSummaryJson = JsonSerializer.Serialize(new
                {
                    Width = imageMetadata.PixelWidth,
                    Height = imageMetadata.PixelHeight,
                    AspectRatio = imageMetadata.AspectRatio,
                    CameraModel = imageMetadata.CameraModel,
                    ExposureTime = imageMetadata.ExposureTime,
                    IsScreenshot = imageMetadata.IsScreenshot,
                    HasGpsData = imageMetadata.HasGpsData
                });
            }
        }
        else if (mediaKind == MediaKind.Video)
        {
            videoMetadata = await _videoExtractor.TryExtractAsync(file.CanonicalPath, magic.DetectedType, cancellationToken).ConfigureAwait(false);
            videoCategory = VideoMetadataExtractor.ClassifyDuration(videoMetadata?.DurationSeconds);
        }

        string signatureFormat = FormatSignatureName(magic.DetectedType);
        bool extensionMismatch = !magic.ExtensionMatchesMagic &&
                                 magic.DetectedType is not (DetectedType.Unknown or DetectedType.Unreadable);
        FileScanStatus scanStatus = magic.DetectedType == DetectedType.Unreadable
            ? FileScanStatus.Failed
            : FileScanStatus.Inspected;
        string? errorCode = magic.DetectedType == DetectedType.Unreadable ? "ERR_UNREADABLE_HEADER" : null;

        await _scannedFileRepository.UpdateInspectionResultAsync(
            file.Id,
            mediaKind,
            signatureFormat,
            extensionMismatch,
            videoMetadata?.DurationSeconds,
            exifSummaryJson,
            scanStatus,
            errorCode,
            cancellationToken).ConfigureAwait(false);

        if (mediaKind == MediaKind.Photo)
        {
            bool isScreenshot = imageMetadata?.IsScreenshot == true;
            if (isScreenshot || !_deferNonScreenshotPhotoAi)
            {
                photoClassification = await ClassifyAndPersistPhotoAsync(
                    file.Id,
                    file.CanonicalPath,
                    magic.DetectedType,
                    isScreenshot,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else if (mediaKind == MediaKind.Video && videoCategory.HasValue)
        {
            MediaCategory predictedCategory = MapVideoCategory(videoCategory.Value);
            bool isReview = videoCategory.Value == VideoCategory.ReviewRequired;
            double confidence = isReview ? 0.0 : 1.0;

            string explanation = videoMetadata?.DurationSeconds is double dur && dur > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $"Duration {dur:F1}s mapped deterministically to {predictedCategory}")
                : "Video container duration unavailable; routed to Review Required";

            string signalJson = JsonSerializer.Serialize(new
            {
                DurationSeconds = videoMetadata?.DurationSeconds,
                VideoWidth = videoMetadata?.VideoWidth,
                VideoHeight = videoMetadata?.VideoHeight,
                VideoCodec = videoMetadata?.VideoCodec
            });

            ClassificationResult classification = new(
                Guid.NewGuid(),
                file.Id,
                ModelId: "video-duration-v1",
                ModelVersion: "duration-v1",
                ModelSha256: "RULE_ENGINE",
                PredictedCategory: predictedCategory,
                ConfidenceScore: confidence,
                IsLowConfidence: isReview,
                ConfidenceThreshold: 1.0,
                ExplanationSummary: explanation,
                TopCandidatesJson: JsonSerializer.Serialize(new[] { new { Category = predictedCategory.ToString(), Score = confidence } }),
                SignalBreakdownJson: signalJson,
                UserOverrideCategory: null,
                ClassifiedAtUtc: DateTimeOffset.UtcNow);

            await _classificationRepository.UpsertAsync(classification, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            MediaCategory nonMediaCategory = mediaKind switch
            {
                MediaKind.Document => MediaCategory.Documents,
                MediaKind.Miscellaneous => MediaCategory.Miscellaneous,
                _ => MediaCategory.ReviewRequired
            };

            ClassificationResult classification = new(
                Guid.NewGuid(),
                file.Id,
                ModelId: "signature-rule-v1",
                ModelVersion: "signature-v1",
                ModelSha256: "RULE_ENGINE",
                PredictedCategory: nonMediaCategory,
                ConfidenceScore: nonMediaCategory == MediaCategory.ReviewRequired ? 0.0 : 1.0,
                IsLowConfidence: nonMediaCategory == MediaCategory.ReviewRequired,
                ConfidenceThreshold: 1.0,
                ExplanationSummary: $"Identified by binary signature ({signatureFormat}).",
                TopCandidatesJson: JsonSerializer.Serialize(new[] { new { Category = nonMediaCategory.ToString(), Score = nonMediaCategory == MediaCategory.ReviewRequired ? 0.0 : 1.0 } }),
                SignalBreakdownJson: JsonSerializer.Serialize(new { Signature = signatureFormat, ExtensionMismatch = extensionMismatch }),
                UserOverrideCategory: null,
                ClassifiedAtUtc: DateTimeOffset.UtcNow);

            await _classificationRepository.UpsertAsync(classification, cancellationToken).ConfigureAwait(false);
        }

        sw.Stop();
        _logger.LogSafeInfo(
            "Inspected file {FileId}: kind={MediaKind}, format={Format}, mismatch={Mismatch}, ms={DurationMs}.",
            file.Id,
            mediaKind,
            signatureFormat,
            extensionMismatch,
            sw.ElapsedMilliseconds);

        return new MediaInspectionResult(
            file.Id,
            magic,
            mediaKind,
            imageMetadata,
            videoMetadata,
            videoCategory,
            DateTimeOffset.UtcNow,
            sw.ElapsedMilliseconds,
            photoClassification);
    }

    public async Task<PhotoClassificationResult> ClassifyAndPersistPhotoAsync(
        Guid scannedFileId,
        string canonicalPath,
        DetectedType detectedType,
        bool isScreenshot,
        CancellationToken cancellationToken)
    {
        PhotoClassificationResult photoResult;
        string modelId;
        string modelSha256;
        float threshold;

        if (isScreenshot)
        {
            // Task 3.3D screenshot fast path: skip worker tensor IPC and ONNX inference completely.
            photoResult = new PhotoClassificationResult(
                MediaCategory.Screenshots,
                Confidence: 0.95f,
                AllSimilarities: new float[6],
                ModelVersion: "screenshot-heuristic-v1",
                InferenceDurationMs: 0,
                ExplanationSummary: "Classified via screenshot dimensions and metadata heuristic (95%).");
            modelId = "screenshot-heuristic";
            modelSha256 = "RULE_ENGINE";
            threshold = 0.95f;
        }
        else if (!IsClassificationAvailable)
        {
            photoResult = new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: new float[6],
                ModelVersion: "unavailable",
                InferenceDurationMs: 0,
                ExplanationSummary: "Photo classification unavailable — routed to Review Required.");
            modelId = "fallback-review";
            modelSha256 = "UNAVAILABLE";
            threshold = 0.20f;
        }
        else
        {
            photoResult = await ClassifyViaWorkerAndModelAsync(canonicalPath, detectedType, cancellationToken).ConfigureAwait(false);
            modelId = _photoClassifier!.ModelId;
            modelSha256 = _photoClassifier.ModelSha256;
            threshold = _photoClassifier.ConfidenceThreshold;
        }

        bool isLowConfidence = photoResult.Category == MediaCategory.ReviewRequired;
        string explanation = string.IsNullOrWhiteSpace(photoResult.ExplanationSummary)
            ? $"Classified as {photoResult.Category} ({photoResult.Confidence:F2})."
            : photoResult.ExplanationSummary;

        ClassificationResult record = new(
            Guid.NewGuid(),
            scannedFileId,
            ModelId: modelId,
            ModelVersion: string.IsNullOrWhiteSpace(photoResult.ModelVersion) ? "siglip-v1" : photoResult.ModelVersion,
            ModelSha256: modelSha256,
            PredictedCategory: photoResult.Category,
            ConfidenceScore: photoResult.Confidence,
            IsLowConfidence: isLowConfidence,
            ConfidenceThreshold: threshold,
            ExplanationSummary: explanation,
            TopCandidatesJson: JsonSerializer.Serialize(new[]
            {
                new { Category = photoResult.Category.ToString(), Score = photoResult.Confidence }
            }),
            SignalBreakdownJson: JsonSerializer.Serialize(new
            {
                AllSimilarities = photoResult.AllSimilarities,
                InferenceDurationMs = photoResult.InferenceDurationMs
            }),
            UserOverrideCategory: null,
            ClassifiedAtUtc: DateTimeOffset.UtcNow);

        await _classificationRepository.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
        return photoResult;
    }

    private async Task<PhotoClassificationResult> ClassifyViaWorkerAndModelAsync(
        string canonicalPath,
        DetectedType detectedType,
        CancellationToken cancellationToken)
    {
        float[]? pixels = null;
        bool gateAcquired = false;

        try
        {
            if (_ipcGate is not null)
            {
                await _ipcGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                gateAcquired = true;
            }

            ClassificationTensorResponse tensorResponse = await _workerChannel!.RequestTensorAsync(
                new ClassificationTensorRequest(Guid.NewGuid(), canonicalPath, detectedType),
                cancellationToken).ConfigureAwait(false);

            if (tensorResponse.Success && tensorResponse.Float32Pixels is { Length: 150_528 } tensorPixels)
            {
                pixels = tensorPixels;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            _logger.LogSafeWarning("Classification tensor IPC failed: {ErrorType}.", ex.GetType().Name);
        }
        finally
        {
            if (gateAcquired)
            {
                _ipcGate!.Release();
            }
        }

        if (pixels is null)
        {
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: new float[6],
                ModelVersion: _photoClassifier!.ModelVersion,
                InferenceDurationMs: 0,
                ExplanationSummary: "Tensor extraction failed or unsupported format; routed to Review Required.");
        }

        try
        {
            return await _photoClassifier!.ClassifyAsync(pixels, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException or TimeoutException)
        {
            _logger.LogSafeWarning("SigLIP classification failed: {ErrorType}.", ex.GetType().Name);
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: new float[6],
                ModelVersion: _photoClassifier!.ModelVersion,
                InferenceDurationMs: 0,
                ExplanationSummary: "ONNX classification error routed to Review Required.");
        }
    }

    private static MediaKind MapDetectedTypeToMediaKind(DetectedType type) =>
        type switch
        {
            DetectedType.Jpeg or DetectedType.Png or DetectedType.Gif or DetectedType.WebP or DetectedType.Heic or DetectedType.Avif or DetectedType.Bmp => MediaKind.Photo,
            DetectedType.Mp4 or DetectedType.Mov or DetectedType.Avi or DetectedType.Mkv => MediaKind.Video,
            DetectedType.Pdf => MediaKind.Document,
            DetectedType.Unreadable => MediaKind.Unreadable,
            _ => MediaKind.Miscellaneous
        };

    private static MediaCategory MapVideoCategory(VideoCategory cat) =>
        cat switch
        {
            VideoCategory.QuickClip => MediaCategory.QuickClips,
            VideoCategory.BRoll => MediaCategory.BRoll,
            VideoCategory.LongTake => MediaCategory.LongTakes,
            _ => MediaCategory.ReviewRequired
        };

    private static string FormatSignatureName(DetectedType type) =>
        type switch
        {
            DetectedType.Jpeg => "JPEG",
            DetectedType.Png => "PNG",
            DetectedType.Gif => "GIF",
            DetectedType.WebP => "WEBP",
            DetectedType.Heic => "HEIC",
            DetectedType.Avif => "AVIF",
            DetectedType.Mp4 => "MP4",
            DetectedType.Mov => "MOV",
            DetectedType.Avi => "AVI",
            DetectedType.Mkv => "MKV",
            DetectedType.Pdf => "PDF",
            DetectedType.Zip => "ZIP",
            DetectedType.SevenZip => "7Z",
            DetectedType.Rar => "RAR",
            DetectedType.Bmp => "BMP",
            DetectedType.Unreadable => "UNREADABLE",
            _ => "UNKNOWN"
        };
}
