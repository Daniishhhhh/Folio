using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;

namespace Folio.Scanning;

public interface IFolderScannerService
{
    Task<ScanSession> ScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken);

    Task<ScanSession> ScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanProgress>? progress,
        ChannelWriter<ScannedFile>? discoveredFileSink,
        CancellationToken cancellationToken);
}

/// <summary>
/// Security-hardened recursive folder scanner (Rules.md SEC-01, CODE-01, CODE-04, PRIV-01, UI-04).
/// Performs metadata/handle indexing only — zero file content reads in Sprint 1.
/// </summary>
public sealed class FolderScannerService : IFolderScannerService
{
    private readonly IScanSessionRepository _sessionRepository;
    private readonly IScannedFileRepository _fileRepository;
    private readonly IRedactedLogger _logger;

    public FolderScannerService(
        IScanSessionRepository sessionRepository,
        IScannedFileRepository fileRepository,
        IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(sessionRepository);
        ArgumentNullException.ThrowIfNull(fileRepository);
        ArgumentNullException.ThrowIfNull(logger);

        _sessionRepository = sessionRepository;
        _fileRepository = fileRepository;
        _logger = logger;
    }

    public Task<ScanSession> ScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
        => ScanAsync(rootFolder, options, progress, discoveredFileSink: null, cancellationToken);

    public async Task<ScanSession> ScanAsync(
        RootFolder rootFolder,
        ScanOptions options,
        IProgress<ScanProgress>? progress,
        ChannelWriter<ScannedFile>? discoveredFileSink,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rootFolder);
        ArgumentNullException.ThrowIfNull(options);

        PathGuard rootInspector = new([], options.FollowReparsePoints);
        if (!rootInspector.TryInspectRootCandidate(rootFolder.CanonicalPath, options.FollowReparsePoints, out PathGuardResult rootCheck) ||
            rootCheck.CanonicalPath is null)
        {
            throw new InvalidOperationException($"Authorised root folder validation failed with error {rootCheck.Error}.");
        }

        string canonicalRoot = rootCheck.CanonicalPath;
        PathGuard pathGuard = new([canonicalRoot], options.FollowReparsePoints);

        Guid sessionId = Guid.NewGuid();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        ScanSession session = new(
            sessionId,
            rootFolder.Id,
            ScanSessionStatus.Running,
            DiscoveredCount: 0,
            ProcessedCount: 0,
            SkippedAccessCount: 0,
            SkippedSymlinkCount: 0,
            startedAt,
            CompletedAtUtc: null);

        await _sessionRepository.CreateAsync(session, cancellationToken).ConfigureAwait(false);
        _logger.LogSafeInfo("Started scan session {SessionId} for root {RootFolderId}.", sessionId, rootFolder.Id);

        Stopwatch stopwatch = Stopwatch.StartNew();
        long lastProgressTicks = 0;
        long lastProgressItems = 0;

        long discoveredCount = 0;
        long processedCount = 0;
        long skippedAccessCount = 0;
        long skippedSymlinkCount = 0;

        HashSet<(uint VolumeSerial, ulong FileIndex)> visitedDirectories = [];
        Queue<string> directoryQueue = new();
        directoryQueue.Enqueue(canonicalRoot);

        int batchSize = Math.Max(1, options.PersistBatchSize);
        List<ScannedFile> pendingBatch = new(batchSize);

        try
        {
            while (directoryQueue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string currentDir = directoryQueue.Dequeue();

                if (!pathGuard.TryResolveSafe(currentDir, options.FollowReparsePoints, out PathGuardResult dirResult) ||
                    dirResult.Identity is null ||
                    dirResult.CanonicalPath is null)
                {
                    if (dirResult.Error == PathGuardError.ReparsePointBlocked)
                    {
                        skippedSymlinkCount++;
                        _logger.LogSafeWarning("Skipped reparse-point directory in session {SessionId}.", sessionId);
                    }
                    else if (dirResult.Error == PathGuardError.AccessDenied)
                    {
                        skippedAccessCount++;
                        _logger.LogSafeWarning("Skipped access-denied directory in session {SessionId}.", sessionId);
                    }

                    MaybeReportProgress(
                        progress,
                        sessionId,
                        rootFolder.Id,
                        ScanSessionStatus.Running,
                        discoveredCount,
                        processedCount,
                        skippedAccessCount,
                        skippedSymlinkCount,
                        stopwatch,
                        options,
                        ref lastProgressTicks,
                        ref lastProgressItems,
                        force: false);
                    continue;
                }

                if (!dirResult.Identity.IsDirectory)
                {
                    continue;
                }

                if (!visitedDirectories.Add((dirResult.Identity.VolumeSerialNumber, dirResult.Identity.FileIndex)))
                {
                    // Cycle guard if FollowReparsePoints is enabled or hardlinked directory encountered
                    continue;
                }

                IEnumerable<FileSystemInfo> entries;
                try
                {
                    DirectoryInfo dirInfo = new(dirResult.CanonicalPath);
                    entries = dirInfo.EnumerateFileSystemInfos("*", new EnumerationOptions
                    {
                        AttributesToSkip = 0,
                        IgnoreInaccessible = false,
                        RecurseSubdirectories = false,
                        ReturnSpecialDirectories = false
                    });
                }
                catch (UnauthorizedAccessException)
                {
                    skippedAccessCount++;
                    _logger.LogSafeWarning("Access denied enumerating directory in session {SessionId}.", sessionId);
                    continue;
                }
                catch (IOException ex)
                {
                    skippedAccessCount++;
                    _logger.LogSafeError(ex, "I/O error enumerating directory in session {SessionId}.", sessionId);
                    continue;
                }

                using IEnumerator<FileSystemInfo> enumerator = entries.GetEnumerator();
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    FileSystemInfo entry;
                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            break;
                        }

                        entry = enumerator.Current;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        skippedAccessCount++;
                        _logger.LogSafeWarning("Access denied reading entry in session {SessionId}.", sessionId);
                        continue;
                    }
                    catch (IOException ex)
                    {
                        skippedAccessCount++;
                        _logger.LogSafeError(ex, "I/O error reading entry in session {SessionId}.", sessionId);
                        continue;
                    }

                    bool isDirEntry = (entry.Attributes & FileAttributes.Directory) != 0;
                    bool isReparseEntry = (entry.Attributes & FileAttributes.ReparsePoint) != 0;

                    if (isReparseEntry && !options.FollowReparsePoints)
                    {
                        skippedSymlinkCount++;
                        _logger.LogSafeWarning("Skipped reparse point entry in session {SessionId}.", sessionId);
                        continue;
                    }

                    if (isDirEntry)
                    {
                        if (options.ExcludedDirectoryNames.Contains(entry.Name))
                        {
                            continue;
                        }

                        directoryQueue.Enqueue(entry.FullName);
                        continue;
                    }

                    discoveredCount++;

                    if (!pathGuard.TryResolveSafe(entry.FullName, options.FollowReparsePoints, out PathGuardResult fileResult) ||
                        fileResult.Identity is null ||
                        fileResult.CanonicalPath is null)
                    {
                        if (fileResult.Error == PathGuardError.ReparsePointBlocked)
                        {
                            skippedSymlinkCount++;
                        }
                        else if (fileResult.Error == PathGuardError.AccessDenied)
                        {
                            skippedAccessCount++;
                        }

                        continue;
                    }

                    if (fileResult.Identity.IsDirectory)
                    {
                        continue;
                    }

                    string relativePath = ComputeRelativePath(canonicalRoot, fileResult.CanonicalPath);
                    string fileName = Path.GetFileName(fileResult.CanonicalPath);
                    string extension = Path.GetExtension(fileName).ToLowerInvariant();

                    ScannedFile scannedFile = new(
                        Guid.NewGuid(),
                        sessionId,
                        rootFolder.Id,
                        fileResult.CanonicalPath,
                        relativePath,
                        fileName,
                        extension,
                        MediaKind.Miscellaneous,
                        SignatureFormat: "UNINSPECTED",
                        ExtensionMismatch: false,
                        fileResult.Identity.ByteSize,
                        fileResult.Identity.CreatedUtc,
                        fileResult.Identity.ModifiedUtc,
                        fileResult.Identity.VolumeSerialNumber,
                        fileResult.Identity.FileIndex,
                        Sha256Hex: null,
                        DuplicateGroupId: null,
                        DurationSeconds: null,
                        ThumbnailKey: null,
                        ExifSummaryJson: null,
                        FileScanStatus.Discovered,
                        ErrorCode: null,
                        DateTimeOffset.UtcNow);

                    pendingBatch.Add(scannedFile);
                    processedCount++;

                    if (pendingBatch.Count >= batchSize)
                    {
                        IReadOnlyList<ScannedFile> persistedBatch =
                            await _fileRepository.UpsertBatchAsync(pendingBatch, cancellationToken).ConfigureAwait(false);
                        pendingBatch.Clear();
                        if (discoveredFileSink is not null)
                        {
                            foreach (ScannedFile persistedFile in persistedBatch)
                            {
                                await discoveredFileSink.WriteAsync(persistedFile, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }

                    MaybeReportProgress(
                        progress,
                        sessionId,
                        rootFolder.Id,
                        ScanSessionStatus.Running,
                        discoveredCount,
                        processedCount,
                        skippedAccessCount,
                        skippedSymlinkCount,
                        stopwatch,
                        options,
                        ref lastProgressTicks,
                        ref lastProgressItems,
                        force: false);
                }
            }

            if (pendingBatch.Count > 0)
            {
                IReadOnlyList<ScannedFile> persistedBatch =
                    await _fileRepository.UpsertBatchAsync(pendingBatch, cancellationToken).ConfigureAwait(false);
                pendingBatch.Clear();
                if (discoveredFileSink is not null)
                {
                    foreach (ScannedFile persistedFile in persistedBatch)
                    {
                        await discoveredFileSink.WriteAsync(persistedFile, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            ScanSession completed = session with
            {
                Status = ScanSessionStatus.Completed,
                DiscoveredCount = discoveredCount,
                ProcessedCount = processedCount,
                SkippedAccessCount = skippedAccessCount,
                SkippedSymlinkCount = skippedSymlinkCount,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };

            await _sessionRepository.UpdateAsync(completed, CancellationToken.None).ConfigureAwait(false);
            MaybeReportProgress(
                progress,
                sessionId,
                rootFolder.Id,
                ScanSessionStatus.Completed,
                discoveredCount,
                processedCount,
                skippedAccessCount,
                skippedSymlinkCount,
                stopwatch,
                options,
                ref lastProgressTicks,
                ref lastProgressItems,
                force: true);

            _logger.LogSafeInfo(
                "Completed scan session {SessionId}: processed={Processed}, skippedAccess={SkippedAccess}, skippedSymlink={SkippedSymlink}.",
                sessionId,
                processedCount,
                skippedAccessCount,
                skippedSymlinkCount);

            return completed;
        }
        catch (OperationCanceledException)
        {
            if (pendingBatch.Count > 0)
            {
                await _fileRepository.UpsertBatchAsync(pendingBatch, CancellationToken.None).ConfigureAwait(false);
                pendingBatch.Clear();
            }

            ScanSession cancelled = session with
            {
                Status = ScanSessionStatus.Cancelled,
                DiscoveredCount = discoveredCount,
                ProcessedCount = processedCount,
                SkippedAccessCount = skippedAccessCount,
                SkippedSymlinkCount = skippedSymlinkCount,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };

            await _sessionRepository.UpdateAsync(cancelled, CancellationToken.None).ConfigureAwait(false);
            MaybeReportProgress(
                progress,
                sessionId,
                rootFolder.Id,
                ScanSessionStatus.Cancelled,
                discoveredCount,
                processedCount,
                skippedAccessCount,
                skippedSymlinkCount,
                stopwatch,
                options,
                ref lastProgressTicks,
                ref lastProgressItems,
                force: true);

            _logger.LogSafeWarning(
                "Cancelled scan session {SessionId} after {Processed} items.",
                sessionId,
                processedCount);

            return cancelled;
        }
    }

    private static string ComputeRelativePath(string canonicalRoot, string canonicalFile)
    {
        string normalizedRoot = canonicalRoot.EndsWith('\\') ? canonicalRoot : string.Concat(canonicalRoot, "\\");
        if (canonicalFile.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return canonicalFile[normalizedRoot.Length..];
        }

        return Path.GetFileName(canonicalFile);
    }

    private static void MaybeReportProgress(
        IProgress<ScanProgress>? progress,
        Guid sessionId,
        Guid rootFolderId,
        ScanSessionStatus status,
        long discoveredCount,
        long processedCount,
        long skippedAccessCount,
        long skippedSymlinkCount,
        Stopwatch stopwatch,
        ScanOptions options,
        ref long lastProgressTicks,
        ref long lastProgressItems,
        bool force)
    {
        if (progress is null)
        {
            return;
        }

        long elapsedMs = stopwatch.ElapsedMilliseconds;
        bool timeElapsed = (elapsedMs - lastProgressTicks) >= (long)options.ProgressThrottleInterval.TotalMilliseconds;
        bool itemsElapsed = (processedCount - lastProgressItems) >= options.ProgressThrottleItemStep;

        if (!force && !timeElapsed && !itemsElapsed)
        {
            return;
        }

        lastProgressTicks = elapsedMs;
        lastProgressItems = processedCount;

        string stage = status switch
        {
            ScanSessionStatus.Completed => "Scan complete",
            ScanSessionStatus.Cancelled => "Scan cancelled",
            ScanSessionStatus.Failed => "Scan failed",
            _ => "Scanning folders..."
        };

        progress.Report(new ScanProgress(
            sessionId,
            rootFolderId,
            status,
            discoveredCount,
            processedCount,
            skippedAccessCount,
            skippedSymlinkCount,
            stopwatch.Elapsed,
            stage));
    }
}
