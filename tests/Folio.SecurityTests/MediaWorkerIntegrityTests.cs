using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Security;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;
using Xunit;

namespace Folio.SecurityTests;

public sealed class MediaWorkerIntegrityTests : IDisposable
{
    private const uint SecurityMandatoryLowRid = 0x00001000u;
    private readonly string _tempDirectory;

    public MediaWorkerIntegrityTests()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("folio_worker_il_").FullName;
    }

    [Fact]
    public async Task MediaWorkerProcess_LowersIntegrityLevelToLowAndServesThumbnails()
    {
        string workerExePath = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        Assert.True(File.Exists(workerExePath), $"Expected MediaWorker binary at {workerExePath}");

        string bmpPath = Path.Join(_tempDirectory, "il_probe.bmp");
        await File.WriteAllBytesAsync(bmpPath, CreateSolidBmp(280, 180));

        string pipeId = string.Create(CultureInfo.InvariantCulture, $"sec_{Environment.ProcessId}_{Guid.NewGuid():N}");
        var startInfo = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeId}",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        };

        using Process? worker = Process.Start(startInfo);
        Assert.NotNull(worker);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var channel = new NamedPipeWorkerChannel(pipeId);

            // LowIntegrityGuard.Apply() executes at worker startup before listening on the named pipe,
            // so once RequestThumbnailAsync succeeds we have both confirmed WIC functionality under Low IL
            // and eliminated any startup race before querying the worker's token mandatory label.
            ThumbnailResponse response = await channel.RequestThumbnailAsync(
                new ThumbnailRequest(Guid.NewGuid(), bmpPath, 240, DetectedType.Bmp),
                cts.Token);

            Assert.True(response.Success, response.ErrorMessage);
            Assert.NotNull(response.JpegBytes);
            Assert.True(response.JpegBytes!.Length > 3);

            uint integrityRid = ReadProcessIntegrityRid((uint)worker!.Id);
            Assert.Equal(SecurityMandatoryLowRid, integrityRid);

            await channel.DisposeAsync();
            await worker.WaitForExitAsync(cts.Token);
            Assert.True(worker.HasExited);
            Assert.Equal(0, worker.ExitCode);
        }
        finally
        {
            if (!worker!.HasExited)
            {
                worker.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public async Task HandleBroker_WhenPathOutsideAuthorisedRoots_RejectsTransferRequest()
    {
        string authorisedDir = Path.Join(_tempDirectory, "Authorised");
        string outsideDir = Path.Join(_tempDirectory, "Outside");
        Directory.CreateDirectory(authorisedDir);
        Directory.CreateDirectory(outsideDir);

        string outsideBmpPath = Path.Join(outsideDir, "outside.bmp");
        await File.WriteAllBytesAsync(outsideBmpPath, CreateSolidBmp(64, 64));

        string brokerPipe = string.Create(CultureInfo.InvariantCulture, $"folio_test_broker_{Environment.ProcessId}_{Guid.NewGuid():N}");
        await using var broker = new HandleBrokerServer(
            expectedWorkerPidProvider: () => Environment.ProcessId,
            logger: null,
            pipeNameOverride: brokerPipe,
            initialAuthorisedRoots: [authorisedDir],
            requireMatchingWorkerPid: true);
        broker.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = new NamedPipeClientStream(".", brokerPipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000, cts.Token);

        var request = new HandleTransferRequest(Guid.NewGuid(), outsideBmpPath, HandleAccessLevel.ReadOnly);
        await IpcFraming.WriteMessageAsync(client, request, FolioIpcJsonContext.Default.HandleTransferRequest, cts.Token);

        HandleTransferResponse? response = await IpcFraming.ReadMessageAsync(client, FolioIpcJsonContext.Default.HandleTransferResponse, cts.Token);
        Assert.NotNull(response);
        Assert.Equal(request.RequestId, response!.RequestId);
        Assert.False(response.Success);
        Assert.Null(response.HandleValue);
        Assert.False(string.IsNullOrWhiteSpace(response.ErrorMessage));
        Assert.DoesNotContain(outsideDir, response.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MediaWorkerProcess_WithBrokerPipe_DecodesThumbnailUsingDuplicatedHandleWithoutDirectFileOpen()
    {
        string workerExePath = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        Assert.True(File.Exists(workerExePath));

        string authorisedDir = Path.Join(_tempDirectory, "AuthorisedMedia");
        Directory.CreateDirectory(authorisedDir);
        string brokeredBmpPath = Path.Join(authorisedDir, "broker_only.bmp");
        await File.WriteAllBytesAsync(brokeredBmpPath, CreateSolidBmp(240, 180));

        // 1. Confirm direct path open is actually disabled when --disable-path-fallback is passed without broker.
        string pipeDirect = string.Create(CultureInfo.InvariantCulture, $"sec_nobroker_{Environment.ProcessId}_{Guid.NewGuid():N}");
        using (Process? unbrokeredWorker = Process.Start(new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeDirect} --disable-path-fallback",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        }))
        {
            Assert.NotNull(unbrokeredWorker);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var channel = new NamedPipeWorkerChannel(pipeDirect);
                ThumbnailResponse unbrokeredResponse = await channel.RequestThumbnailAsync(
                    new ThumbnailRequest(Guid.NewGuid(), brokeredBmpPath, 240, DetectedType.Bmp),
                    cts.Token);

                Assert.False(unbrokeredResponse.Success, "Worker with --disable-path-fallback and no broker must fail.");
            }
            finally
            {
                if (!unbrokeredWorker!.HasExited)
                {
                    unbrokeredWorker.Kill(entireProcessTree: true);
                }
            }
        }

        // 2. Now launch Low-IL worker WITH HandleBrokerServer enabled + --disable-path-fallback.
        //    Decoding can succeed ONLY if Low-IL worker connects over FolioHandleBroker_* and decodes the DuplicateHandle FD.
        string brokerPipe = string.Create(CultureInfo.InvariantCulture, $"folio_test_broker_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Process? brokeredWorker = null;
        await using var broker = new HandleBrokerServer(
            expectedWorkerPidProvider: () => brokeredWorker is { HasExited: false } p ? p.Id : null,
            logger: null,
            pipeNameOverride: brokerPipe,
            initialAuthorisedRoots: [authorisedDir],
            requireMatchingWorkerPid: true);
        broker.Start();

        string pipeBrokered = string.Create(CultureInfo.InvariantCulture, $"sec_brokered_{Environment.ProcessId}_{Guid.NewGuid():N}");
        brokeredWorker = Process.Start(new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe-id {pipeBrokered} --broker-pipe {brokerPipe} --disable-path-fallback",
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
        });
        Assert.NotNull(brokeredWorker);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var channel = new NamedPipeWorkerChannel(pipeBrokered);

            ThumbnailResponse brokeredResponse = await channel.RequestThumbnailAsync(
                new ThumbnailRequest(Guid.NewGuid(), brokeredBmpPath, 240, DetectedType.Bmp),
                cts.Token);

            Assert.True(brokeredResponse.Success, brokeredResponse.ErrorMessage);
            Assert.NotNull(brokeredResponse.JpegBytes);
            Assert.True(brokeredResponse.JpegBytes!.Length > 3);
            Assert.Equal(1, broker.DuplicatedHandleCount);
            Assert.Equal(SecurityMandatoryLowRid, ReadProcessIntegrityRid((uint)brokeredWorker!.Id));

            await channel.DisposeAsync();
            await brokeredWorker.WaitForExitAsync(cts.Token);
            Assert.Equal(0, brokeredWorker.ExitCode);
        }
        finally
        {
            if (!brokeredWorker!.HasExited)
            {
                brokeredWorker.Kill(entireProcessTree: true);
            }

            brokeredWorker.Dispose();
        }
    }

    private static unsafe uint ReadProcessIntegrityRid(uint processId)
    {
        HANDLE processHandle = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            processId);
        Assert.False(processHandle.IsNull, "Failed to open MediaWorker process handle.");

        HANDLE tokenHandle = HANDLE.Null;
        try
        {
            bool opened = PInvoke.OpenProcessToken(
                processHandle,
                TOKEN_ACCESS_MASK.TOKEN_QUERY,
                &tokenHandle);
            Assert.True(opened, "Failed to open MediaWorker process token.");

            byte[] buffer = new byte[256];
            uint requiredLength = 0;
            fixed (byte* pBuf = buffer)
            {
                bool queried = PInvoke.GetTokenInformation(
                    tokenHandle,
                    TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                    pBuf,
                    (uint)buffer.Length,
                    &requiredLength);
                if (!queried && requiredLength > buffer.Length)
                {
                    buffer = new byte[requiredLength];
                    fixed (byte* pResized = buffer)
                    {
                        queried = PInvoke.GetTokenInformation(
                            tokenHandle,
                            TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                            pResized,
                            (uint)buffer.Length,
                            &requiredLength);
                        Assert.True(queried, "GetTokenInformation(TokenIntegrityLevel) failed.");
                        return ExtractRid((TOKEN_MANDATORY_LABEL*)pResized);
                    }
                }

                Assert.True(queried, "GetTokenInformation(TokenIntegrityLevel) failed.");
                return ExtractRid((TOKEN_MANDATORY_LABEL*)pBuf);
            }
        }
        finally
        {
            if (!tokenHandle.IsNull)
            {
                PInvoke.CloseHandle(tokenHandle);
            }

            if (!processHandle.IsNull)
            {
                PInvoke.CloseHandle(processHandle);
            }
        }
    }

    private static unsafe uint ExtractRid(TOKEN_MANDATORY_LABEL* label)
    {
        byte* countPtr = PInvoke.GetSidSubAuthorityCount(label->Label.Sid);
        Assert.True(countPtr != null && *countPtr > 0);
        uint* ridPtr = PInvoke.GetSidSubAuthority(label->Label.Sid, (uint)(*countPtr - 1));
        Assert.True(ridPtr != null);
        return *ridPtr;
    }

    private static byte[] CreateSolidBmp(int width, int height)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int fileSize = 54 + pixelBytes;
        byte[] bmp = new byte[fileSize];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + (y * rowStride);
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + (x * 3);
                bmp[px] = 180;
                bmp[px + 1] = 130;
                bmp[px + 2] = 60;
            }
        }

        return bmp;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
