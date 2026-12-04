using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Com;

namespace Folio.MediaWorker;

/// <summary>
/// Shared WIC COM decode, bounds-checking, and pooled non-reparse bounded file read helpers
/// (via brokered duplicated handle or validated path fallback) used by both
/// <see cref="ThumbnailGenerator"/> and <see cref="TensorExtractor"/>.
/// </summary>
internal static class WicWorkerHelper
{
    public const int MaxInputFileBytes = 20 * 1024 * 1024;
    public const int MaxDimensionPixels = 25_000;
    public const long MaxPixelCount = 250_000_000L;
    public static readonly TimeSpan DecodeTimeout = TimeSpan.FromSeconds(5);

    public static bool IsSupportedImageType(DetectedType detectedType) =>
        detectedType is DetectedType.Jpeg
            or DetectedType.Png
            or DetectedType.Gif
            or DetectedType.Bmp
            or DetectedType.WebP;

    public static async Task<(byte[]? RentedBuffer, int ByteLength, string? ErrorMessage)> TryReadInputRentedAsync(
        string canonicalPath,
        IHandleBrokerClient? handleBroker,
        IRedactedLogger? logger,
        CancellationToken cancellationToken,
        bool allowPathFallback = true)
    {
        if (handleBroker is { IsConfigured: true })
        {
            (SafeFileHandle? brokerHandle, string? brokerError) = await handleBroker
                .RequestReadHandleAsync(canonicalPath, cancellationToken)
                .ConfigureAwait(false);

            if (brokerHandle is not null)
            {
                using (brokerHandle)
                {
                    if (TryReadBoundedFromHandle(brokerHandle, out byte[]? brokerBuffer, out int brokerLen, out string? handleReadError))
                    {
                        return (brokerBuffer, brokerLen, null);
                    }

                    return (null, 0, handleReadError ?? "Broker handle read failed");
                }
            }

            string safeReason = string.IsNullOrWhiteSpace(brokerError) ? "Unavailable" : brokerError;
            if (!allowPathFallback)
            {
                return (null, 0, safeReason);
            }

            if (logger is not null)
            {
                logger.LogSafeWarning("DuplicateHandle broker failed ({0}); falling back to path open.", safeReason);
            }
            else
            {
                Console.Error.WriteLine($"WARNING: DuplicateHandle broker failed ({safeReason}); falling back to path open.");
            }
        }

        if (!allowPathFallback)
        {
            return (null, 0, "Direct path open disabled");
        }

        if (TryReadBoundedFileRented(canonicalPath, out byte[]? pathBuffer, out int pathLen, out string? pathError))
        {
            return (pathBuffer, pathLen, null);
        }

        return (null, 0, pathError ?? "File not accessible");
    }

    public static bool TryReadBoundedFileRented(
        string canonicalPath,
        out byte[]? rentedBuffer,
        out int byteLength,
        out string? errorMessage)
    {
        rentedBuffer = null;
        byteLength = 0;
        errorMessage = null;

        const uint fileReadDataAndAttrs = 0x00100081; // FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE
        const FILE_FLAGS_AND_ATTRIBUTES openFlags =
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS |
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

        using SafeFileHandle handle = PInvoke.CreateFile(
            canonicalPath,
            fileReadDataAndAttrs,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            openFlags,
            null);

        if (handle.IsInvalid)
        {
            errorMessage = "File not found or inaccessible";
            return false;
        }

        return TryReadBoundedFromHandle(handle, out rentedBuffer, out byteLength, out errorMessage);
    }

    public static bool TryReadBoundedFromHandle(
        SafeFileHandle handle,
        out byte[]? rentedBuffer,
        out int byteLength,
        out string? errorMessage)
    {
        rentedBuffer = null;
        byteLength = 0;
        errorMessage = null;

        if (handle.IsInvalid)
        {
            errorMessage = "Invalid file handle";
            return false;
        }

        if (!PInvoke.GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
        {
            errorMessage = "File attributes unavailable";
            return false;
        }

        bool isReparse = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        bool isDirectory = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isReparse || isDirectory)
        {
            errorMessage = "Reparse points and directories are rejected";
            return false;
        }

        long fileSize = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        if (fileSize <= 0)
        {
            errorMessage = "Empty file";
            return false;
        }

        if (fileSize > MaxInputFileBytes)
        {
            errorMessage = "File exceeds 20 MB limit";
            return false;
        }

        int expectedLength = (int)fileSize;
        byte[]? rented = ArrayPool<byte>.Shared.Rent(expectedLength);
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 65_536, isAsync: false);
            int totalRead = 0;

            while (totalRead < expectedLength)
            {
                int chunk = stream.Read(rented, totalRead, expectedLength - totalRead);
                if (chunk == 0)
                {
                    break;
                }

                totalRead += chunk;
            }

            if (totalRead == expectedLength && stream.ReadByte() != -1)
            {
                ArrayPool<byte>.Shared.Return(rented);
                rented = null;
                errorMessage = "File exceeds 20 MB limit";
                return false;
            }

            if (totalRead == 0)
            {
                ArrayPool<byte>.Shared.Return(rented);
                rented = null;
                errorMessage = "Empty file";
                return false;
            }

            rentedBuffer = rented;
            byteLength = totalRead;
            rented = null; // Transferred ownership to caller to return after WIC decode.
            return true;
        }
        catch (IOException)
        {
            errorMessage = "File read failed";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            errorMessage = "Access denied";
            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static unsafe void CreateFactoryAndFirstFrame(
        byte[] inputBytes,
        int inputLength,
        out IWICImagingFactory factory,
        out IWICStream inputStream,
        out IWICBitmapDecoder decoder,
        out IWICBitmapFrameDecode frame,
        out uint srcWidth,
        out uint srcHeight)
    {
        IWICImagingFactory? localFactory = null;
        IWICStream? localInputStream = null;
        IWICBitmapDecoder? localDecoder = null;
        IWICBitmapFrameDecode? localFrame = null;

        try
        {
            PInvoke.CoCreateInstance(
                PInvoke.CLSID_WICImagingFactory,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                out IWICImagingFactory? createdFactory).ThrowOnFailure();

            localFactory = createdFactory ?? throw new InvalidDataException("WIC imaging factory could not be created.");
            localFactory.CreateStream(out localInputStream);
            localInputStream.InitializeFromMemory(inputBytes, (uint)inputLength);

            localDecoder = localFactory.CreateDecoderFromStream(
                localInputStream,
                null,
                WICDecodeOptions.WICDecodeMetadataCacheOnDemand);

            localDecoder.GetFrameCount(out uint frameCount);
            if (frameCount == 0)
            {
                throw new InvalidDataException("Image contains zero frames.");
            }

            localDecoder.GetFrame(0, out localFrame);
            localFrame.GetSize(out srcWidth, out srcHeight);

            if (srcWidth == 0 || srcHeight == 0 ||
                srcWidth > MaxDimensionPixels || srcHeight > MaxDimensionPixels ||
                (long)srcWidth * srcHeight > MaxPixelCount)
            {
                throw new InvalidDataException("Image dimensions exceed safety bounds.");
            }

            factory = localFactory;
            inputStream = localInputStream;
            decoder = localDecoder;
            frame = localFrame;
        }
        catch
        {
            SafeReleaseCom(localFrame);
            SafeReleaseCom(localDecoder);
            SafeReleaseCom(localInputStream);
            SafeReleaseCom(localFactory);
            throw;
        }
    }

    public static void SafeReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.FinalReleaseComObject(comObject);
        }
    }
}
