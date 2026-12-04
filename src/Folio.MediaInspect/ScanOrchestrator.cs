using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Scanning;

namespace Folio.MediaInspect;

/// <summary>
/// Represents a newly inspected media file and its structured inspection output.
/// </summary>
public sealed record InspectedMediaItem(
    ScannedFile File,
    MediaInspectionResult Inspection);

/// <summary>
/// Throttled live scan and inspection progress snapshot for UI consumption.
/// </summary>
public sealed record ScanOrchestrationProgress(
    ScanSessionStatus Status,
    int DiscoveredCount,
    int InspectedCount,
    int PhotoCount,
    int VideoCount,
    int OtherCount,
    int SkippedCount,
    int ErrorCount,
    string StageLabel,
    IReadOnlyList<InspectedMediaItem> BatchItems,
    DuplicateDetectionProgress? DuplicateProgress = null);

/// <summary>
/// Final aggregated summary produced once folder scanning, inspection workers, and duplicate detection finish.
/// </summary>
public sealed record ScanOrchestrationSummary(
    ScanSession Session,
    int InspectedCount,
    int PhotoCount,
    int VideoCount,
    int OtherCount,
    int ErrorCount,
    DuplicateSummary? DuplicateSummary = null);

public interface IScanOrchestrator
{
    Task<ScanOrchestrationSummary> ExecuteScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanOrchestrationProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Coordinates folder scanning with bounded parallel media inspection and throttled UI updates.
/// </summary>
public sealed class ScanOrchestrator : IScanOrchestrator
{
    public const int BoundedChannelCapacity = 100;
    public const int InspectionWorkerCount = 2;
    public const int ProgressThrottleMilliseconds = 250;

    private readonly IFolderScannerService _scannerService;
    private readonly IMediaClassificationOrchestrator _classificationOrchestrator;
    private readonly IDuplicateDetectionService? _duplicateDetectionService;
    private readonly IRedactedLogger _logger;

    public ScanOrchestrator(
        IFolderScannerService scannerService,
        IMediaClassificationOrchestrator classificationOrchestrator,
        IRedactedLogger logger,
        IDuplicateDetectionService? duplicateDetectionService = null)
    {
        ArgumentNullException.ThrowIfNull(scannerService);
        ArgumentNullException.ThrowIfNull(classificationOrchestrator);
        ArgumentNullException.ThrowIfNull(logger);

        _scannerService = scannerService;
        _classificationOrchestrator = classificationOrchestrator;
        _duplicateDetectionService = duplicateDetectionService;
        _logger = logger;
    }

    public async Task<ScanOrchestrationSummary> ExecuteScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanOrchestrationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rootFolder);
        ArgumentNullException.ThrowIfNull(options);

        Channel<ScannedFile> channel = Channel.CreateBounded<ScannedFile>(
            new BoundedChannelOptions(BoundedChannelCapacity)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        long discoveredCount = 0;
        int inspectedCount = 0;
        int photoCount = 0;
        int videoCount = 0;
        int otherCount = 0;
        long skippedCount = 0;
        int errorCount = 0;

        var batchGate = new Lock();
        var pendingUiBatch = new List<InspectedMediaItem>();
        var throttleWatch = Stopwatch.StartNew();

        void EmitProgress(ScanSessionStatus status, string stageLabel, bool force)
        {
            if (progress is null)
            {
                return;
            }

            InspectedMediaItem[]? flushed = null;
            lock (batchGate)
            {
                if (!force && throttleWatch.ElapsedMilliseconds < ProgressThrottleMilliseconds)
                {
                    return;
                }

                if (pendingUiBatch.Count > 0)
                {
                    flushed = [.. pendingUiBatch];
                    pendingUiBatch.Clear();
                }

                throttleWatch.Restart();
            }

            IReadOnlyList<InspectedMediaItem> batch = flushed ?? Array.Empty<InspectedMediaItem>();
            progress.Report(new ScanOrchestrationProgress(
                status,
                (int)Math.Min(int.MaxValue, Volatile.Read(ref discoveredCount)),
                Volatile.Read(ref inspectedCount),
                Volatile.Read(ref photoCount),
                Volatile.Read(ref videoCount),
                Volatile.Read(ref otherCount),
                (int)Math.Min(int.MaxValue, Volatile.Read(ref skippedCount)),
                Volatile.Read(ref errorCount),
                stageLabel,
                batch));
        }

        void EnqueueBatchItem(InspectedMediaItem item)
        {
            if (progress is null)
            {
                return;
            }

            InspectedMediaItem[]? flushed = null;
            lock (batchGate)
            {
                pendingUiBatch.Add(item);
                if (throttleWatch.ElapsedMilliseconds >= ProgressThrottleMilliseconds)
                {
                    flushed = [.. pendingUiBatch];
                    pendingUiBatch.Clear();
                    throttleWatch.Restart();
                }
            }

            if (flushed is not null)
            {
                progress.Report(new ScanOrchestrationProgress(
                    ScanSessionStatus.Running,
                    (int)Math.Min(int.MaxValue, Volatile.Read(ref discoveredCount)),
                    Volatile.Read(ref inspectedCount),
                    Volatile.Read(ref photoCount),
                    Volatile.Read(ref videoCount),
                    Volatile.Read(ref otherCount),
                    (int)Math.Min(int.MaxValue, Volatile.Read(ref skippedCount)),
                    Volatile.Read(ref errorCount),
                    "Scanning and inspecting media…",
                    flushed));
            }
        }

        IProgress<ScanProgress> scannerProgress = new DirectProgress<ScanProgress>(scanProgress =>
        {
            Volatile.Write(ref discoveredCount, scanProgress.DiscoveredCount);
            Volatile.Write(ref skippedCount, scanProgress.SkippedAccessCount + scanProgress.SkippedSymlinkCount);
            EmitProgress(ScanSessionStatus.Running, scanProgress.StageLabel, force: false);
        });

        Task<ScanSession> producerTask = Task.Run(async () =>
        {
            try
            {
                return await _scannerService.ScanAsync(
                    rootFolder,
                    options,
                    scannerProgress,
                    channel.Writer,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        var workerTasks = new Task[InspectionWorkerCount];
        for (int i = 0; i < workerTasks.Length; i++)
        {
            workerTasks[i] = Task.Run(async () =>
            {
                try
                {
                    await foreach (ScannedFile file in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                    {
                        await InspectSingleFileAsync(file).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Clean cancellation exit.
                }
            }, CancellationToken.None);
        }

        async Task InspectSingleFileAsync(ScannedFile file)
        {
            try
            {
                MediaInspectionResult inspection = await _classificationOrchestrator
                    .InspectAsync(file, cancellationToken)
                    .ConfigureAwait(false);

                ScannedFile updated = file with
                {
                    DetectedMediaKind = inspection.DetectedMediaKind,
                    SignatureFormat = inspection.MagicByteResult.DetectedType.ToString().ToUpperInvariant(),
                    ExtensionMismatch = !inspection.MagicByteResult.ExtensionMatchesMagic,
                    DurationSeconds = inspection.VideoMetadata?.DurationSeconds,
                    ScanStatus = inspection.MagicByteResult.DetectedType == DetectedType.Unreadable
                        ? FileScanStatus.Failed
                        : FileScanStatus.Inspected,
                };

                Interlocked.Increment(ref inspectedCount);
                switch (inspection.DetectedMediaKind)
                {
                    case MediaKind.Photo:
                        Interlocked.Increment(ref photoCount);
                        break;
                    case MediaKind.Video:
                        Interlocked.Increment(ref videoCount);
                        break;
                    default:
                        Interlocked.Increment(ref otherCount);
                        break;
                }

                if (inspection.MagicByteResult.DetectedType == DetectedType.Unreadable)
                {
                    Interlocked.Increment(ref errorCount);
                }

                EnqueueBatchItem(new InspectedMediaItem(updated, inspection));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Interlocked.Increment(ref inspectedCount);
                Interlocked.Increment(ref otherCount);
                Interlocked.Increment(ref errorCount);
                _logger.LogSafeWarning("Inspection worker encountered {0} for file {1}.", ex.GetType().Name, file.Id);
            }
        }

        ScanSession finalSession;
        try
        {
            finalSession = await producerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            finalSession = new ScanSession(
                Guid.NewGuid(),
                rootFolder.Id,
                ScanSessionStatus.Cancelled,
                Volatile.Read(ref discoveredCount),
                Volatile.Read(ref inspectedCount),
                Volatile.Read(ref skippedCount),
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
        }

        await Task.WhenAll(workerTasks).ConfigureAwait(false);

        Volatile.Write(ref discoveredCount, Math.Max(Volatile.Read(ref discoveredCount), finalSession.DiscoveredCount));
        Volatile.Write(ref skippedCount, finalSession.SkippedAccessCount + finalSession.SkippedSymlinkCount);

        // Drain all inspected items to UI before duplicate hashing begins.
        EmitProgress(
            finalSession.Status,
            finalSession.Status == ScanSessionStatus.Cancelled ? "Scan cancelled" : "Inspection complete",
            force: true);

        DuplicateSummary? duplicateSummary = null;
        if (finalSession.Status == ScanSessionStatus.Completed &&
            !cancellationToken.IsCancellationRequested &&
            _duplicateDetectionService is not null)
        {
            var dupThrottle = Stopwatch.StartNew();
            IProgress<DuplicateDetectionProgress> dupProgress = new DirectProgress<DuplicateDetectionProgress>(dp =>
            {
                if (progress is null)
                {
                    return;
                }

                bool shouldReport = dp.Stage != DuplicateDetectionStage.Hashing ||
                                    dupThrottle.ElapsedMilliseconds >= ProgressThrottleMilliseconds ||
                                    dp.FilesHashed >= dp.TotalToHash;
                if (!shouldReport)
                {
                    return;
                }

                dupThrottle.Restart();
                string label = dp.Stage switch
                {
                    DuplicateDetectionStage.SizeCandidatesIdentified => $"Checking {dp.TotalToHash:N0} duplicate candidates...",
                    DuplicateDetectionStage.Hashing => $"Detecting duplicates… {dp.FilesHashed}/{dp.TotalToHash}",
                    _ => $"Formed {dp.GroupsFound:N0} duplicate groups"
                };

                progress.Report(new ScanOrchestrationProgress(
                    ScanSessionStatus.Running,
                    (int)Math.Min(int.MaxValue, Volatile.Read(ref discoveredCount)),
                    Volatile.Read(ref inspectedCount),
                    Volatile.Read(ref photoCount),
                    Volatile.Read(ref videoCount),
                    Volatile.Read(ref otherCount),
                    (int)Math.Min(int.MaxValue, Volatile.Read(ref skippedCount)),
                    Volatile.Read(ref errorCount),
                    label,
                    Array.Empty<InspectedMediaItem>(),
                    dp));
            });

            try
            {
                duplicateSummary = await _duplicateDetectionService
                    .DetectDuplicatesAsync(finalSession.Id, dupProgress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                finalSession = finalSession with
                {
                    Status = ScanSessionStatus.Cancelled,
                    CompletedAtUtc = DateTimeOffset.UtcNow
                };
            }
        }

        string completionLabel = finalSession.Status == ScanSessionStatus.Cancelled
            ? "Scan cancelled"
            : "Scan complete";
        EmitProgress(finalSession.Status, completionLabel, force: true);

        return new ScanOrchestrationSummary(
            finalSession,
            Volatile.Read(ref inspectedCount),
            Volatile.Read(ref photoCount),
            Volatile.Read(ref videoCount),
            Volatile.Read(ref otherCount),
            Volatile.Read(ref errorCount),
            duplicateSummary);
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
