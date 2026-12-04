using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using MetadataExtractor;
using MetadataExtractor.Formats.Avi;
using MetadataExtractor.Formats.QuickTime;
using Microsoft.Win32.SafeHandles;

namespace Folio.MediaInspect;

public interface IVideoMetadataExtractor
{
    Task<VideoMetadata?> TryExtractAsync(string canonicalPath, DetectedType type, CancellationToken cancellationToken = default);
}

/// <summary>
/// Extracts video container duration and basic dimensions via MetadataExtractor without decoding video frames (Rules.md CODE-05).
/// </summary>
public sealed class VideoMetadataExtractor : IVideoMetadataExtractor
{
    public async Task<VideoMetadata?> TryExtractAsync(
        string canonicalPath,
        DetectedType type,
        CancellationToken cancellationToken = default)
    {
        if (type is not (DetectedType.Mp4 or DetectedType.Mov or DetectedType.Avi or DetectedType.Mkv))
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
            return new VideoMetadata(null, null, null, null, null, null);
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

    public static VideoCategory ClassifyDuration(double? durationSeconds)
    {
        if (!durationSeconds.HasValue || double.IsNaN(durationSeconds.Value) || durationSeconds.Value <= 0.0)
        {
            return VideoCategory.ReviewRequired;
        }

        if (durationSeconds.Value < 10.0)
        {
            return VideoCategory.QuickClip;
        }

        if (durationSeconds.Value <= 60.0)
        {
            return VideoCategory.BRoll;
        }

        return VideoCategory.LongTake;
    }

    private static VideoMetadata? ExtractCore(string canonicalPath, CancellationToken cancellationToken)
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

        double? durationSeconds = null;
        uint? width = null;
        uint? height = null;
        double? frameRate = null;
        string? codec = null;
        DateTimeOffset? createdAt = null;

        foreach (MetadataExtractor.Directory dir in directories)
        {
            if (dir is QuickTimeMovieHeaderDirectory qtHeader)
            {
                object? durationObj = qtHeader.GetObject(QuickTimeMovieHeaderDirectory.TagDuration);
                if (durationObj is TimeSpan ts && ts.TotalSeconds > 0)
                {
                    durationSeconds = ts.TotalSeconds;
                }
                else if (qtHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagDuration, out long rawDuration) &&
                         qtHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagTimeScale, out long timeScale) &&
                         timeScale > 0 && rawDuration > 0)
                {
                    durationSeconds = (double)rawDuration / timeScale;
                }

                if (qtHeader.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out DateTime dt))
                {
                    createdAt = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
                }
            }
            else if (dir is QuickTimeTrackHeaderDirectory qtTrack)
            {
                if (!width.HasValue && qtTrack.TryGetInt32(QuickTimeTrackHeaderDirectory.TagWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (!height.HasValue && qtTrack.TryGetInt32(QuickTimeTrackHeaderDirectory.TagHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }
            }
            else if (dir is AviDirectory aviDir)
            {
                object? durObj = aviDir.GetObject(AviDirectory.TagDuration);
                if (durObj is TimeSpan aviTs && aviTs.TotalSeconds > 0)
                {
                    durationSeconds ??= aviTs.TotalSeconds;
                }
                else if (aviDir.TryGetDouble(AviDirectory.TagDuration, out double aviDurSec) && aviDurSec > 0)
                {
                    durationSeconds ??= aviDurSec;
                }

                if (!width.HasValue && aviDir.TryGetInt32(AviDirectory.TagWidth, out int w) && w > 0)
                {
                    width = (uint)w;
                }

                if (!height.HasValue && aviDir.TryGetInt32(AviDirectory.TagHeight, out int h) && h > 0)
                {
                    height = (uint)h;
                }

                if (!frameRate.HasValue && aviDir.TryGetDouble(AviDirectory.TagFramesPerSecond, out double fps) && fps > 0)
                {
                    frameRate = fps;
                }

                codec ??= aviDir.GetString(AviDirectory.TagVideoCodec)?.Trim();
            }
            else if (!durationSeconds.HasValue && dir.ContainsTag(AviDirectory.TagDuration))
            {
                if (double.TryParse(dir.GetDescription(AviDirectory.TagDuration), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    durationSeconds = parsed;
                }
            }
        }

        return new VideoMetadata(durationSeconds, width, height, frameRate, codec, createdAt);
    }
}
