using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaInspect;
using Xunit;

namespace Folio.UnitTests;

public sealed class MediaInspectTests
{
    [Fact]
    public void MagicByteInspector_IdentifiesSignatures_AndReadsAtMost16Bytes()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioMagicTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            MagicByteInspector inspector = new();

            string jpgPath = Path.Join(tempDir, "photo.jpg");
            File.WriteAllBytes(jpgPath, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);

            string pngPath = Path.Join(tempDir, "shot.png");
            File.WriteAllBytes(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);

            string gifPath = Path.Join(tempDir, "anim.gif");
            File.WriteAllBytes(gifPath, "GIF89a\x01\x00"u8.ToArray());

            string zipPath = Path.Join(tempDir, "archive.zip");
            File.WriteAllBytes(zipPath, [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00]);

            string emptyPath = Path.Join(tempDir, "empty.bin");
            File.WriteAllBytes(emptyPath, []);

            // Large 64KB file with JPEG magic header must still only read 16 bytes
            string largePath = Path.Join(tempDir, "spoofed_pdf.jpg");
            byte[] largePayload = new byte[65536];
            largePayload[0] = (byte)'%';
            largePayload[1] = (byte)'P';
            largePayload[2] = (byte)'D';
            largePayload[3] = (byte)'F';
            File.WriteAllBytes(largePath, largePayload);

            MagicByteResult jpg = inspector.Inspect(jpgPath);
            Assert.Equal(DetectedType.Jpeg, jpg.DetectedType);
            Assert.True(jpg.ExtensionMatchesMagic);
            Assert.Equal(6, jpg.BytesRead);

            MagicByteResult png = inspector.Inspect(pngPath);
            Assert.Equal(DetectedType.Png, png.DetectedType);
            Assert.True(png.ExtensionMatchesMagic);

            MagicByteResult gif = inspector.Inspect(gifPath);
            Assert.Equal(DetectedType.Gif, gif.DetectedType);
            Assert.True(gif.ExtensionMatchesMagic);

            MagicByteResult zip = inspector.Inspect(zipPath);
            Assert.Equal(DetectedType.Zip, zip.DetectedType);
            Assert.True(zip.ExtensionMatchesMagic);

            MagicByteResult empty = inspector.Inspect(emptyPath);
            Assert.Equal(DetectedType.Unknown, empty.DetectedType);
            Assert.Equal(0, empty.BytesRead);

            MagicByteResult spoofed = inspector.Inspect(largePath);
            Assert.Equal(DetectedType.Pdf, spoofed.DetectedType);
            Assert.False(spoofed.ExtensionMatchesMagic);
            Assert.Equal(16, spoofed.BytesRead);
            Assert.Equal(16, spoofed.Raw16Bytes.Length);

            MagicByteResult missing = inspector.Inspect(Path.Join(tempDir, "does_not_exist.jpg"));
            Assert.Equal(DetectedType.Unreadable, missing.DetectedType);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(1920u, 1080u)]
    [InlineData(2560u, 1440u)]
    public async Task ImageMetadataExtractor_DetectsScreenshotAspectRatios(uint width, uint height)
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioImgMetaTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string pngPath = Path.Join(tempDir, "screen.png");
            File.WriteAllBytes(pngPath, BuildMinimalPng(width, height));

            ImageMetadataExtractor extractor = new();
            ImageMetadata? meta = await extractor.TryExtractAsync(pngPath, DetectedType.Png, CancellationToken.None);

            Assert.NotNull(meta);
            Assert.Equal(width, meta!.PixelWidth);
            Assert.Equal(height, meta.PixelHeight);
            Assert.True(meta.IsScreenshot);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ImageMetadataExtractor_FlagsGpsPresenceOnly_WithZeroCoordinateProperties()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioGpsTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string jpgPath = Path.Join(tempDir, "with_gps.jpg");
            File.WriteAllBytes(jpgPath, BuildMinimalJpegWithGpsExif(100, 100));

            ImageMetadataExtractor extractor = new();
            ImageMetadata? meta = await extractor.TryExtractAsync(jpgPath, DetectedType.Jpeg, CancellationToken.None);

            Assert.NotNull(meta);
            Assert.True(meta!.HasGpsData);

            // Confirm ImageMetadata type itself exposes zero latitude/longitude fields or properties (Rules.md PRIV-03)
            string[] propNames = typeof(ImageMetadata).GetProperties().Select(p => p.Name).ToArray();
            Assert.DoesNotContain(propNames, n => n.Contains("Latitude", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(propNames, n => n.Contains("Longitude", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VideoMetadataExtractor_ExtractsMp4Duration_AndClassifiesCorrectly()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioVideoMetaTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);

            string quickPath = Path.Join(tempDir, "quick.mp4");
            string brollPath = Path.Join(tempDir, "broll.mp4");
            string longPath = Path.Join(tempDir, "long.mp4");

            File.WriteAllBytes(quickPath, BuildMinimalMp4(timescale: 1000, durationUnits: 5000));
            File.WriteAllBytes(brollPath, BuildMinimalMp4(timescale: 1000, durationUnits: 30000));
            File.WriteAllBytes(longPath, BuildMinimalMp4(timescale: 1000, durationUnits: 120000));

            VideoMetadataExtractor extractor = new();

            VideoMetadata? qMeta = await extractor.TryExtractAsync(quickPath, DetectedType.Mp4, CancellationToken.None);
            VideoMetadata? bMeta = await extractor.TryExtractAsync(brollPath, DetectedType.Mp4, CancellationToken.None);
            VideoMetadata? lMeta = await extractor.TryExtractAsync(longPath, DetectedType.Mp4, CancellationToken.None);

            Assert.NotNull(qMeta?.DurationSeconds);
            Assert.NotNull(bMeta?.DurationSeconds);
            Assert.NotNull(lMeta?.DurationSeconds);

            Assert.Equal(5.0, qMeta!.DurationSeconds!.Value, precision: 2);
            Assert.Equal(30.0, bMeta!.DurationSeconds!.Value, precision: 2);
            Assert.Equal(120.0, lMeta!.DurationSeconds!.Value, precision: 2);

            Assert.Equal(VideoCategory.QuickClip, VideoMetadataExtractor.ClassifyDuration(qMeta.DurationSeconds));
            Assert.Equal(VideoCategory.BRoll, VideoMetadataExtractor.ClassifyDuration(bMeta.DurationSeconds));
            Assert.Equal(VideoCategory.LongTake, VideoMetadataExtractor.ClassifyDuration(lMeta.DurationSeconds));
            Assert.Equal(VideoCategory.ReviewRequired, VideoMetadataExtractor.ClassifyDuration(null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static byte[] BuildMinimalPng(uint width, uint height)
    {
        using MemoryStream ms = new();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdrData = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdrData.AsSpan(4, 4), height);
        ihdrData[8] = 8; // bit depth
        ihdrData[9] = 2; // RGB
        WritePngChunk(ms, "IHDR"u8, ihdrData);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(chunkType);
        s.Write(data);

        // Minimal CRC32 over type + data
        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, chunkType);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        s.Write(crcBytes);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return crc;
    }

    private static byte[] BuildMinimalJpegWithGpsExif(ushort width, ushort height)
    {
        // Construct little-endian TIFF payload:
        // Offset 0..7: TIFF header ("II", 42, offset=8)
        // Offset 8: IFD0 (1 entry: Tag 0x8825 GPSInfoIFDPointer -> offset 26)
        // Offset 26: GPS IFD (2 entries: Tag 1 GPSLatitudeRef 'N', Tag 2 GPSLatitude RATIONAL @ offset 56)
        // Offset 56: 3 rationals (24 bytes) = 80 total bytes
        byte[] tiff = new byte[80];
        tiff[0] = (byte)'I';
        tiff[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);

        // IFD0 at 8: 1 entry (2 + 12 + 4 = 18 bytes -> ends at 26)
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10), 0x8825); // GPSInfoIFDPointer
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12), 4); // LONG
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(18), 26); // offset of GPS IFD
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22), 0); // next IFD = 0

        // GPS IFD at 26: 2 entries (2 + 24 + 4 = 30 bytes -> ends at 56)
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(26), 2);
        // Entry 1: GPSLatitudeRef (tag 1, ASCII=2, count=2, "N\0")
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(30), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(32), 2);
        tiff[36] = (byte)'N';
        tiff[37] = 0;

        // Entry 2: GPSLatitude (tag 2, RATIONAL=5, count=3, offset=56)
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(40), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(42), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(44), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(48), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(52), 0); // next IFD = 0

        // 3 rationals at 56..79: 37/1, 46/1, 0/1
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(56), 37);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(60), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(64), 46);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(68), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(72), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(76), 1);

        using MemoryStream ms = new();
        ms.Write([0xFF, 0xD8]); // SOI

        // APP1 EXIF segment
        int app1Len = 2 + 6 + tiff.Length;
        ms.Write([0xFF, 0xE1, (byte)(app1Len >> 8), (byte)(app1Len & 0xFF)]);
        ms.Write("Exif\0\0"u8);
        ms.Write(tiff);

        // SOF0 segment with dimensions
        ms.Write([0xFF, 0xC0, 0x00, 0x0B, 8]);
        ms.Write([(byte)(height >> 8), (byte)(height & 0xFF), (byte)(width >> 8), (byte)(width & 0xFF), 1, 1, 0x11, 0]);
        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    private static byte[] BuildMinimalMp4(uint timescale, uint durationUnits)
    {
        // ftyp box (20 bytes) + moov (mvhd version 0 = 108 bytes -> moov total = 116 bytes)
        using MemoryStream ms = new();

        WriteBoxHeader(ms, 20, "ftyp"u8);
        ms.Write("isom"u8);
        ms.Write([0, 0, 2, 0]);
        ms.Write("isom"u8);

        WriteBoxHeader(ms, 116, "moov"u8);
        WriteBoxHeader(ms, 108, "mvhd"u8);
        byte[] mvhdBody = new byte[100];
        // Version/flags = 0 (4 bytes), creation_time (4), mod_time (4), timescale (4 @ offset 12), duration (4 @ offset 16)
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(16), durationUnits);
        // rate = 0x00010000 (offset 20), volume = 0x0100 (offset 24), identity matrix (offset 36)
        BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.AsSpan(20), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(mvhdBody.AsSpan(24), 0x0100);
        ms.Write(mvhdBody);

        return ms.ToArray();
    }

    private static void WriteBoxHeader(Stream s, int totalSize, ReadOnlySpan<byte> fourCc)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, totalSize);
        s.Write(len);
        s.Write(fourCc);
    }
}
