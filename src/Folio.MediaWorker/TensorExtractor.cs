using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Windows.Win32;
using Windows.Win32.Graphics.Imaging;

namespace Folio.MediaWorker;

public interface ITensorExtractor
{
    Task<ClassificationTensorResponse> ExtractAsync(ClassificationTensorRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Extracts normalized 224x224x3 float32 RGB tensors in [-1.0, 1.0] via isolated WIC decoding
/// without transferring raw full-resolution photo bytes or EXIF metadata across IPC.
/// </summary>
public sealed class TensorExtractor : ITensorExtractor
{
    public const int TargetWidth = 224;
    public const int TargetHeight = 224;
    public const int Channels = 3;
    public const int ExpectedByteCount = TargetWidth * TargetHeight * Channels; // 150,528 bytes
    public const int ExpectedFloatCount = ExpectedByteCount;

    private readonly IHandleBrokerClient? _handleBroker;
    private readonly IRedactedLogger? _logger;
    private readonly bool _allowPathFallback;

    public TensorExtractor(
        IHandleBrokerClient? handleBroker = null,
        IRedactedLogger? logger = null,
        bool allowPathFallback = true)
    {
        _handleBroker = handleBroker;
        _logger = logger;
        _allowPathFallback = allowPathFallback;
    }

    public async Task<ClassificationTensorResponse> ExtractAsync(
        ClassificationTensorRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();

        if (!WicWorkerHelper.IsSupportedImageType(request.DetectedType))
        {
            return new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: "UnsupportedFormat",
                ExtractionDurationMs: stopwatch.ElapsedMilliseconds);
        }

        if (string.IsNullOrWhiteSpace(request.CanonicalPath) || request.CanonicalPath.Contains('\0', StringComparison.Ordinal))
        {
            return new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: nameof(ArgumentException),
                ExtractionDurationMs: stopwatch.ElapsedMilliseconds);
        }

        (byte[]? inputBytes, int inputLength, string? readError) = await WicWorkerHelper
            .TryReadInputRentedAsync(request.CanonicalPath, _handleBroker, _logger, cancellationToken, _allowPathFallback)
            .ConfigureAwait(false);

        if (inputBytes is null || inputLength <= 0)
        {
            return new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: readError ?? nameof(IOException),
                ExtractionDurationMs: stopwatch.ElapsedMilliseconds);
        }

        try
        {
            float[] tensor = await Task.Run(
                () => DecodeScaleAndNormalize(inputBytes, inputLength),
                cancellationToken).WaitAsync(WicWorkerHelper.DecodeTimeout, cancellationToken).ConfigureAwait(false);

            return new ClassificationTensorResponse(
                request.RequestId,
                Success: true,
                Float32Pixels: tensor,
                ErrorMessage: null,
                ExtractionDurationMs: stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidDataException or COMException or IOException or UnauthorizedAccessException)
        {
            return new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: ex.GetType().Name,
                ExtractionDurationMs: stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inputBytes);
        }
    }

    private static unsafe float[] DecodeScaleAndNormalize(byte[] inputBytes, int inputLength)
    {
        IWICImagingFactory? factory = null;
        IWICStream? inputStream = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frame = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;

        try
        {
            WicWorkerHelper.CreateFactoryAndFirstFrame(
                inputBytes,
                inputLength,
                out factory,
                out inputStream,
                out decoder,
                out frame,
                out _,
                out _);

            factory.CreateBitmapScaler(out scaler);
            scaler.Initialize(frame, TargetWidth, TargetHeight, WICBitmapInterpolationMode.WICBitmapInterpolationModeFant);

            factory.CreateFormatConverter(out converter);
            Guid targetPixelFormat = PInvoke.GUID_WICPixelFormat24bppRGB;
            converter.Initialize(
                scaler,
                &targetPixelFormat,
                WICBitmapDitherType.WICBitmapDitherTypeNone,
                null!,
                0.0,
                WICBitmapPaletteType.WICBitmapPaletteTypeCustom);

            const uint stride = TargetWidth * Channels;
            byte[] rgbBytes = ArrayPool<byte>.Shared.Rent(ExpectedByteCount);
            try
            {
                converter.CopyPixels(null, stride, ExpectedByteCount, rgbBytes);

                float[] normalized = new float[ExpectedFloatCount];
                for (int i = 0; i < ExpectedFloatCount; i++)
                {
                    normalized[i] = (rgbBytes[i] / 255.0f - 0.5f) / 0.5f;
                }

                return normalized;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgbBytes);
            }
        }
        finally
        {
            WicWorkerHelper.SafeReleaseCom(converter);
            WicWorkerHelper.SafeReleaseCom(scaler);
            WicWorkerHelper.SafeReleaseCom(frame);
            WicWorkerHelper.SafeReleaseCom(decoder);
            WicWorkerHelper.SafeReleaseCom(inputStream);
            WicWorkerHelper.SafeReleaseCom(factory);
        }
    }
}
