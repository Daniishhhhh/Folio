using System;

namespace Folio.Core;

/// <summary>
/// Deterministic layout helpers shared between domain metadata and polaroid card presentation.
/// </summary>
public static class PolaroidLayoutMath
{
    /// <summary>
    /// Computes a deterministic resting polaroid tilt angle strictly within [-2.5, +2.5] degrees
    /// from the file identifier without mutable random state.
    /// </summary>
    public static double ComputeDeterministicTilt(Guid scannedFileId)
    {
        int raw = BitConverter.ToInt32(scannedFileId.ToByteArray(), 0);
        int bucket = (int)(Math.Abs((long)raw) % 11L);
        return (bucket - 5) * 0.5;
    }
}
