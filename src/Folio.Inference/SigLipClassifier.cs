using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.ML.OnnxRuntime;

namespace Folio.Inference;

/// <summary>
/// Local offline SigLIP image classifier combining ONNX Runtime (DirectML with CPU fallback)
/// and L2-normalized category prototype cosine similarity scoring (OAD-3 resolved).
/// </summary>
public sealed class SigLipClassifier : IPhotoClassifier, IDisposable
{
    public const int ImageSize = 224;
    public const int Channels = 3;
    public const int ExpectedInputFloats = ImageSize * ImageSize * Channels; // 150,528

    private readonly InferenceSession? _session;
    private readonly Func<float[], float[]>? _customEvaluator;
    private readonly CategoryPrototypes _prototypes;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private bool _disposed;

    public SigLipClassifier(
        InferenceSession session,
        CategoryPrototypes prototypes,
        float confidenceThreshold,
        string modelVersion = "siglip-v1",
        string modelId = ModelManifestLoader.VisionEncoderModelName,
        string modelSha256 = "",
        string inputName = "pixel_values",
        string outputName = "image_embeds")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(prototypes);

        _session = session;
        _prototypes = prototypes;
        ConfidenceThreshold = confidenceThreshold;
        ModelVersion = modelVersion;
        ModelId = modelId;
        ModelSha256 = modelSha256;
        _inputName = inputName;
        _outputName = outputName;
    }

    internal SigLipClassifier(
        Func<float[], float[]> customEvaluator,
        CategoryPrototypes prototypes,
        float confidenceThreshold,
        string modelVersion = "siglip-v1",
        string modelId = ModelManifestLoader.VisionEncoderModelName,
        string modelSha256 = "TEST")
    {
        ArgumentNullException.ThrowIfNull(customEvaluator);
        ArgumentNullException.ThrowIfNull(prototypes);

        _customEvaluator = customEvaluator;
        _prototypes = prototypes;
        ConfidenceThreshold = confidenceThreshold;
        ModelVersion = modelVersion;
        ModelId = modelId;
        ModelSha256 = modelSha256;
        _inputName = "pixel_values";
        _outputName = "image_embeds";
    }

    public string ModelId { get; }

    public string ModelVersion { get; }

    public string ModelSha256 { get; }

    public float ConfidenceThreshold { get; }

    public static SigLipClassifier CreateForTesting(
        Func<float[], float[]> evaluator,
        CategoryPrototypes prototypes,
        float confidenceThreshold = 0.20f,
        string modelVersion = "siglip-test-v1") =>
        new(evaluator, prototypes, confidenceThreshold, modelVersion);

    public static async Task<(SigLipClassifier? Classifier, bool IsAvailable)> TryLoadVerifiedAsync(
        string modelsDirectory,
        IRedactedLogger logger,
        bool preferDirectMl = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);

        ModelManifest manifest;
        try
        {
            (ModelManifest? verifiedManifest, bool isPlaceholder) = await ModelManifestLoader
                .TryLoadAndVerifyAsync(modelsDirectory, logger, cancellationToken)
                .ConfigureAwait(false);

            if (isPlaceholder || verifiedManifest is null)
            {
                return (null, false);
            }

            manifest = verifiedManifest;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ModelIntegrityException ex)
        {
            logger.LogSafeWarning("Photo classification unavailable: model verification failed ({ModelName}).", ex.ModelName);
            return (null, false);
        }

        ModelEntry? visionEntry = null;
        ModelEntry? protoEntry = null;
        foreach (ModelEntry entry in manifest.Models)
        {
            if (string.Equals(entry.Name, ModelManifestLoader.VisionEncoderModelName, StringComparison.Ordinal))
            {
                visionEntry = entry;
            }
            else if (string.Equals(entry.Name, ModelManifestLoader.PrototypesModelName, StringComparison.Ordinal))
            {
                protoEntry = entry;
            }
        }

        if (visionEntry is null || protoEntry is null || protoEntry.CategoryOrder is null)
        {
            logger.LogSafeWarning("Photo classification unavailable: required model metadata entries are incomplete.");
            return (null, false);
        }

        string onnxPath = ModelManifestLoader.ResolveSafeArtifactPath(modelsDirectory, visionEntry);
        string prototypesPath = ModelManifestLoader.ResolveSafeArtifactPath(modelsDirectory, protoEntry);
        int vectorDim = protoEntry.VectorDim ?? (visionEntry.EmbeddingDim > 0 ? visionEntry.EmbeddingDim : 768);

        CategoryPrototypes prototypes;
        try
        {
            prototypes = PrototypeLoader.LoadPrototypes(prototypesPath, vectorDim, protoEntry.CategoryOrder);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogSafeWarning("Photo classification unavailable: prototype matrix load failed ({ErrorType}).", ex.GetType().Name);
            return (null, false);
        }

        InferenceSession? session = TryCreateInferenceSession(onnxPath, preferDirectMl, logger);
        if (session is null)
        {
            return (null, false);
        }

        var classifier = new SigLipClassifier(
            session,
            prototypes,
            manifest.ConfidenceThreshold,
            manifest.ModelVersion,
            visionEntry.Name,
            visionEntry.Sha256,
            string.IsNullOrWhiteSpace(visionEntry.InputName) ? "pixel_values" : visionEntry.InputName,
            string.IsNullOrWhiteSpace(visionEntry.OutputName) ? "image_embeds" : visionEntry.OutputName);

        logger.LogSafeInfo("Initialized offline SigLIP classifier version {ModelVersion}.", manifest.ModelVersion);
        return (classifier, true);
    }

    private static InferenceSession? TryCreateInferenceSession(
        string verifiedOnnxPath,
        bool preferDirectMl,
        IRedactedLogger logger)
    {
        if (preferDirectMl)
        {
            try
            {
                using var dmlOptions = CreateBaseSessionOptions();
                dmlOptions.AppendExecutionProvider_DML(0);
                return new InferenceSession(verifiedOnnxPath, dmlOptions);
            }
            catch (OnnxRuntimeException ex)
            {
                logger.LogSafeWarning("DirectML execution provider unavailable ({ErrorType}); falling back to CPU EP.", ex.GetType().Name);
            }
        }

        try
        {
            using var cpuOptions = CreateBaseSessionOptions();
            return new InferenceSession(verifiedOnnxPath, cpuOptions);
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or IOException or InvalidDataException)
        {
            logger.LogSafeWarning("Failed initializing ONNX CPU inference session ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    private static SessionOptions CreateBaseSessionOptions() =>
        new()
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
        };

    public async Task<PhotoClassificationResult> ClassifyAsync(float[] hwcPixels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hwcPixels);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (hwcPixels.Length != ExpectedInputFloats)
        {
            throw new ArgumentException($"Expected {ExpectedInputFloats} float32 pixel values, received {hwcPixels.Length}.", nameof(hwcPixels));
        }

        var stopwatch = Stopwatch.StartNew();
        float[] nchwTensor = TransposeHwcToNchw(hwcPixels);
        float[] rawEmbedding = await RunEmbeddingAsync(nchwTensor, cancellationToken).ConfigureAwait(false);
        return ScoreEmbedding(rawEmbedding, _prototypes, ConfidenceThreshold, ModelVersion, stopwatch.ElapsedMilliseconds);
    }

    private async Task<float[]> RunEmbeddingAsync(float[] nchwTensor, CancellationToken cancellationToken)
    {
        if (_customEvaluator is not null)
        {
            return _customEvaluator(nchwTensor);
        }

        await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long[] inputShape = [1L, Channels, ImageSize, ImageSize];
            using OrtValue inputTensor = OrtValue.CreateTensorValueFromMemory(nchwTensor, inputShape);
            using var runOptions = new RunOptions();

            string[] inputNames = [_inputName];
            OrtValue[] inputValues = [inputTensor];
            string[] outputNames = [_outputName];

            using IDisposableReadOnlyCollection<OrtValue> outputs = RunSessionWithTranslation(inputNames, inputValues, outputNames, runOptions);

            if (outputs.Count == 0)
            {
                throw new InvalidDataException("ONNX inference returned no output tensors.");
            }

            ReadOnlySpan<float> span = outputs[0].GetTensorDataAsSpan<float>();
            return span.ToArray();
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    private IDisposableReadOnlyCollection<OrtValue> RunSessionWithTranslation(
        string[] inputNames,
        OrtValue[] inputValues,
        string[] outputNames,
        RunOptions runOptions)
    {
        try
        {
            return _session!.Run(runOptions, inputNames, inputValues, outputNames);
        }
        catch (OnnxRuntimeException ex)
        {
            throw new InvalidDataException($"ONNX inference execution failed ({ex.GetType().Name}).", ex);
        }
    }

    /// <summary>
    /// Transposes HWC [224, 224, 3] into NCHW [1, 3, 224, 224].
    /// </summary>
    public static float[] TransposeHwcToNchw(float[] hwcPixels)
    {
        ArgumentNullException.ThrowIfNull(hwcPixels);
        if (hwcPixels.Length != ExpectedInputFloats)
        {
            throw new ArgumentException($"Expected {ExpectedInputFloats} elements.", nameof(hwcPixels));
        }

        const int channelStride = ImageSize * ImageSize;
        float[] nchw = new float[ExpectedInputFloats];

        for (int h = 0; h < ImageSize; h++)
        {
            int rowBase = h * ImageSize;
            for (int w = 0; w < ImageSize; w++)
            {
                int pixelIndex = rowBase + w;
                int hwcBase = pixelIndex * Channels;
                nchw[pixelIndex] = hwcPixels[hwcBase];
                nchw[channelStride + pixelIndex] = hwcPixels[hwcBase + 1];
                nchw[2 * channelStride + pixelIndex] = hwcPixels[hwcBase + 2];
            }
        }

        return nchw;
    }

    /// <summary>
    /// L2-normalizes the vision embedding and computes raw cosine similarity against category prototypes (OAD-3).
    /// </summary>
    public static PhotoClassificationResult ScoreEmbedding(
        float[] rawEmbedding,
        CategoryPrototypes prototypes,
        float confidenceThreshold,
        string modelVersion,
        long durationMs)
    {
        ArgumentNullException.ThrowIfNull(rawEmbedding);
        ArgumentNullException.ThrowIfNull(prototypes);

        float[] emptySimilarities = new float[prototypes.CategoryCount];
        if (rawEmbedding.Length != prototypes.VectorDimension)
        {
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: emptySimilarities,
                ModelVersion: modelVersion,
                InferenceDurationMs: durationMs,
                ExplanationSummary: "Embedding dimension mismatch routed to Review Required.");
        }

        double normSquared = 0.0;
        for (int i = 0; i < rawEmbedding.Length; i++)
        {
            float v = rawEmbedding[i];
            if (!float.IsFinite(v))
            {
                return new PhotoClassificationResult(
                    MediaCategory.ReviewRequired,
                    Confidence: 0.0f,
                    AllSimilarities: emptySimilarities,
                    ModelVersion: modelVersion,
                    InferenceDurationMs: durationMs,
                    ExplanationSummary: "Non-finite embedding output routed to Review Required.");
            }

            normSquared += (double)v * v;
        }

        double norm = Math.Sqrt(normSquared);
        if (norm <= 1e-12 || !double.IsFinite(norm))
        {
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: emptySimilarities,
                ModelVersion: modelVersion,
                InferenceDurationMs: durationMs,
                ExplanationSummary: "Zero-norm embedding routed to Review Required.");
        }

        double invNorm = 1.0 / norm;
        float[] normalized = new float[rawEmbedding.Length];
        for (int i = 0; i < rawEmbedding.Length; i++)
        {
            normalized[i] = (float)(rawEmbedding[i] * invNorm);
        }

        float[] similarities = new float[prototypes.CategoryCount];
        int bestIndex = 0;
        float bestSimilarity = float.NegativeInfinity;

        for (int c = 0; c < prototypes.CategoryCount; c++)
        {
            double dot = 0.0;
            for (int d = 0; d < prototypes.VectorDimension; d++)
            {
                dot += (double)normalized[d] * prototypes.Embeddings[c, d];
            }

            float sim = float.IsFinite((float)dot) ? (float)dot : 0.0f;
            similarities[c] = sim;
            if (sim > bestSimilarity)
            {
                bestSimilarity = sim;
                bestIndex = c;
            }
        }

        if (!float.IsFinite(bestSimilarity))
        {
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: 0.0f,
                AllSimilarities: similarities,
                ModelVersion: modelVersion,
                InferenceDurationMs: durationMs,
                ExplanationSummary: "Invalid similarity score routed to Review Required.");
        }

        MediaCategory bestCategory = ParsePhotoCategory(prototypes.CategoryNames[bestIndex]);
        float clampedConfidence = Math.Clamp(bestSimilarity, 0.0f, 1.0f);

        if (bestSimilarity < confidenceThreshold)
        {
            return new PhotoClassificationResult(
                MediaCategory.ReviewRequired,
                Confidence: clampedConfidence,
                AllSimilarities: similarities,
                ModelVersion: modelVersion,
                InferenceDurationMs: durationMs,
                ExplanationSummary: $"Raw cosine {clampedConfidence:F2} below threshold {confidenceThreshold:F2}; closest candidate {prototypes.CategoryNames[bestIndex]}.");
        }

        return new PhotoClassificationResult(
            bestCategory,
            Confidence: clampedConfidence,
            AllSimilarities: similarities,
            ModelVersion: modelVersion,
            InferenceDurationMs: durationMs,
            ExplanationSummary: $"Classified as {prototypes.CategoryNames[bestIndex]} with cosine confidence {clampedConfidence:F2} (threshold {confidenceThreshold:F2}).");
    }

    public static MediaCategory ParsePhotoCategory(string name)
    {
        if (string.Equals(name, "NightAndMoody", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "NightAndMood", StringComparison.OrdinalIgnoreCase))
        {
            return MediaCategory.NightAndMood;
        }

        return Enum.TryParse<MediaCategory>(name, ignoreCase: true, out MediaCategory parsed)
            ? parsed
            : MediaCategory.ReviewRequired;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session?.Dispose();
        _inferenceGate.Dispose();
    }
}
