using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;

namespace Folio.MediaWorker;

/// <summary>
/// Named-pipe IPC server hosted inside <c>Folio.MediaWorker</c> dispatching thumbnail
/// and classification tensor requests over <see cref="PipeOptions.CurrentUserOnly"/>.
/// </summary>
public sealed class NamedPipeWorkerServer
{
    private readonly string _pipeName;
    private readonly IThumbnailGenerator _thumbnailGenerator;
    private readonly ITensorExtractor _tensorExtractor;
    private readonly IRedactedLogger? _logger;
    private readonly bool _exitAfterClientDisconnect;

    public NamedPipeWorkerServer(
        string pipeId,
        IThumbnailGenerator thumbnailGenerator,
        IRedactedLogger? logger = null,
        bool exitAfterClientDisconnect = false,
        ITensorExtractor? tensorExtractor = null)
    {
        if (string.IsNullOrWhiteSpace(pipeId))
        {
            throw new ArgumentException("Pipe identifier must not be empty.", nameof(pipeId));
        }

        ArgumentNullException.ThrowIfNull(thumbnailGenerator);

        _pipeName = $"{NamedPipeWorkerChannel.PipeNamePrefix}{pipeId.Trim()}";
        _thumbnailGenerator = thumbnailGenerator;
        _tensorExtractor = tensorExtractor ?? new TensorExtractor();
        _logger = logger;
        _exitAfterClientDisconnect = exitAfterClientDisconnect;
    }

    public string PipeName => _pipeName;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var serverPipe = new NamedPipeServerStream(
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                transmissionMode: PipeTransmissionMode.Byte,
                options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await serverPipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

            await ServeConnectedClientAsync(serverPipe, cancellationToken).ConfigureAwait(false);

            if (serverPipe.IsConnected)
            {
                serverPipe.Disconnect();
            }

            if (_exitAfterClientDisconnect)
            {
                break;
            }
        }
    }

    private async Task ServeConnectedClientAsync(NamedPipeServerStream serverPipe, CancellationToken cancellationToken)
    {
        try
        {
            while (serverPipe.IsConnected && !cancellationToken.IsCancellationRequested)
            {
                WorkerRequestEnvelope? envelope;
                try
                {
                    envelope = await IpcFraming.ReadMessageAsync(
                        serverPipe,
                        FolioIpcJsonContext.Default.WorkerRequestEnvelope,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
                {
                    _logger?.LogSafeWarning("MediaWorker IPC read terminated: {0}.", ex.GetType().Name);
                    break;
                }

                if (envelope is null)
                {
                    break;
                }

                WorkerResponseEnvelope response = await DispatchEnvelopeAsync(envelope, cancellationToken).ConfigureAwait(false);

                try
                {
                    await IpcFraming.WriteMessageAsync(
                        serverPipe,
                        response,
                        FolioIpcJsonContext.Default.WorkerResponseEnvelope,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (IOException ex)
                {
                    _logger?.LogSafeWarning("MediaWorker IPC write terminated: {0}.", ex.GetType().Name);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown signal.
        }
    }

    private async Task<WorkerResponseEnvelope> DispatchEnvelopeAsync(
        WorkerRequestEnvelope envelope,
        CancellationToken cancellationToken)
    {
        if (envelope.Tensor is ClassificationTensorRequest tensorRequest)
        {
            try
            {
                ClassificationTensorResponse response = await _tensorExtractor
                    .ExtractAsync(tensorRequest, cancellationToken)
                    .ConfigureAwait(false);
                return new WorkerResponseEnvelope(Tensor: response);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsHandledWorkerException(ex))
            {
                _logger?.LogSafeWarning("MediaWorker failed to extract tensor for request {0}: {1}.", tensorRequest.RequestId, ex.GetType().Name);
                return new WorkerResponseEnvelope(
                    Tensor: new ClassificationTensorResponse(tensorRequest.RequestId, false, null, ex.GetType().Name, 0));
            }
        }

        if (envelope.Thumbnail is ThumbnailRequest thumbnailRequest)
        {
            try
            {
                ThumbnailResponse response = await _thumbnailGenerator
                    .GenerateAsync(thumbnailRequest, cancellationToken)
                    .ConfigureAwait(false);
                return new WorkerResponseEnvelope(Thumbnail: response);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsHandledWorkerException(ex))
            {
                _logger?.LogSafeWarning("MediaWorker failed to process thumbnail request {0}: {1}.", thumbnailRequest.RequestId, ex.GetType().Name);
                return new WorkerResponseEnvelope(
                    Thumbnail: new ThumbnailResponse(thumbnailRequest.RequestId, false, null, "Generation failed", 0));
            }
        }

        return new WorkerResponseEnvelope(
            Thumbnail: new ThumbnailResponse(Guid.Empty, false, null, "Empty worker request", 0));
    }

    private static bool IsHandledWorkerException(Exception ex) =>
        ex is COMException
            or IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or InvalidOperationException
            or NotSupportedException
            or ArgumentException
            or TimeoutException;
}
