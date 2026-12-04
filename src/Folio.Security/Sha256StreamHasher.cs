using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Folio.Security;

/// <summary>
/// Bounded chunked SHA-256 hashing helpers using pooled 64 KB buffers (never reads whole files into memory).
/// </summary>
public static class Sha256StreamHasher
{
    public const int ChunkBufferBytes = 64 * 1024;

    public static async Task<byte[]> ComputeHashBytesAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBufferBytes);
        try
        {
            long totalRead = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(0, ChunkBufferBytes), cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw new InvalidDataException("Stream exceeds maximum permitted byte length.");
                }

                hasher.AppendData(buffer, 0, bytesRead);
            }

            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<byte[]> ComputeHandleHashBytesAsync(
        SafeFileHandle handle,
        long expectedByteSize,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBufferBytes);
        try
        {
            long offset = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int bytesRead = await RandomAccess.ReadAsync(
                    handle,
                    buffer.AsMemory(0, ChunkBufferBytes),
                    offset,
                    cancellationToken).ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    break;
                }

                offset += bytesRead;
                if (offset > maxBytes || offset > expectedByteSize)
                {
                    throw new InvalidDataException("File grew or exceeded hash safety limit during streaming.");
                }

                hasher.AppendData(buffer, 0, bytesRead);
            }

            if (offset != expectedByteSize)
            {
                throw new InvalidDataException("File size changed while reading SHA-256 chunks.");
            }

            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
