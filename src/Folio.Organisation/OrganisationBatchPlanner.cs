using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Win32.SafeHandles;

namespace Folio.Organisation;

/// <summary>
/// Plans a non-destructive or move organisation batch, resolves collisions deterministically
/// (<c>_1.._999</c>), locks plan-time <c>SourceSha256Hex</c> and handle identity, persists all
/// <see cref="JournalEntry"/> rows (<c>Status = Planned</c>) before transitioning the batch to
/// <see cref="BatchStatus.PreFlightValidated"/>, and performs zero destination file mutations (Task 4.4).
/// </summary>
public sealed class OrganisationBatchPlanner : IOrganisationBatchPlanner
{
    public const int MaxCollisionSuffix = 999;
    public const string RootSubfolderName = "Folio_Organised";

    private readonly IScanSessionRepository _sessionRepository;
    private readonly IRootFolderRepository _rootFolderRepository;
    private readonly IScannedFileRepository _scannedFileRepository;
    private readonly IClassificationResultRepository _classificationRepository;
    private readonly IDuplicateGroupRepository _duplicateGroupRepository;
    private readonly IOrganisationBatchRepository _batchRepository;
    private readonly IRedactedLogger _logger;

    public OrganisationBatchPlanner(
        IScanSessionRepository sessionRepository,
        IRootFolderRepository rootFolderRepository,
        IScannedFileRepository scannedFileRepository,
        IClassificationResultRepository classificationRepository,
        IDuplicateGroupRepository duplicateGroupRepository,
        IOrganisationBatchRepository batchRepository,
        IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(sessionRepository);
        ArgumentNullException.ThrowIfNull(rootFolderRepository);
        ArgumentNullException.ThrowIfNull(scannedFileRepository);
        ArgumentNullException.ThrowIfNull(classificationRepository);
        ArgumentNullException.ThrowIfNull(duplicateGroupRepository);
        ArgumentNullException.ThrowIfNull(batchRepository);
        ArgumentNullException.ThrowIfNull(logger);

        _sessionRepository = sessionRepository;
        _rootFolderRepository = rootFolderRepository;
        _scannedFileRepository = scannedFileRepository;
        _classificationRepository = classificationRepository;
        _duplicateGroupRepository = duplicateGroupRepository;
        _batchRepository = batchRepository;
        _logger = logger;
    }

    public async Task<OrganisationPlanResult> PlanAsync(
        Guid sessionId,
        OrganisationOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid batchId = Guid.NewGuid();
        var errors = new List<PreFlightError>();
        var warnings = new List<PreFlightWarning>();

        var rootInspector = new PathGuard([]);
        string? destCanonicalRoot = null;
        if (!string.IsNullOrWhiteSpace(options.DestinationRoot) &&
            rootInspector.TryInspectRootCandidate(options.DestinationRoot, allowReparsePoints: false, out PathGuardResult destGuard) &&
            destGuard.Success &&
            destGuard.CanonicalPath is not null)
        {
            destCanonicalRoot = destGuard.CanonicalPath;
        }
        else
        {
            errors.Add(new PreFlightError(
                PreFlightErrorKind.DestinationInvalid,
                "Destination folder does not exist, is inaccessible, or uses an unpermitted symlink/junction."));
        }

        string persistedDestRoot = destCanonicalRoot ?? options.DestinationRoot ?? string.Empty;
        var draftBatch = new OrganisationBatch(
            batchId,
            options.OperationType,
            persistedDestRoot,
            BatchStatus.Draft,
            PlannedFileCount: 0,
            CompletedFileCount: 0,
            FailedFileCount: 0,
            TotalPlannedBytes: 0,
            CreatedAtUtc: now,
            ApprovedAtUtc: null,
            CompletedAtUtc: null,
            UndoneAtUtc: null);

        await _batchRepository.InsertBatchAsync(draftBatch, ct).ConfigureAwait(false);

        if (destCanonicalRoot is null)
        {
            return await FailPlanAsync(draftBatch, errors, warnings, ct).ConfigureAwait(false);
        }

        if (OrganisationFileHelpers.IsProtectedSystemDirectory(destCanonicalRoot))
        {
            errors.Add(new PreFlightError(
                PreFlightErrorKind.DestinationInsideSystemDirectory,
                "Destination cannot reside inside a protected Windows system folder."));
            return await FailPlanAsync(draftBatch, errors, warnings, ct).ConfigureAwait(false);
        }

        // Check DestinationInsideSource against all authorised source roots (and session root).
        IReadOnlyList<RootFolder> allRoots = await _rootFolderRepository.GetAllAsync(ct).ConfigureAwait(false);
        HashSet<string> sourceRootCanonicals = new(StringComparer.OrdinalIgnoreCase);

        void CollectSourceRoot(string raw)
        {
            if (rootInspector.TryInspectRootCandidate(raw, allowReparsePoints: false, out PathGuardResult r) && r.CanonicalPath is not null)
            {
                sourceRootCanonicals.Add(r.CanonicalPath);
            }
        }

        ScanSession? session = await _sessionRepository.GetByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is not null)
        {
            RootFolder? sessionRoot = await _rootFolderRepository.GetByIdAsync(session.RootFolderId, ct).ConfigureAwait(false);
            if (sessionRoot is not null)
            {
                CollectSourceRoot(sessionRoot.CanonicalPath);
            }
        }

        foreach (RootFolder root in allRoots)
        {
            if (root.IsEnabled)
            {
                CollectSourceRoot(root.CanonicalPath);
            }
        }

        foreach (string sourceRoot in sourceRootCanonicals)
        {
            if (OrganisationFileHelpers.IsSameOrDescendantPath(destCanonicalRoot, sourceRoot))
            {
                errors.Add(new PreFlightError(
                    PreFlightErrorKind.DestinationInsideSource,
                    "Destination folder cannot be inside any scanned source folder (recursive copy hazard)."));
                return await FailPlanAsync(draftBatch, errors, warnings, ct).ConfigureAwait(false);
            }
        }

        // Destination writability check using FILE_FLAG_DELETE_ON_CLOSE (zero File.Delete calls).
        if (!OrganisationFileHelpers.TryProbeDestinationWritable(destCanonicalRoot, out int writeWin32Err))
        {
            errors.Add(new PreFlightError(
                PreFlightErrorKind.DestinationNotWritable,
                $"Destination folder is not writable (Win32 error {writeWin32Err})."));
            return await FailPlanAsync(draftBatch, errors, warnings, ct).ConfigureAwait(false);
        }

        IReadOnlyList<ScannedFile> accessibleFiles =
            await _scannedFileRepository.GetAccessibleBySessionAsync(sessionId, ct).ConfigureAwait(false);
        IReadOnlyDictionary<Guid, ClassificationResult> classifications =
            await _classificationRepository.GetAllByFileIdAsync(ct).ConfigureAwait(false);
        IReadOnlyList<DuplicateGroupWithMembers> duplicateGroups =
            await _duplicateGroupRepository.GetGroupsWithMembersAsync(ct).ConfigureAwait(false);

        Dictionary<Guid, (bool UserSelectedKeeper, Guid PrimaryFileId)> dupGroupById = [];
        foreach (DuplicateGroupWithMembers dg in duplicateGroups)
        {
            dupGroupById[dg.Group.Id] = (dg.UserSelectedKeeper, dg.Group.PrimaryFileId);
        }

        PathGuard sourceGuard = await OrganisationFileHelpers
            .BuildSessionPathGuardAsync(sessionId, _sessionRepository, _rootFolderRepository, ct)
            .ConfigureAwait(false);

        string baseOrganisedPath = Path.Join(destCanonicalRoot, RootSubfolderName);
        var reservedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plannedEntries = new List<JournalEntry>();
        var collisionRenames = new List<string>();
        var categoryStats = new Dictionary<string, (MediaKind Kind, int Count, long Bytes)>(StringComparer.Ordinal);
        var sampledCandidates = new List<ScannedFile>();

        int photosCount = 0;
        int videosCount = 0;
        int duplicatesCount = 0;
        int reviewCount = 0;
        int unresolvableCount = 0;
        long totalPlannedBytes = 0L;

        foreach (ScannedFile file in accessibleFiles)
        {
            ct.ThrowIfCancellationRequested();

            if (!TryResolveDestinationSubfolder(
                file,
                options,
                classifications,
                dupGroupById,
                out string? relativeSubfolder,
                out bool isDuplicateSecondary,
                out bool isReviewItem))
            {
                continue;
            }

            sampledCandidates.Add(file);

            string targetDir = string.IsNullOrEmpty(relativeSubfolder)
                ? baseOrganisedPath
                : Path.Join(baseOrganisedPath, relativeSubfolder.Replace('/', '\\'));

            if (!TryAllocateNonCollidingPath(
                targetDir,
                file.FileName,
                reservedDestinations,
                out string plannedDestPath,
                out bool collisionRenamed,
                out string resolvedFileName))
            {
                unresolvableCount++;
                continue;
            }

            if (collisionRenamed)
            {
                collisionRenames.Add($"{file.FileName} -> {resolvedFileName}");
            }

            // Conflict 2 Ruling (NON-NEGOTIABLE): SourceSha256Hex TEXT NOT NULL computed/verified at plan time.
            (bool identityOk, uint lockedVolSerial, ulong lockedFileIndex, long lockedSize, string? sourceSha256Hex) =
                await LockSourceIdentityAndHashAsync(file, sourceGuard, ct).ConfigureAwait(false);

            if (!identityOk || string.IsNullOrEmpty(sourceSha256Hex))
            {
                unresolvableCount++;
                continue;
            }

            var entry = new JournalEntry(
                Id: Guid.NewGuid(),
                BatchId: batchId,
                ScannedFileId: file.Id,
                OperationType: options.OperationType,
                SourceCanonicalPath: file.CanonicalPath,
                SourceVolumeSerialNumber: lockedVolSerial,
                SourceFileIndex: lockedFileIndex,
                SourceSha256Hex: sourceSha256Hex,
                SourceByteSize: lockedSize,
                PlannedDestCanonicalPath: plannedDestPath,
                ActualDestCanonicalPath: null,
                CollisionRenamed: collisionRenamed,
                Status: JournalEntryStatus.Planned,
                ErrorCode: null,
                UpdatedAtUtc: DateTimeOffset.UtcNow);

            plannedEntries.Add(entry);
            totalPlannedBytes += lockedSize;

            if (isDuplicateSecondary)
            {
                duplicatesCount++;
            }
            else if (file.DetectedMediaKind == MediaKind.Photo)
            {
                photosCount++;
            }
            else if (file.DetectedMediaKind == MediaKind.Video)
            {
                videosCount++;
            }

            if (isReviewItem)
            {
                reviewCount++;
            }

            string breakdownKey = string.IsNullOrEmpty(relativeSubfolder) ? RootSubfolderName : relativeSubfolder;
            if (categoryStats.TryGetValue(breakdownKey, out (MediaKind Kind, int Count, long Bytes) existingStat))
            {
                categoryStats[breakdownKey] = (existingStat.Kind, existingStat.Count + 1, existingStat.Bytes + lockedSize);
            }
            else
            {
                categoryStats[breakdownKey] = (file.DetectedMediaKind, 1, lockedSize);
            }
        }

        if (plannedEntries.Count == 0 && unresolvableCount == 0)
        {
            errors.Add(new PreFlightError(
                PreFlightErrorKind.NoFilesEligible,
                "No scanned files match the selected organisation options."));
            return await FailPlanAsync(draftBatch, errors, warnings, ct).ConfigureAwait(false);
        }

        // Persist every Planned JournalEntry in batches of 100 inside BEGIN IMMEDIATE transactions.
        await _batchRepository.InsertJournalEntriesAsync(plannedEntries, ct).ConfigureAwait(false);

        // Pre-flight check: destination free space >= 1.1x total planned bytes (GetDiskFreeSpaceExW).
        ulong availableFreeBytes = 0;
        if (OrganisationFileHelpers.TryQueryDiskFreeBytes(destCanonicalRoot, out availableFreeBytes))
        {
            double requiredWithHeadroom = totalPlannedBytes * 1.1;
            if (availableFreeBytes < requiredWithHeadroom)
            {
                warnings.Add(new PreFlightWarning(
                    PreFlightWarningKind.InsufficientSpace,
                    $"Destination free space ({CategoryDisplayInfo.FormatBytes((long)Math.Min(long.MaxValue, availableFreeBytes))}) is below the recommended 1.1x headroom ({CategoryDisplayInfo.FormatBytes((long)Math.Ceiling(requiredWithHeadroom))})."));
            }
        }

        // Pre-flight check: verify 10% random sample of source files via PathGuard.
        if (sampledCandidates.Count > 0)
        {
            int sampleSize = Math.Max(1, (int)Math.Ceiling(sampledCandidates.Count * 0.10));
            bool anySampleChanged = false;
            for (int i = 0; i < sampleSize; i++)
            {
                int idx = RandomNumberGenerator.GetInt32(sampledCandidates.Count);
                ScannedFile picked = sampledCandidates[idx];
                if (!sourceGuard.TryResolveSafe(picked.CanonicalPath, allowReparsePoints: false, out _))
                {
                    anySampleChanged = true;
                    break;
                }
            }

            if (anySampleChanged)
            {
                warnings.Add(new PreFlightWarning(
                    PreFlightWarningKind.SourceFilesChanged,
                    "One or more sampled source files changed or became inaccessible since scanning."));
            }
        }

        var validatedBatch = draftBatch with
        {
            Status = BatchStatus.PreFlightValidated,
            PlannedFileCount = plannedEntries.Count,
            TotalPlannedBytes = totalPlannedBytes,
        };

        await _batchRepository.MarkBatchValidatedAsync(
            batchId,
            plannedEntries.Count,
            totalPlannedBytes,
            ct).ConfigureAwait(false);
        List<CategoryPlanBreakdown> breakdowns = categoryStats
            .Select(kvp => new CategoryPlanBreakdown(kvp.Key, kvp.Value.Kind, kvp.Value.Count, kvp.Value.Bytes))
            .OrderByDescending(b => b.FileCount)
            .ThenBy(b => b.SubfolderName, StringComparer.Ordinal)
            .ToList();

        string structurePreview = BuildStructurePreview(destCanonicalRoot, breakdowns);

        _logger.LogSafeInfo(
            "Pre-flight plan {BatchId} validated: mode={Mode}, entries={Count}, conflicts={Conflicts}, warnings={Warnings}.",
            batchId,
            options.OperationType,
            plannedEntries.Count,
            unresolvableCount,
            warnings.Count);

        return new OrganisationPlanResult(
            validatedBatch,
            TotalFiles: plannedEntries.Count + unresolvableCount,
            TotalPhotosCount: photosCount,
            TotalVideosCount: videosCount,
            TotalDuplicatesCount: duplicatesCount,
            ReviewRequiredCount: reviewCount,
            ConflictUnresolvableCount: unresolvableCount,
            TotalBytes: totalPlannedBytes,
            AvailableDestinationBytes: (long)Math.Min(long.MaxValue, availableFreeBytes),
            Warnings: warnings,
            Errors: errors,
            CategoryBreakdowns: breakdowns,
            CollisionRenames: collisionRenames,
            DestinationStructurePreview: structurePreview);
    }

    private async Task<OrganisationPlanResult> FailPlanAsync(
        OrganisationBatch draftBatch,
        IReadOnlyList<PreFlightError> errors,
        IReadOnlyList<PreFlightWarning> warnings,
        CancellationToken ct)
    {
        OrganisationBatch failed = draftBatch with { Status = BatchStatus.Failed };
        await _batchRepository.UpdateBatchStatusAsync(
            draftBatch.Id,
            BatchStatus.Failed,
            completedFileCount: 0,
            failedFileCount: 0,
            approvedAtUtc: null,
            completedAtUtc: DateTimeOffset.UtcNow,
            undoneAtUtc: null,
            ct).ConfigureAwait(false);

        return new OrganisationPlanResult(
            failed,
            TotalFiles: 0,
            TotalPhotosCount: 0,
            TotalVideosCount: 0,
            TotalDuplicatesCount: 0,
            ReviewRequiredCount: 0,
            ConflictUnresolvableCount: 0,
            TotalBytes: 0L,
            AvailableDestinationBytes: 0L,
            Warnings: warnings,
            Errors: errors,
            CategoryBreakdowns: [],
            CollisionRenames: [],
            DestinationStructurePreview: string.Empty);
    }

    private static bool TryResolveDestinationSubfolder(
        ScannedFile file,
        OrganisationOptions options,
        IReadOnlyDictionary<Guid, ClassificationResult> classifications,
        Dictionary<Guid, (bool UserSelectedKeeper, Guid PrimaryFileId)> dupGroupById,
        out string? subfolder,
        out bool isDuplicateSecondary,
        out bool isReviewItem)
    {
        subfolder = null;
        isDuplicateSecondary = false;
        isReviewItem = false;

        // Conflict 3 Ruling: Route non-keeper duplicates to Duplicates/Exact_Duplicates ONLY when user actively picked a keeper.
        if (file.DuplicateGroupId.HasValue &&
            dupGroupById.TryGetValue(file.DuplicateGroupId.Value, out (bool UserSelectedKeeper, Guid PrimaryFileId) groupInfo) &&
            groupInfo.UserSelectedKeeper &&
            file.Id != groupInfo.PrimaryFileId)
        {
            if (!options.IncludeDuplicates)
            {
                return false;
            }

            isDuplicateSecondary = true;
            subfolder = options.PreserveOriginalStructure
                ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                : "Duplicates/Exact_Duplicates";
            return true;
        }

        classifications.TryGetValue(file.Id, out ClassificationResult? cls);
        MediaCategory? effectiveCategory = cls is null ? null : (cls.UserOverrideCategory ?? cls.PredictedCategory);

        switch (file.DetectedMediaKind)
        {
            case MediaKind.Photo:
                if (!options.IncludePhotos)
                {
                    return false;
                }

                isReviewItem = effectiveCategory is null or MediaCategory.ReviewRequired;
                subfolder = options.PreserveOriginalStructure
                    ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                    : MapPhotoSubfolder(effectiveCategory);
                return true;

            case MediaKind.Video:
                if (!options.IncludeVideos)
                {
                    return false;
                }

                isReviewItem = effectiveCategory is null or MediaCategory.ReviewRequired;
                subfolder = options.PreserveOriginalStructure
                    ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                    : MapVideoSubfolder(effectiveCategory);
                return true;

            case MediaKind.Document:
                if (!options.IncludeDocuments)
                {
                    return false;
                }

                subfolder = options.PreserveOriginalStructure
                    ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                    : "Documents";
                return true;

            case MediaKind.Miscellaneous:
                if (!options.IncludeOther)
                {
                    return false;
                }

                subfolder = options.PreserveOriginalStructure
                    ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                    : "Other";
                return true;

            default:
                if (!options.IncludeOther)
                {
                    return false;
                }

                isReviewItem = true;
                subfolder = options.PreserveOriginalStructure
                    ? Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty
                    : "Other";
                return true;
        }
    }

    internal static string MapPhotoSubfolder(MediaCategory? category) =>
        category switch
        {
            MediaCategory.Screenshots => "Photos/Screenshots",
            MediaCategory.NightAndMood => "Photos/Night_and_Moody",
            MediaCategory.GoldenHour => "Photos/Golden_Hour",
            MediaCategory.SkyAndSea => "Photos/Sky_and_Sea",
            MediaCategory.PortraitShots => "Photos/Portraits",
            MediaCategory.EverydayPhotos => "Photos/Everyday",
            _ => "Photos/Review_Required",
        };

    internal static string MapVideoSubfolder(MediaCategory? category) =>
        category switch
        {
            MediaCategory.QuickClips => "Videos/Quick_Clips",
            MediaCategory.BRoll => "Videos/B_Roll",
            MediaCategory.LongTakes => "Videos/Long_Takes",
            _ => "Videos/Review_Required",
        };

    public static bool TryAllocateNonCollidingPath(
        string targetDirectory,
        string originalFileName,
        ISet<string> reservedPaths,
        out string plannedDestPath,
        out bool collisionRenamed,
        out string resolvedFileName)
    {
        string sanitizedName = DuplicateMemberLogic.ExtractLeafFileName(originalFileName);
        if (string.IsNullOrWhiteSpace(sanitizedName))
        {
            sanitizedName = "file";
        }

        string initialCandidate = Path.Join(targetDirectory, sanitizedName);
        if (!reservedPaths.Contains(initialCandidate) && !File.Exists(initialCandidate))
        {
            reservedPaths.Add(initialCandidate);
            plannedDestPath = initialCandidate;
            collisionRenamed = false;
            resolvedFileName = sanitizedName;
            return true;
        }

        string stem = Path.GetFileNameWithoutExtension(sanitizedName);
        string ext = Path.GetExtension(sanitizedName);

        for (int n = 1; n <= MaxCollisionSuffix; n++)
        {
            string candidateName = string.Create(CultureInfo.InvariantCulture, $"{stem}_{n}{ext}");
            string candidatePath = Path.Join(targetDirectory, candidateName);
            if (!reservedPaths.Contains(candidatePath) && !File.Exists(candidatePath))
            {
                reservedPaths.Add(candidatePath);
                plannedDestPath = candidatePath;
                collisionRenamed = true;
                resolvedFileName = candidateName;
                return true;
            }
        }

        plannedDestPath = string.Empty;
        collisionRenamed = false;
        resolvedFileName = string.Empty;
        return false;
    }

    private static async Task<(bool Ok, uint VolSerial, ulong FileIndex, long Size, string? Sha256Hex)> LockSourceIdentityAndHashAsync(
        ScannedFile file,
        PathGuard sourceGuard,
        CancellationToken ct)
    {
        if (!sourceGuard.TryResolveSafe(file.CanonicalPath, allowReparsePoints: false, out _))
        {
            return (false, 0, 0, 0, null);
        }

        if (!OrganisationFileHelpers.TryOpenValidatedReadHandle(
            file.CanonicalPath,
            out SafeFileHandle? handle,
            out ValidatedHandleMetadata meta,
            out _,
            out _))
        {
            return (false, 0, 0, 0, null);
        }

        using (handle)
        {
            if (meta.ByteSize != file.ByteSize || meta.FileIndex != file.FileIndex)
            {
                return (false, 0, 0, 0, null);
            }

            if (!string.IsNullOrWhiteSpace(file.Sha256Hex) && file.Sha256Hex.Length == 64)
            {
                return (true, meta.VolumeSerialNumber, meta.FileIndex, meta.ByteSize, file.Sha256Hex);
            }

            string sha256Hex = await OrganisationFileHelpers
                .ComputeHandleSha256HexAsync(handle, meta.ByteSize, ct)
                .ConfigureAwait(false);
            return (true, meta.VolumeSerialNumber, meta.FileIndex, meta.ByteSize, sha256Hex);
        }
    }

    private static string BuildStructurePreview(string destCanonicalRoot, List<CategoryPlanBreakdown> breakdowns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{destCanonicalRoot}\\{RootSubfolderName}\\");
        int maxLines = Math.Min(9, breakdowns.Count);
        for (int i = 0; i < maxLines; i++)
        {
            CategoryPlanBreakdown item = breakdowns[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"  ├── {item.SubfolderName}/ ({item.FileCount:N0})");
        }

        if (breakdowns.Count > 9)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  └── ... (+{breakdowns.Count - 9} more folders)");
        }

        return sb.ToString().TrimEnd();
    }
}
