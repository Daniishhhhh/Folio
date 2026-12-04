using System;
using System.IO;
using Folio.Core;
using Microsoft.Win32.SafeHandles;

namespace Folio.MediaInspect;

public interface IMagicByteInspector
{
    MagicByteResult Inspect(string canonicalPath);
}

/// <summary>
/// Reads at most 16 leading bytes from a handle opened with FILE_FLAG_OPEN_REPARSE_POINT to detect true file signatures (Rules.md SEC-06).
/// </summary>
public sealed class MagicByteInspector : IMagicByteInspector
{
    public MagicByteResult Inspect(string canonicalPath)
    {
        string declaredExtension = string.IsNullOrWhiteSpace(canonicalPath)
            ? string.Empty
            : Path.GetExtension(canonicalPath).ToLowerInvariant();

        try
        {
            if (!SafeReadHandleOpener.TryOpenNonReparseReadFile(canonicalPath, out SafeFileHandle? handle, out _) || handle is null)
            {
                return new MagicByteResult(DetectedType.Unreadable, declaredExtension, false, [], 0);
            }

            using (handle)
            {
                Span<byte> header = stackalloc byte[16];
                int totalRead = 0;

                while (totalRead < 16)
                {
                    int read = RandomAccess.Read(handle, header[totalRead..], totalRead);
                    if (read <= 0)
                    {
                        break;
                    }

                    totalRead += read;
                }

                ReadOnlySpan<byte> slice = header[..totalRead];
                DetectedType detected = MatchSignature(slice);
                bool extensionMatches = DoesExtensionMatch(declaredExtension, detected);

                return new MagicByteResult(
                    detected,
                    declaredExtension,
                    extensionMatches,
                    totalRead == 0 ? [] : slice.ToArray(),
                    totalRead);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new MagicByteResult(DetectedType.Unreadable, declaredExtension, false, [], 0);
        }
        catch (IOException)
        {
            return new MagicByteResult(DetectedType.Unreadable, declaredExtension, false, [], 0);
        }
    }

    private static DetectedType MatchSignature(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
        {
            return DetectedType.Jpeg;
        }

        if (h.Length >= 8 && h[..8].SequenceEqual([(byte)0x89, (byte)0x50, (byte)0x4E, (byte)0x47, (byte)0x0D, (byte)0x0A, (byte)0x1A, (byte)0x0A]))
        {
            return DetectedType.Png;
        }

        if (h.Length >= 6 && (h[..6].SequenceEqual("GIF87a"u8) || h[..6].SequenceEqual("GIF89a"u8)))
        {
            return DetectedType.Gif;
        }

        if (h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return DetectedType.WebP;
        }

        if (h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h.Slice(8, 4).SequenceEqual("AVI "u8))
        {
            return DetectedType.Avi;
        }

        // ISO Base Media File Format brands checked specific-before-generic
        if (h.Length >= 12 && h.Slice(4, 8).SequenceEqual("ftypheic"u8))
        {
            return DetectedType.Heic;
        }

        if (h.Length >= 12 && h.Slice(4, 8).SequenceEqual("ftypavif"u8))
        {
            return DetectedType.Avif;
        }

        if (h.Length >= 10 && h.Slice(4, 6).SequenceEqual("ftypqt"u8))
        {
            return DetectedType.Mov;
        }

        if (h.Length >= 8 && h.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return DetectedType.Mp4;
        }

        if (h.Length >= 4 && h[..4].SequenceEqual([(byte)0x1A, (byte)0x45, (byte)0xDF, (byte)0xA3]))
        {
            return DetectedType.Mkv;
        }

        if (h.Length >= 4 && h[..4].SequenceEqual("%PDF"u8))
        {
            return DetectedType.Pdf;
        }

        if (h.Length >= 4 && h[..4].SequenceEqual([(byte)0x50, (byte)0x4B, (byte)0x03, (byte)0x04]))
        {
            return DetectedType.Zip;
        }

        if (h.Length >= 6 && h[..6].SequenceEqual([(byte)0x37, (byte)0x7A, (byte)0xBC, (byte)0xAF, (byte)0x27, (byte)0x1C]))
        {
            return DetectedType.SevenZip;
        }

        if (h.Length >= 6 && h[..6].SequenceEqual([(byte)0x52, (byte)0x61, (byte)0x72, (byte)0x21, (byte)0x1A, (byte)0x07]))
        {
            return DetectedType.Rar;
        }

        if (h.Length >= 2 && h[..2].SequenceEqual("BM"u8))
        {
            return DetectedType.Bmp;
        }

        return DetectedType.Unknown;
    }

    private static bool DoesExtensionMatch(string ext, DetectedType type) =>
        type switch
        {
            DetectedType.Jpeg => ext is ".jpg" or ".jpeg" or ".jpe" or ".jfif",
            DetectedType.Png => ext is ".png",
            DetectedType.Gif => ext is ".gif",
            DetectedType.WebP => ext is ".webp",
            DetectedType.Heic => ext is ".heic" or ".heif",
            DetectedType.Avif => ext is ".avif",
            DetectedType.Mp4 => ext is ".mp4" or ".m4v",
            DetectedType.Mov => ext is ".mov",
            DetectedType.Avi => ext is ".avi",
            DetectedType.Mkv => ext is ".mkv" or ".webm",
            DetectedType.Pdf => ext is ".pdf",
            DetectedType.Zip => ext is ".zip" or ".docx" or ".xlsx" or ".pptx",
            DetectedType.SevenZip => ext is ".7z",
            DetectedType.Rar => ext is ".rar",
            DetectedType.Bmp => ext is ".bmp",
            _ => false
        };
}
