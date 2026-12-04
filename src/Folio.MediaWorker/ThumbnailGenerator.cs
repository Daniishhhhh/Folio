using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace Folio.MediaWorker;

/// <summary>
/// Generates sanitized JPEG thumbnails inside the isolated <c>Folio.MediaWorker</c> process.
/// </summary>
public interface IThumbnailGenerator
{
    Task<ThumbnailResponse> GenerateAsync(ThumbnailRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Windows Imaging Component (WIC) thumbnail generator with hard input caps,
/// aspect-preserving scaling, and full metadata stripping.
/// </summary>
public sealed class ThumbnailGenerator : IThumbnailGenerator
{
    public const int DefaultTargetSizePixels = 240;
    public const int MaxInputFileBytes = WicWorkerHelper.MaxInputFileBytes;
    public const int MaxOutputThumbnailBytes = 100 * 1024;
    public const int MaxDimensionPixels = WicWorkerHelper.MaxDimensionPixels;
    public const long MaxPixelCount = WicWorkerHelper.MaxPixelCount;

    private readonly IHandleBrokerClient? _handleBroker;
    private readonly IRedactedLogger? _logger;
    private readonly bool _allowPathFallback;

    public ThumbnailGenerator(
        IHandleBrokerClient? handleBroker = null,
        IRedactedLogger? logger = null,
        bool allowPathFallback = true)
    {
        _handleBroker = handleBroker;
        _logger = logger;
        _allowPathFallback = allowPathFallback;
    }

    public static bool IsSupportedImageType(DetectedType detectedType) =>
        WicWorkerHelper.IsSupportedImageType(detectedType);

    public async Task<ThumbnailResponse> GenerateAsync(ThumbnailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();

        if (!WicWorkerHelper.IsSupportedImageType(request.DetectedType))
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Unsupported format",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }

        if (string.IsNullOrWhiteSpace(request.CanonicalPath) || request.CanonicalPath.Contains('\0', StringComparison.Ordinal))
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Invalid file path",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }

        int requestedSize = request.RequestedSizePixels is >= 16 and <= 512
            ? request.RequestedSizePixels
            : DefaultTargetSizePixels;

        (byte[]? inputBytes, int inputLength, string? readError) = await WicWorkerHelper
            .TryReadInputRentedAsync(request.CanonicalPath, _handleBroker, _logger, cancellationToken, _allowPathFallback)
            .ConfigureAwait(false);

        if (inputBytes is null || inputLength <= 0)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: readError ?? "File not accessible",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }

        try
        {
            byte[] jpegBytes = await Task.Run(
                () => DecodeScaleAndEncodeJpeg(inputBytes, inputLength, requestedSize),
                cancellationToken).WaitAsync(WicWorkerHelper.DecodeTimeout, cancellationToken).ConfigureAwait(false);

            return new ThumbnailResponse(
                request.RequestId,
                Success: true,
                JpegBytes: jpegBytes,
                ErrorMessage: null,
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }
        catch (TimeoutException)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Decode timeout",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Invalid or oversized image",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }
        catch (COMException)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Codec decode failed",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }
        catch (IOException)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Stream error",
                GenerationDurationMs: stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inputBytes);
        }
    }

    private static unsafe byte[] DecodeScaleAndEncodeJpeg(byte[] inputBytes, int inputLength, int targetMaxSize)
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
                out uint srcWidth,
                out uint srcHeight);

            double scale = Math.Min((double)targetMaxSize / srcWidth, (double)targetMaxSize / srcHeight);
            if (scale > 1.0)
            {
                scale = 1.0;
            }

            uint destWidth = Math.Max(1u, (uint)Math.Round(srcWidth * scale));
            uint destHeight = Math.Max(1u, (uint)Math.Round(srcHeight * scale));

            IWICBitmapSource pixelSource = frame;
            if (destWidth != srcWidth || destHeight != srcHeight)
            {
                factory.CreateBitmapScaler(out scaler);
                scaler.Initialize(frame, destWidth, destHeight, WICBitmapInterpolationMode.WICBitmapInterpolationModeFant);
                pixelSource = scaler;
            }

            factory.CreateFormatConverter(out converter);
            Guid targetPixelFormat = PInvoke.GUID_WICPixelFormat24bppBGR;
            converter.Initialize(
                pixelSource,
                &targetPixelFormat,
                WICBitmapDitherType.WICBitmapDitherTypeNone,
                null!,
                0.0,
                WICBitmapPaletteType.WICBitmapPaletteTypeCustom);

            byte[] jpegBytes = EncodeToCleanJpeg(factory, converter, destWidth, destHeight, 0.82f);
            if (jpegBytes.Length > MaxOutputThumbnailBytes)
            {
                jpegBytes = EncodeToCleanJpeg(factory, converter, destWidth, destHeight, 0.65f);
            }

            if (jpegBytes.Length > MaxOutputThumbnailBytes)
            {
                throw new InvalidDataException("Encoded thumbnail exceeds maximum permitted byte size.");
            }

            return jpegBytes;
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

    private static unsafe byte[] EncodeToCleanJpeg(
        IWICImagingFactory factory,
        IWICFormatConverter source,
        uint width,
        uint height,
        float quality)
    {
        IStream? outputStream = null;
        IWICBitmapEncoder? encoder = null;
        IWICBitmapFrameEncode? frameEncode = null;
        IPropertyBag2? propertyBag = null;

        try
        {
            PInvoke.CreateStreamOnHGlobal(default, fDeleteOnRelease: true, out outputStream).ThrowOnFailure();

            Guid jpegContainer = PInvoke.GUID_ContainerFormatJpeg;
            encoder = factory.CreateEncoder(&jpegContainer, null);
            encoder.Initialize(outputStream, WICBitmapEncoderCacheOption.WICBitmapEncoderNoCache);

            encoder.CreateNewFrame(out frameEncode, ref propertyBag);
            if (propertyBag is not null)
            {
                fixed (char* namePtr = "ImageQuality")
                {
                    var prop = new PROPBAG2
                    {
                        dwType = 1, // PROPBAG2_TYPE_DATA
                        vt = VARENUM.VT_R4,
                        pstrName = new PWSTR(namePtr),
                    };
                    object[] values = [quality];
                    propertyBag.Write(1, &prop, values);
                }
            }

            frameEncode.Initialize(propertyBag!);
            frameEncode.SetSize(width, height);

            Guid pixelFormat = PInvoke.GUID_WICPixelFormat24bppBGR;
            frameEncode.SetPixelFormat(&pixelFormat);

            // Writing directly from pixel source into a fresh encoder frame omits source EXIF/GPS/XMP/ICC metadata.
            frameEncode.WriteSource(source, null);
            frameEncode.Commit();
            encoder.Commit();

            STATSTG stat;
            outputStream.Stat(&stat, STATFLAG.STATFLAG_NONAME);
            if (stat.cbSize == 0 || stat.cbSize > IpcFraming.MaxMessageBytes)
            {
                throw new InvalidDataException("Encoded JPEG output stream size is invalid.");
            }

            byte[] result = new byte[(int)stat.cbSize];
            outputStream.Seek(0, SeekOrigin.Begin, null);

            fixed (byte* bufferPtr = result)
            {
                uint offset = 0;
                while (offset < (uint)result.Length)
                {
                    uint bytesRead = 0;
                    outputStream.Read(bufferPtr + offset, (uint)result.Length - offset, &bytesRead).ThrowOnFailure();
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    offset += bytesRead;
                }

                if (offset != (uint)result.Length)
                {
                    throw new IOException("Incomplete read from encoded JPEG memory stream.");
                }
            }

            return result;
        }
        finally
        {
            WicWorkerHelper.SafeReleaseCom(propertyBag);
            WicWorkerHelper.SafeReleaseCom(frameEncode);
            WicWorkerHelper.SafeReleaseCom(encoder);
            WicWorkerHelper.SafeReleaseCom(outputStream);
        }
    }
}
