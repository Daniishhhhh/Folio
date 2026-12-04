using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaInspect;
using Folio.MediaWorker;
using Xunit;

namespace Folio.UnitTests;

public sealed class ThumbnailGeneratorTests : IDisposable
{
    private readonly string _tempDirectory;

    public ThumbnailGeneratorTests()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("folio_thumb_unit_").FullName;
    }

    [Fact]
    public async Task GenerateAsync_RedJpeg100x100_ReturnsCleanJpegUnder100KbWithMetadataStripped()
    {
        byte[] sourceBmp = CreateSolidRgbBmp(100, 100, red: 220, green: 20, blue: 20);
        string bmpPath = Path.Join(_tempDirectory, "seed.bmp");
        await File.WriteAllBytesAsync(bmpPath, sourceBmp);

        var generator = new ThumbnailGenerator();
        ThumbnailResponse seedResponse = await generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
            CancellationToken.None);

        Assert.True(seedResponse.Success, seedResponse.ErrorMessage);
        Assert.NotNull(seedResponse.JpegBytes);

        // Inject synthetic EXIF GPS APP1 header into the JPEG so we prove metadata stripping works.
        byte[] jpegWithGps = InjectSyntheticExifGpsApp1(seedResponse.JpegBytes!);
        string jpegPath = Path.Join(_tempDirectory, "red_with_gps.jpg");
        await File.WriteAllBytesAsync(jpegPath, jpegWithGps);

        var exifExtractor = new ImageMetadataExtractor();
        ImageMetadata? sourceMeta = await exifExtractor.TryExtractAsync(jpegPath, DetectedType.Jpeg, CancellationToken.None);
        Assert.NotNull(sourceMeta);
        Assert.True(sourceMeta!.HasGpsData);

        ThumbnailResponse jpegResponse = await generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), jpegPath, 240, DetectedType.Jpeg),
            CancellationToken.None);

        Assert.True(jpegResponse.Success, jpegResponse.ErrorMessage);
        Assert.NotNull(jpegResponse.JpegBytes);
        byte[] thumbBytes = jpegResponse.JpegBytes!;
        Assert.True(thumbBytes.Length > 3 && thumbBytes.Length <= ThumbnailGenerator.MaxOutputThumbnailBytes);
        Assert.Equal(0xFF, thumbBytes[0]);
        Assert.Equal(0xD8, thumbBytes[1]);
        Assert.Equal(0xFF, thumbBytes[2]);

        string outPath = Path.Join(_tempDirectory, "thumb_out.jpg");
        await File.WriteAllBytesAsync(outPath, thumbBytes);
        ImageMetadata? outputMeta = await exifExtractor.TryExtractAsync(outPath, DetectedType.Jpeg, CancellationToken.None);
        Assert.NotNull(outputMeta);
        Assert.Equal(100u, outputMeta!.PixelWidth);
        Assert.Equal(100u, outputMeta.PixelHeight);
        Assert.False(outputMeta.HasGpsData);
        Assert.Null(outputMeta.CameraModel);
        Assert.Null(outputMeta.CaptureDateTime);
    }

    [Fact]
    public async Task GenerateAsync_WideImage_ScalesProportionallyToFit240x240()
    {
        byte[] sourceBmp = CreateSolidRgbBmp(480, 240, red: 30, green: 120, blue: 210);
        string bmpPath = Path.Join(_tempDirectory, "wide.bmp");
        await File.WriteAllBytesAsync(bmpPath, sourceBmp);

        var generator = new ThumbnailGenerator();
        ThumbnailResponse response = await generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
            CancellationToken.None);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.NotNull(response.JpegBytes);

        string outPath = Path.Join(_tempDirectory, "wide_thumb.jpg");
        await File.WriteAllBytesAsync(outPath, response.JpegBytes!);

        var exifExtractor = new ImageMetadataExtractor();
        ImageMetadata? thumbMeta = await exifExtractor.TryExtractAsync(outPath, DetectedType.Jpeg, CancellationToken.None);
        Assert.NotNull(thumbMeta);
        Assert.Equal(240u, thumbMeta!.PixelWidth);
        Assert.Equal(120u, thumbMeta.PixelHeight);
    }

    [Fact]
    public async Task GenerateAsync_UnsupportedTypePdf_ReturnsFalseWithoutDecoding()
    {
        string pdfPath = Path.Join(_tempDirectory, "doc.pdf");
        await File.WriteAllBytesAsync(pdfPath, Encoding.ASCII.GetBytes("%PDF-1.4\n"));

        var generator = new ThumbnailGenerator();
        ThumbnailResponse response = await generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), pdfPath, 240, DetectedType.Pdf),
            CancellationToken.None);

        Assert.False(response.Success);
        Assert.Null(response.JpegBytes);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
    }

    [Fact]
    public async Task GenerateAsync_FileExceeding20Mb_ReturnsFalseWithSanitizedError()
    {
        string bigPath = Path.Join(_tempDirectory, "SecretLargeImage.jpg");
        using (var fs = new FileStream(bigPath, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(ThumbnailGenerator.MaxInputFileBytes + 4096);
        }

        var generator = new ThumbnailGenerator();
        ThumbnailResponse response = await generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), bigPath, 240, DetectedType.Jpeg),
            CancellationToken.None);

        Assert.False(response.Success);
        Assert.Null(response.JpegBytes);
        Assert.NotNull(response.ErrorMessage);
        Assert.DoesNotContain("SecretLargeImage", response.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_tempDirectory, response.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenerateAsync_DoesNotRetainBuffersOrBitmapsAfterResponseIsReleased()
    {
        string bmpPath = Path.Join(_tempDirectory, "gc_test.bmp");
        File.WriteAllBytes(bmpPath, CreateSolidRgbBmp(160, 160, 10, 180, 90));

        var generator = new ThumbnailGenerator();
        WeakReference<byte[]> weakThumb = GenerateWeakReferencedThumbnail(generator, bmpPath);

        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        GC.KeepAlive(generator);
        Assert.False(weakThumb.TryGetTarget(out _));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<byte[]> GenerateWeakReferencedThumbnail(
        ThumbnailGenerator generator,
        string path)
    {
        ThumbnailResponse response = generator.GenerateAsync(
            new ThumbnailRequest(Guid.NewGuid(), path, 240, DetectedType.Bmp),
            CancellationToken.None).GetAwaiter().GetResult();

        Assert.True(response.Success);
        Assert.NotNull(response.JpegBytes);
        return new WeakReference<byte[]>(response.JpegBytes!);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static byte[] CreateSolidRgbBmp(int width, int height, byte red, byte green, byte blue)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int totalSize = 54 + pixelBytes;
        byte[] bmp = new byte[totalSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), totalSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + x * 3;
                bmp[px] = blue;
                bmp[px + 1] = green;
                bmp[px + 2] = red;
            }
        }

        return bmp;
    }

    private static byte[] InjectSyntheticExifGpsApp1(byte[] validJpeg)
    {
        // Classic TIFF LE IFD0 containing GPSInfoIFDPointer (0x8825) + 1 GPS latitude tag.
        using var tiff = new MemoryStream();
        void WriteU16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            tiff.Write(b);
        }

        void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            tiff.Write(b);
        }

        tiff.Write(Encoding.ASCII.GetBytes("II"));
        WriteU16(42);
        WriteU32(8);

        // IFD0 at offset 8 (1 entry -> size = 2 + 12 + 4 = 18 -> next IFD at 26)
        WriteU16(1);
        WriteU16(0x8825); // GPSInfo IFD pointer
        WriteU16(4);      // LONG
        WriteU32(1);
        WriteU32(26);
        WriteU32(0);

        // GPS IFD at offset 26
        WriteU16(1);
        WriteU16(0x0001); // GPSLatitudeRef = "N"
        WriteU16(2);      // ASCII
        WriteU32(2);
        WriteU32(0x0000004E); // "N\0"
        WriteU32(0);

        byte[] tiffPayload = tiff.ToArray();
        byte[] exifHeader = Encoding.ASCII.GetBytes("Exif\0\0");
        ushort segmentLength = checked((ushort)(2 + exifHeader.Length + tiffPayload.Length));

        using var output = new MemoryStream();
        output.Write(validJpeg, 0, 2); // FF D8
        output.WriteByte(0xFF);
        output.WriteByte(0xE1);
        output.WriteByte((byte)(segmentLength >> 8));
        output.WriteByte((byte)(segmentLength & 0xFF));
        output.Write(exifHeader);
        output.Write(tiffPayload);
        output.Write(validJpeg, 2, validJpeg.Length - 2);
        return output.ToArray();
    }
}
