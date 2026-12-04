using System;
using System.Buffers.Binary;
using System.IO;

namespace Folio.Inference;

public sealed class CategoryPrototypes
{
    public CategoryPrototypes(string[] categoryNames, float[,] embeddings)
    {
        ArgumentNullException.ThrowIfNull(categoryNames);
        ArgumentNullException.ThrowIfNull(embeddings);

        if (embeddings.GetLength(0) != categoryNames.Length || embeddings.GetLength(0) == 0 || embeddings.GetLength(1) == 0)
        {
            throw new ArgumentException("Prototype embedding shape does not match categoryNames.");
        }

        CategoryNames = categoryNames;
        Embeddings = embeddings;
    }

    public string[] CategoryNames { get; }

    public float[,] Embeddings { get; }

    public int CategoryCount => CategoryNames.Length;

    public int VectorDimension => Embeddings.GetLength(1);
}

/// <summary>
/// Loads flat float32 category prototype embeddings and guarantees unit L2 normalization per row.
/// </summary>
public static class PrototypeLoader
{
    public const float NormTolerance = 1e-5f;

    public static CategoryPrototypes LoadPrototypes(string prototypesPath, int vectorDim, string[] categoryOrder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prototypesPath);
        ArgumentNullException.ThrowIfNull(categoryOrder);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(vectorDim, 0);

        if (categoryOrder.Length == 0)
        {
            throw new ArgumentException("Category order array must not be empty.", nameof(categoryOrder));
        }

        int categoryCount = categoryOrder.Length;
        long expectedBytes = (long)categoryCount * vectorDim * sizeof(float);

        byte[] rawBytes = File.ReadAllBytes(prototypesPath);
        if (rawBytes.LongLength != expectedBytes)
        {
            throw new InvalidDataException($"Prototype binary length mismatch: expected {expectedBytes} bytes, found {rawBytes.LongLength}.");
        }

        float[,] matrix = new float[categoryCount, vectorDim];
        for (int row = 0; row < categoryCount; row++)
        {
            double sumSquares = 0.0;
            for (int col = 0; col < vectorDim; col++)
            {
                int offset = (row * vectorDim + col) * sizeof(float);
                float val = BinaryPrimitives.ReadSingleLittleEndian(rawBytes.AsSpan(offset, sizeof(float)));
                if (!float.IsFinite(val))
                {
                    throw new InvalidDataException($"Non-finite float encountered in prototype row {row}.");
                }

                matrix[row, col] = val;
                sumSquares += (double)val * val;
            }

            double norm = Math.Sqrt(sumSquares);
            if (norm <= 1e-12)
            {
                throw new InvalidDataException($"Prototype row {row} has zero L2 norm.");
            }

            if (Math.Abs(norm - 1.0) > NormTolerance)
            {
                double invNorm = 1.0 / norm;
                for (int col = 0; col < vectorDim; col++)
                {
                    matrix[row, col] = (float)(matrix[row, col] * invNorm);
                }
            }
        }

        return new CategoryPrototypes([.. categoryOrder], matrix);
    }
}
