using System;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.Core;

public enum ModelAcquisitionState
{
    NotShown,
    AwaitingUserDecision,
    UserDeclinedThisSession,
    UserDeclinedPermanently,
    Downloading,
    VerifyingIntegrity,
    Ready,
    Failed
}

public sealed record ModelDownloadProgress(
    string FileName,
    long BytesReceived,
    long TotalBytes);

public sealed record ModelDownloadResult(
    bool Success,
    string? ErrorMessage = null);

public sealed record UserSettings(
    bool ModelAcquisitionDeclinedPermanently = false,
    string LastModelAcquisitionPromptVersion = "siglip-v1");

public interface IModelDownloadService
{
    Task<ModelDownloadResult> DownloadAsync(
        string destinationDirectory,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct);
}
