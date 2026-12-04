using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using MetadataExtractor;
using MetadataExtractor.Formats.Bmp;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.WebP;
using Microsoft.Win32.SafeHandles;

namespace Folio.MediaInspect;

public interface IImageMetadataExtractor
{
    Task<ImageMetadata?> TryExtractAsync(string canonicalPath, DetectedType type, CancellationToken cancellationToken = default);
}

/// <summary>
/// Extracts non-sensitive EXIF and header dimensions via MetadataExtractor without decoding pixels or retaining GPS coordinates (Rules.md PRIV-03, SEC-08).
/// </summary>
public sealed class ImageMetadataExtractor : IImageMetadataExtractor
{
    public const int MaxIfdDepth = 32;
    public const int MaxIfdEntries = 500;
    public const uint MaxDimensionPixels = 25_000;
    public const ulong MaxTotalPixels = 250_000_000UL;

    public async Task<ImageMetadata?> TryExtractAsync(
        string canonicalPath,
        DetectedType type,
        CancellationToken cancellationToken = default)
    {
        if (type is not (DetectedType.Jpeg or DetectedType.Png or DetectedType.Gif or DetectedType.WebP or DetectedType.Heic or DetectedType.Avif or DetectedType.Bmp))
        {
            return null;
        }

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            return await Task.Run(() => ExtractCore(canonicalPath, linkedCts.Token), linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ImageProcessingException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ImageMetadata? ExtractCore(string canonicalPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!SafeReadHandleOpener.TryOpenNonReparseReadFile(canonicalPath, out SafeFileHandle? handle, out _) || handle is null)
        {
            return null;
        }

        IReadOnlyList<MetadataExtractor.Directory> directories;
        using (handle)
        using (FileStream stream = new(handle, FileAccess.Read, bufferSize: 4096, isAsync: false))
        {
            directories = ImageMetadataReader.ReadMetadata(stream);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (directories.Count > MaxIfdDepth)
        {
            return null;
        }

        int totalTagCount = 0;
        bool hasGpsData = false;
        bool hasScreenshotSoftwareTag = false;
        string? cameraModel = null;
        string? exposureTime = null;
        DateTimeOffset? captureDate = null;
        uint width = 0;
        uint height = 0;

        foreach (MetadataExtractor.Directory dir in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            totalTagCount += dir.TagCount;
            if (totalTagCount > MaxIfdEntries)
            {
                return null;
            }

            if (dir is GpsDirectory gpsDir && gpsDir.TagCount > 0)
            {
                // Flag presence only; never extract or store GPS coordinates (Rules.md PRIV-03)
                hasGpsData = true;
                continue;
            }

            if (dir is JpegDirectory jpegDir)
            {
                if (width == 0 && jpegDir.TryGetInt32(JpegDirectory.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && jpegDir.TryGetInt32(JpegDirectory.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is PngDirectory pngDir)
            {
                if (width == 0 && pngDir.TryGetInt32(PngDirectory.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && pngDir.TryGetInt32(PngDirectory.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }

                foreach (Tag tag in pngDir.Tags)
                {
                    if (tag.Description is not null && tag.Description.Contains("Screenshot", StringComparison.OrdinalIgnoreCase))
                    {
                        hasScreenshotSoftwareTag = true;
                    }
                }
            }
            else if (dir is GifHeaderDirectory gifDir)
            {
                if (width == 0 && gifDir.TryGetInt32(GifHeaderDirectory.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && gifDir.TryGetInt32(GifHeaderDirectory.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is WebPDirectory webpDir)
            {
                if (width == 0 && webpDir.TryGetInt32(WebPDirectory.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && webpDir.TryGetInt32(WebPDirectory.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is BmpHeaderDirectory bmpDir)
            {
                if (width == 0 && bmpDir.TryGetInt32(BmpHeaderDirectory.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && bmpDir.TryGetInt32(BmpHeaderDirectory.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is ExifIfd0Directory ifd0Dir)
            {
                cameraModel ??= ifd0Dir.GetString(ExifDirectoryBase.TagModel)?.Trim();
                string? software = ifd0Dir.GetString(ExifDirectoryBase.TagSoftware);
                if (!string.IsNullOrEmpty(software) && software.Contains("Screenshot", StringComparison.OrdinalIgnoreCase))
                {
                    hasScreenshotSoftwareTag = true;
                }

                if (width == 0 && ifd0Dir.TryGetInt32(ExifDirectoryBase.TagImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && ifd0Dir.TryGetInt32(ExifDirectoryBase.TagImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is ExifSubIfdDirectory subIfdDir)
            {
                exposureTime ??= subIfdDir.GetDescription(ExifDirectoryBase.TagExposureTime);
                if (!captureDate.HasValue && subIfdDir.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out DateTime dt))
                {
                    captureDate = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), TimeSpan.Zero);
                }

                if (width == 0 && subIfdDir.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (height == 0 && subIfdDir.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else
            {
                // Fallback for XMP or generic text directories containing "Screenshot" software tag
                foreach (Tag tag in dir.Tags)
                {
                    if (tag.Name.Contains("Software", StringComparison.OrdinalIgnoreCase) &&
                        tag.Description is not null &&
                        tag.Description.Contains("Screenshot", StringComparison.OrdinalIgnoreCase))
                    {
                        hasScreenshotSoftwareTag = true;
                    }
                }
            }
        }

        if (width > MaxDimensionPixels || height > MaxDimensionPixels)
        {
            return null;
        }

        if ((ulong)width * height > MaxTotalPixels)
        {
            return null;
        }

        double aspectRatio = height > 0 ? Math.Round((double)width / height, 4) : 0.0;
        bool matchesScreenshotAspect = height > 0 && IsCommonScreenshotAspectRatio((double)width / height);
        bool isScreenshot = hasScreenshotSoftwareTag || matchesScreenshotAspect;

        return new ImageMetadata(
            width,
            height,
            aspectRatio,
            captureDate,
            string.IsNullOrWhiteSpace(cameraModel) ? null : cameraModel,
            string.IsNullOrWhiteSpace(exposureTime) ? null : exposureTime,
            isScreenshot,
            hasGpsData);
    }

    private static bool IsCommonScreenshotAspectRatio(double ratio) =>
        Math.Abs(ratio - (16.0 / 9.0)) <= 0.02 ||
        Math.Abs(ratio - (16.0 / 10.0)) <= 0.02 ||
        Math.Abs(ratio - (4.0 / 3.0)) <= 0.02;
}
