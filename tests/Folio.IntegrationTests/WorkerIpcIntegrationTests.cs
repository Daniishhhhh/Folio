using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.MediaWorker;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class WorkerIpcIntegrationTests : IDisposable
{
    private readonly string _tempDirectory;

    public WorkerIpcIntegrationTests()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("folio_ipc_int_").FullName;
    }

    [Fact]
    public async Task NamedPipeIpc_ProcessesValidThumbnailAndSanitizesMissingFileError()
    {
        string pipeId = $"int_{Guid.NewGuid():N}";
        string bmpPath = Path.Join(_tempDirectory, "sample.bmp");
        await File.WriteAllBytesAsync(bmpPath, CreateSolidBmp(320, 160));

        var generator = new ThumbnailGenerator();
        var server = new NamedPipeWorkerServer(pipeId, generator, logger: null, exitAfterClientDisconnect: false);

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = server.RunAsync(serverCts.Token);

        await using var client = new NamedPipeWorkerChannel(pipeId);

        ThumbnailResponse validResponse = await client.RequestThumbnailAsync(
            new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
            serverCts.Token);

        Assert.True(validResponse.Success, validResponse.ErrorMessage);
        Assert.NotNull(validResponse.JpegBytes);
        Assert.True(validResponse.JpegBytes!.Length > 3 && validResponse.JpegBytes.Length <= 100 * 1024);
        Assert.Equal(0xFF, validResponse.JpegBytes[0]);
        Assert.Equal(0xD8, validResponse.JpegBytes[1]);
        Assert.Equal(0xFF, validResponse.JpegBytes[2]);

        string secretMissingPath = Path.Join(_tempDirectory, "SecretClientFolder", "private_photo.jpg");
        ThumbnailResponse missingResponse = await client.RequestThumbnailAsync(
            new ThumbnailRequest(Guid.NewGuid(), secretMissingPath, 240, DetectedType.Jpeg),
            serverCts.Token);

        Assert.False(missingResponse.Success);
        Assert.Null(missingResponse.JpegBytes);
        Assert.False(string.IsNullOrWhiteSpace(missingResponse.ErrorMessage));
        Assert.DoesNotContain("SecretClientFolder", missingResponse.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private_photo", missingResponse.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_tempDirectory, missingResponse.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        await client.DisposeAsync();
        await serverCts.CancelAsync();

        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Expected server shutdown.
        }
    }

    [Fact]
    public async Task WorkerSubprocessExecutable_ServesThumbnailAndExitsCleanlyOnDisconnect()
    {
        string workerExePath = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        Assert.True(File.Exists(workerExePath), $"Expected MediaWorker binary at {workerExePath}");

        string pipeId = string.Create(CultureInfo.InvariantCulture, $"proc_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string bmpPath = Path.Join(_tempDirectory, "subprocess_test.bmp");
        await File.WriteAllBytesAsync(bmpPath, CreateSolidBmp(300, 150));

        var startInfo = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeId}",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        };

        using Process? workerProc = Process.Start(startInfo);
        Assert.NotNull(workerProc);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var channel = new NamedPipeWorkerChannel(pipeId);

            ThumbnailResponse response = await channel.RequestThumbnailAsync(
                new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
                cts.Token);

            Assert.True(response.Success, response.ErrorMessage);
            Assert.NotNull(response.JpegBytes);
            Assert.True(response.JpegBytes!.Length > 3 && response.JpegBytes.Length <= 100 * 1024);
            Assert.Equal(0xFF, response.JpegBytes[0]);
            Assert.Equal(0xD8, response.JpegBytes[1]);
            Assert.Equal(0xFF, response.JpegBytes[2]);

            await channel.DisposeAsync();

            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await workerProc!.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, workerProc.ExitCode);
        }
        finally
        {
            if (!workerProc!.HasExited)
            {
                workerProc.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public async Task WorkerChannel_WhenWorkerProcessKilledMidSession_DegradesGracefullyWithoutThrowing()
    {
        string workerExePath = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        string pipeId = string.Create(CultureInfo.InvariantCulture, $"crash_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string bmpPath = Path.Join(_tempDirectory, "crash_test.bmp");
        await File.WriteAllBytesAsync(bmpPath, CreateSolidBmp(120, 120));

        var startInfo = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeId}",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        };

        using Process? workerProc = Process.Start(startInfo);
        Assert.NotNull(workerProc);

        await using var channel = new NamedPipeWorkerChannel(pipeId, logger: null, requestTimeout: TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        ThumbnailResponse first = await channel.RequestThumbnailAsync(
            new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
            cts.Token);
        Assert.True(first.Success);

        workerProc!.Kill(entireProcessTree: true);
        await workerProc.WaitForExitAsync(cts.Token);

        ThumbnailResponse afterCrash = await channel.RequestThumbnailAsync(
            new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
            cts.Token);

        Assert.False(afterCrash.Success);
        Assert.Null(afterCrash.JpegBytes);
        Assert.False(string.IsNullOrWhiteSpace(afterCrash.ErrorMessage));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static byte[] CreateSolidBmp(int width, int height)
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

        for (int i = 54; i < bmp.Length; i += 3)
        {
            bmp[i] = 40;
            if (i + 1 < bmp.Length)
            {
                bmp[i + 1] = 90;
            }

            if (i + 2 < bmp.Length)
            {
                bmp[i + 2] = 200;
            }
        }

        return bmp;
    }
}
