using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Win32.SafeHandles;

namespace Folio.MediaWorker;

public interface IHandleBrokerClient : IAsyncDisposable
{
    bool IsConfigured { get; }

    Task<(SafeFileHandle? Handle, string? FailureReason)> RequestReadHandleAsync(
        string canonicalPath,
        CancellationToken cancellationToken);
}

/// <summary>
/// Client connecting from Low-IL <c>Folio.MediaWorker</c> to the Medium-IL host's
/// <c>FolioHandleBroker_{AppPid}</c> named pipe to obtain validated read-only duplicated handles (Task 5.4).
/// </summary>
public sealed class NamedPipeHandleBrokerClient : IHandleBrokerClient
{
    private const int ConnectTimeoutMs = 5000;

    private readonly string? _brokerPipeName;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private NamedPipeClientStream? _pipeClient;
    private bool _disposed;

    public NamedPipeHandleBrokerClient(string? brokerPipeName)
    {
        _brokerPipeName = string.IsNullOrWhiteSpace(brokerPipeName) ? null : brokerPipeName.Trim();
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_brokerPipeName);

    public async Task<(SafeFileHandle? Handle, string? FailureReason)> RequestReadHandleAsync(
        string canonicalPath,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsConfigured || string.IsNullOrWhiteSpace(canonicalPath))
        {
            return (null, "Broker pipe unconfigured");
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pipeClient is not { IsConnected: true })
            {
                if (_pipeClient is not null)
                {
                    await _pipeClient.DisposeAsync().ConfigureAwait(false);
                    _pipeClient = null;
                }

                var client = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: _brokerPipeName!,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await client.ConnectAsync(ConnectTimeoutMs, cancellationToken).ConfigureAwait(false);
                _pipeClient = client;
            }

            var request = new HandleTransferRequest(Guid.NewGuid(), canonicalPath, HandleAccessLevel.ReadOnly);
            await IpcFraming.WriteMessageAsync(
                _pipeClient,
                request,
                FolioIpcJsonContext.Default.HandleTransferRequest,
                cancellationToken).ConfigureAwait(false);

            HandleTransferResponse? response = await IpcFraming.ReadMessageAsync(
                _pipeClient,
                FolioIpcJsonContext.Default.HandleTransferResponse,
                cancellationToken).ConfigureAwait(false);

            if (response is null || !response.Success || response.HandleValue is not > 0)
            {
                return (null, response?.ErrorMessage ?? "Broker handle transfer denied");
            }

            var safeHandle = new SafeFileHandle(new nint(response.HandleValue.Value), ownsHandle: true);
            if (safeHandle.IsInvalid)
            {
                safeHandle.Dispose();
                return (null, "Broker returned invalid file handle");
            }

            return (safeHandle, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            if (_pipeClient is not null)
            {
                await _pipeClient.DisposeAsync().ConfigureAwait(false);
                _pipeClient = null;
            }

            return (null, ex.GetType().Name);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_pipeClient is not null)
        {
            await _pipeClient.DisposeAsync().ConfigureAwait(false);
            _pipeClient = null;
        }

        _ioGate.Dispose();
    }
}
