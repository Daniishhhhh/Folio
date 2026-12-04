using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

/// <summary>
/// IPC request sent from <c>Folio.App</c> to <c>Folio.MediaWorker</c> to decode and resize a thumbnail.
/// </summary>
public sealed record ThumbnailRequest(
    Guid RequestId,
    string CanonicalPath,
    int RequestedSizePixels,
    DetectedType DetectedType);

/// <summary>
/// IPC response returned from <c>Folio.MediaWorker</c> to <c>Folio.App</c>.
/// Error messages must never contain raw filesystem paths.
/// </summary>
public sealed record ThumbnailResponse(
    Guid RequestId,
    bool Success,
    byte[]? JpegBytes,
    string? ErrorMessage,
    long GenerationDurationMs);

/// <summary>
/// IPC request sent from <c>Folio.App</c> to <c>Folio.MediaWorker</c> to decode and normalise a 224x224 RGB classification tensor.
/// </summary>
public sealed record ClassificationTensorRequest(
    Guid RequestId,
    string CanonicalPath,
    DetectedType DetectedType);

/// <summary>
/// IPC response carrying preprocessed 224x224x3 normalized float32 RGB tensor data in [-1.0, 1.0].
/// Error messages must never contain raw filesystem paths.
/// </summary>
public sealed record ClassificationTensorResponse(
    Guid RequestId,
    bool Success,
    float[]? Float32Pixels,
    string? ErrorMessage,
    long ExtractionDurationMs);

/// <summary>
/// Requested access level when Low-IL worker asks Medium-IL host to open and duplicate a file handle (Task 5.4).
/// </summary>
public enum HandleAccessLevel
{
    ReadOnly = 0
}

/// <summary>
/// Reverse-direction IPC request sent from <c>Folio.MediaWorker</c> to <c>Folio.App</c>
/// over <c>FolioHandleBroker_{AppPid}</c> requesting a duplicated read-only handle.
/// </summary>
public sealed record HandleTransferRequest(
    Guid RequestId,
    string CanonicalPath,
    HandleAccessLevel RequestedAccess = HandleAccessLevel.ReadOnly);

/// <summary>
/// Reverse-direction IPC response carrying a duplicated Win32 handle target value valid inside
/// <c>Folio.MediaWorker</c>. Error messages must never contain raw filesystem paths.
/// </summary>
public sealed record HandleTransferResponse(
    Guid RequestId,
    bool Success,
    long? HandleValue = null,
    string? ErrorMessage = null);

/// <summary>
/// Typed request envelope dispatched across the shared worker named pipe.
/// </summary>
public sealed record WorkerRequestEnvelope(
    ThumbnailRequest? Thumbnail = null,
    ClassificationTensorRequest? Tensor = null);

/// <summary>
/// Typed response envelope returned across the shared worker named pipe.
/// </summary>
public sealed record WorkerResponseEnvelope(
    ThumbnailResponse? Thumbnail = null,
    ClassificationTensorResponse? Tensor = null);

/// <summary>
/// Source-generated System.Text.Json metadata context for worker IPC contracts.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ThumbnailRequest))]
[JsonSerializable(typeof(ThumbnailResponse))]
[JsonSerializable(typeof(ClassificationTensorRequest))]
[JsonSerializable(typeof(ClassificationTensorResponse))]
[JsonSerializable(typeof(HandleAccessLevel))]
[JsonSerializable(typeof(HandleTransferRequest))]
[JsonSerializable(typeof(HandleTransferResponse))]
[JsonSerializable(typeof(WorkerRequestEnvelope))]
[JsonSerializable(typeof(WorkerResponseEnvelope))]
public sealed partial class FolioIpcJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Abstraction over an isolated worker communication channel.
/// </summary>
public interface IWorkerChannel : IAsyncDisposable
{
    /// <summary>
    /// Gets a value indicating whether the channel currently has an active pipe connection.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Sends a thumbnail generation request to the worker and awaits its response.
    /// </summary>
    Task<ThumbnailResponse> RequestThumbnailAsync(ThumbnailRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Requests a normalized 224x224x3 float32 RGB tensor for AI classification.
    /// </summary>
    Task<ClassificationTensorResponse> RequestTensorAsync(ClassificationTensorRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Length-prefixed UTF-8 JSON framing helpers for named-pipe IPC messages.
/// </summary>
public static class IpcFraming
{
    /// <summary>
    /// Maximum allowed IPC message size (8 MB) accommodating 150,528 JSON-serialized tensor floats.
    /// </summary>
    public const int MaxMessageBytes = 8 * 1024 * 1024;

    public static async Task WriteMessageAsync<T>(
        Stream stream,
        T message,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, jsonTypeInfo);
        if (payload.Length == 0 || payload.Length > MaxMessageBytes)
        {
            throw new InvalidDataException($"IPC payload length {payload.Length} exceeds valid bounds.");
        }

        byte[] framedBuffer = ArrayPool<byte>.Shared.Rent(4 + payload.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(framedBuffer.AsSpan(0, 4), payload.Length);
            payload.AsSpan().CopyTo(framedBuffer.AsSpan(4));
            await stream.WriteAsync(framedBuffer.AsMemory(0, 4 + payload.Length), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(framedBuffer);
        }
    }

    public static async Task<T?> ReadMessageAsync<T>(
        Stream stream,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        byte[] lengthBuffer = new byte[4];
        int headerBytesRead = await stream.ReadAtLeastAsync(
            lengthBuffer,
            minimumBytes: 4,
            throwOnEndOfStream: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (headerBytesRead == 0)
        {
            return default;
        }

        if (headerBytesRead < 4)
        {
            throw new EndOfStreamException("Incomplete IPC frame length header.");
        }

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (payloadLength <= 0 || payloadLength > MaxMessageBytes)
        {
            throw new InvalidDataException($"Invalid IPC frame length {payloadLength}.");
        }

        byte[] payloadBuffer = ArrayPool<byte>.Shared.Rent(payloadLength);
        try
        {
            await stream.ReadExactlyAsync(payloadBuffer.AsMemory(0, payloadLength), cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(payloadBuffer.AsSpan(0, payloadLength), jsonTypeInfo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payloadBuffer);
        }
    }
}
