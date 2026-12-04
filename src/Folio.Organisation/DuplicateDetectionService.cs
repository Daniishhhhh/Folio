using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Folio.Organisation;

/// <summary>
/// Size-filtered SHA-256 exact duplicate detector (Rules.md DATA-01, SEC-01, CODE-01, CODE-04).
/// Never deletes, modifies, or auto-marks user files for deletion.
/// </summary>
public sealed class DuplicateDetectionService : IDuplicateDetectionService
{
    public const long MaxHashFileBytes = 2L * 1024L * 1024L * 1024L; // 2 GB cap per candidate file
    public const int ChunkBufferBytes = 64 * 1024;
    public const int MaxHashDegreeOfParallelism = 2;

    private readonly IScanSessionRepository _sessionRepository;
    private readonly IRootFolderRepository _rootFolderRepository;
    private readonly IScannedFileRepository _scannedFileRepository;
    private readonly IDuplicateGroupRepository _duplicateGroupRepository;
    private readonly IRedactedLogger _logger;

    public DuplicateDetectionService(
        IScanSessionRepository sessionRepository,
        IRootFolderRepository rootFolderRepository,
        IScannedFileRepository scannedFileRepository,
        IDuplicateGroupRepository duplicateGroupRepository,
        IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(sessionRepository);
        ArgumentNullException.ThrowIfNull(rootFolderRepository);
        ArgumentNullException.ThrowIfNull(scannedFileRepository);
        ArgumentNullException.ThrowIfNull(duplicateGroupRepository);
        ArgumentNullException.ThrowIfNull(logger);

        _sessionRepository = sessionRepository;
        _rootFolderRepository = rootFolderRepository;
        _scannedFileRepository = scannedFileRepository;
        _duplicateGroupRepository = duplicateGroupRepository;
        _logger = logger;
    }

    public async Task<DuplicateSummary> DetectDuplicatesAsync(
        Guid sessionId,
        IProgress<DuplicateDetectionProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Stage 1: Group accessible session files by exact ByteSize; discard unique sizes.
        IReadOnlyList<ScannedFile> accessibleFiles =
            await _scannedFileRepository.GetAccessibleBySessionAsync(sessionId, cancellationToken).ConfigureAwait(false);

        List<ScannedFile> candidates = accessibleFiles
            .Where(f => f.ByteSize > 0)
            .GroupBy(f => f.ByteSize)
            .Where(g => g.Count() >= 2)
            .SelectMany(g => g)
            .ToList();

        progress?.Report(new DuplicateDetectionProgress(
            DuplicateDetectionStage.SizeCandidatesIdentified,
            FilesHashed: 0,
            TotalToHash: candidates.Count,
            GroupsFound: 0));

        if (candidates.Count == 0)
        {
            return new DuplicateSummary(sessionId, 0, 0, 0, 0, []);
        }

        PathGuard pathGuard = await OrganisationFileHelpers
            .BuildSessionPathGuardAsync(sessionId, _sessionRepository, _rootFolderRepository, cancellationToken)
            .ConfigureAwait(false);

        // Stage 2: Streaming chunked SHA-256 computation capped at 2 concurrent workers.
        var hashErrors = new ConcurrentBag<DuplicateHashError>();
        int hashesComputed = 0;

        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxHashDegreeOfParallelism,
                CancellationToken = cancellationToken,
            },
            async (candidate, ct) =>
            {
                await ProcessCandidateAsync(
                    candidate,
                    pathGuard,
                    hashErrors,
                    () =>
                    {
                        int count = Interlocked.Increment(ref hashesComputed);
                        progress?.Report(new DuplicateDetectionProgress(
                            DuplicateDetectionStage.Hashing,
                            FilesHashed: count,
                            TotalToHash: candidates.Count,
                            GroupsFound: 0));
                    },
                    ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

        // Stage 3: Form exact-hash DuplicateGroup rows and link member ScannedFile records.
        IReadOnlyList<ScannedFile> hashedFiles =
            await _scannedFileRepository.GetHashedBySessionAsync(sessionId, cancellationToken).ConfigureAwait(false);

        List<IGrouping<(string Sha256Hex, long ByteSize), ScannedFile>> duplicateClusters = hashedFiles
            .Where(f => !string.IsNullOrWhiteSpace(f.Sha256Hex))
            .GroupBy(f => (Sha256Hex: f.Sha256Hex!.ToLowerInvariant(), f.ByteSize))
            .Where(g => g.Count() >= 2)
            .ToList();

        int groupsCreated = 0;
        long totalWastedBytes = 0;

        foreach (IGrouping<(string Sha256Hex, long ByteSize), ScannedFile> cluster in duplicateClusters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<ScannedFile> members = [.. cluster];
            await _duplicateGroupRepository.UpsertGroupAndAssignFilesAsync(
                cluster.Key.Sha256Hex,
                cluster.Key.ByteSize,
                members,
                cancellationToken).ConfigureAwait(false);

            groupsCreated++;
            totalWastedBytes += (long)(members.Count - 1) * cluster.Key.ByteSize;
        }

        progress?.Report(new DuplicateDetectionProgress(
            DuplicateDetectionStage.GroupsFormed,
            FilesHashed: Volatile.Read(ref hashesComputed),
            TotalToHash: candidates.Count,
            GroupsFound: groupsCreated));

        _logger.LogSafeInfo(
            "Duplicate detection completed for session {SessionId}: candidates={Candidates}, hashed={Hashed}, groups={Groups}, wastedBytes={WastedBytes}.",
            sessionId,
            candidates.Count,
            Volatile.Read(ref hashesComputed),
            groupsCreated,
            totalWastedBytes);

        return new DuplicateSummary(
            sessionId,
            candidates.Count,
            Volatile.Read(ref hashesComputed),
            groupsCreated,
            totalWastedBytes,
            [.. hashErrors]);
    }

    public static async Task<string> ComputeStreamSha256HexAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        byte[] digest = await Sha256StreamHasher
            .ComputeHashBytesAsync(stream, MaxHashFileBytes, cancellationToken)
            .ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    private async Task ProcessCandidateAsync(
        ScannedFile candidate,
        PathGuard pathGuard,
        ConcurrentBag<DuplicateHashError> hashErrors,
        Action onHashPersisted,
        CancellationToken cancellationToken)
    {
        if (!pathGuard.TryResolveSafe(candidate.CanonicalPath, allowReparsePoints: false, out PathGuardResult guardResult))
        {
            FileScanStatus status = guardResult.Error == PathGuardError.ReparsePointBlocked
                ? FileScanStatus.SkippedReparsePoint
                : FileScanStatus.SkippedPermission;
            string errorCode = guardResult.Error == PathGuardError.ReparsePointBlocked
                ? "ERR_REPARSE_BLOCKED"
                : "ERR_PATHGUARD_REJECTED";

            await _scannedFileRepository.MarkInaccessibleAsync(candidate.Id, status, errorCode, cancellationToken).ConfigureAwait(false);
            hashErrors.Add(new DuplicateHashError(
                candidate.Id,
                guardResult.Error == PathGuardError.ReparsePointBlocked
                    ? DuplicateHashErrorReason.ReparsePointBlocked
                    : DuplicateHashErrorReason.PathGuardRejected));
            return;
        }

        if (!OrganisationFileHelpers.TryOpenValidatedReadHandle(
            candidate.CanonicalPath,
            out SafeFileHandle? handle,
            out ValidatedHandleMetadata metadata,
            out DuplicateHashErrorReason openErrorReason,
            out int win32Error))
        {
            if (openErrorReason is DuplicateHashErrorReason.AccessDenied or DuplicateHashErrorReason.ReparsePointBlocked)
            {
                FileScanStatus status = openErrorReason == DuplicateHashErrorReason.ReparsePointBlocked
                    ? FileScanStatus.SkippedReparsePoint
                    : FileScanStatus.SkippedPermission;
                await _scannedFileRepository.MarkInaccessibleAsync(candidate.Id, status, $"ERR_WIN32_{win32Error}", cancellationToken).ConfigureAwait(false);
            }

            hashErrors.Add(new DuplicateHashError(candidate.Id, openErrorReason));
            return;
        }

        using (handle)
        {
            long actualSize = metadata.ByteSize;
            if (actualSize > MaxHashFileBytes)
            {
                hashErrors.Add(new DuplicateHashError(candidate.Id, DuplicateHashErrorReason.FileTooLarge));
                return;
            }

            if (actualSize != candidate.ByteSize)
            {
                _logger.LogSafeDebug(
                    "Skipped duplicate hashing for file {FileId}: byte size changed from {ExpectedBytes} to {ActualBytes}.",
                    candidate.Id,
                    candidate.ByteSize,
                    actualSize);
                hashErrors.Add(new DuplicateHashError(candidate.Id, DuplicateHashErrorReason.SizeChangedSinceScan));
                return;
            }

            try
            {
                string shaHex = await OrganisationFileHelpers
                    .ComputeHandleSha256HexAsync(handle, actualSize, cancellationToken)
                    .ConfigureAwait(false);
                await _scannedFileRepository.UpdateSha256HashAsync(candidate.Id, shaHex, cancellationToken).ConfigureAwait(false);
                onHashPersisted();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                hashErrors.Add(new DuplicateHashError(candidate.Id, DuplicateHashErrorReason.AccessDenied));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                _logger.LogSafeWarning("Duplicate hash read failed for file {FileId}: {ErrorType}.", candidate.Id, ex.GetType().Name);
                hashErrors.Add(new DuplicateHashError(candidate.Id, DuplicateHashErrorReason.IoError));
            }
        }
    }
}
