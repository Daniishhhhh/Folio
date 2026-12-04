using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

/// <summary>
/// Named-pipe IPC client channel communicating with the current user's <c>Folio.MediaWorker</c> instance.
/// </summary>
public sealed class NamedPipeWorkerChannel : IWorkerChannel
{
    public const string PipeNamePrefix = "FolioMediaWorker_";
    public const string HandleBrokerPipeNamePrefix = "FolioHandleBroker_";

    private readonly string _pipeName;
    private readonly TimeSpan _requestTimeout;
    private readonly IRedactedLogger? _logger;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    private NamedPipeClientStream? _pipeClient;
    private bool _disposed;

    public NamedPipeWorkerChannel(
        string pipeId,
        IRedactedLogger? logger = null,
        TimeSpan? requestTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(pipeId))
        {
            throw new ArgumentException("Pipe identifier must not be empty.", nameof(pipeId));
        }

        _pipeName = $"{PipeNamePrefix}{pipeId.Trim()}";
        _logger = logger;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10);
    }

    public string PipeName => _pipeName;

    public bool IsConnected => !_disposed && _pipeClient is { IsConnected: true };

    public async Task<ThumbnailResponse> RequestThumbnailAsync(
        ThumbnailRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        WorkerResponseEnvelope envelope = await SendEnvelopeAsync(
            request.RequestId,
            new WorkerRequestEnvelope(Thumbnail: request),
            cancellationToken).ConfigureAwait(false);

        return envelope.Thumbnail ?? new ThumbnailResponse(
            request.RequestId,
            Success: false,
            JpegBytes: null,
            ErrorMessage: "Worker communication error",
            GenerationDurationMs: 0);
    }

    public async Task<ClassificationTensorResponse> RequestTensorAsync(
        ClassificationTensorRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        WorkerResponseEnvelope envelope = await SendEnvelopeAsync(
            request.RequestId,
            new WorkerRequestEnvelope(Tensor: request),
            cancellationToken).ConfigureAwait(false);

        return envelope.Tensor ?? new ClassificationTensorResponse(
            request.RequestId,
            Success: false,
            Float32Pixels: null,
            ErrorMessage: "Worker communication error",
            ExtractionDurationMs: 0);
    }

    private async Task<WorkerResponseEnvelope> SendEnvelopeAsync(
        Guid requestId,
        WorkerRequestEnvelope requestEnvelope,
        CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_requestTimeout);
            CancellationToken effectiveToken = timeoutCts.Token;

            NamedPipeClientStream pipe = await EnsureConnectedAsync(effectiveToken).ConfigureAwait(false);

            try
            {
                await IpcFraming.WriteMessageAsync(
                    pipe,
                    requestEnvelope,
                    FolioIpcJsonContext.Default.WorkerRequestEnvelope,
                    effectiveToken).ConfigureAwait(false);

                WorkerResponseEnvelope? response = await IpcFraming.ReadMessageAsync(
                    pipe,
                    FolioIpcJsonContext.Default.WorkerResponseEnvelope,
                    effectiveToken).ConfigureAwait(false);

                if (response is null)
                {
                    ResetConnection();
                    _logger?.LogSafeWarning("MediaWorker pipe closed cleanly while awaiting response for request {0}.", requestId);
                    return BuildFallbackEnvelope(requestId, requestEnvelope, "Worker connection closed", 0);
                }

                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ResetConnection();
                throw;
            }
            catch (OperationCanceledException)
            {
                ResetConnection();
                _logger?.LogSafeWarning("MediaWorker request {0} timed out after {1}ms.", requestId, (long)_requestTimeout.TotalMilliseconds);
                return BuildFallbackEnvelope(requestId, requestEnvelope, "Worker request timed out", (long)_requestTimeout.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or UnauthorizedAccessException)
            {
                ResetConnection();
                _logger?.LogSafeWarning("MediaWorker pipe communication failed for request {0}: {1}.", requestId, ex.GetType().Name);
                return BuildFallbackEnvelope(requestId, requestEnvelope, ex.GetType().Name, 0);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static WorkerResponseEnvelope BuildFallbackEnvelope(
        Guid requestId,
        WorkerRequestEnvelope requestEnvelope,
        string errorMessage,
        long durationMs)
    {
        return requestEnvelope.Tensor is not null
            ? new WorkerResponseEnvelope(
                Tensor: new ClassificationTensorResponse(requestId, false, null, errorMessage, durationMs))
            : new WorkerResponseEnvelope(
                Thumbnail: new ThumbnailResponse(requestId, false, null, errorMessage, durationMs));
    }

    private async Task<NamedPipeClientStream> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_pipeClient is { IsConnected: true } existing)
        {
            return existing;
        }

        ResetConnection();

        var client = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _pipeClient = client;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void ResetConnection()
    {
        if (_pipeClient is not null)
        {
            _pipeClient.Dispose();
            _pipeClient = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipeClient is not null)
            {
                await _pipeClient.DisposeAsync().ConfigureAwait(false);
                _pipeClient = null;
            }
        }
        finally
        {
            _ioGate.Release();
            _ioGate.Dispose();
        }
    }
}
