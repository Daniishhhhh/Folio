using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.App.Services;
using Folio.Core;
using Folio.MediaInspect;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Folio.App.ViewModels;

/// <summary>
/// Presentation ViewModel for FOLIO's folder selection, live scan pipeline,
/// polaroid thumbnail grid, and status reporting (Rules.md CODE-08, UI-01, UI-04).
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int ThumbnailDecodeConcurrency = 4;
    private const int ThumbnailPixelSize = 240;

    private readonly IRootFolderRepository _rootFolderRepository;
    private readonly IScannedFileRepository _scannedFileRepository;
    private readonly IScanOrchestrator _scanOrchestrator;
    private readonly IMediaClassificationOrchestrator _classificationOrchestrator;
    private readonly IClassificationResultRepository _classificationResultRepository;
    private readonly IDuplicateGroupRepository _duplicateGroupRepository;
    private readonly IOrganisationBatchRepository _batchRepository;
    private readonly IOrganisationBatchPlanner _batchPlanner;
    private readonly IOrganisationBatchExecutor _batchExecutor;
    private readonly IUndoService _undoService;
    private readonly IWorkerChannel _workerChannel;
    private readonly IRedactedLogger _logger;
    private readonly Func<Task<string?>> _pickFolderAsync;
    private readonly SemaphoreSlim _thumbnailThrottle;
    private readonly bool _ownsThumbnailThrottle;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<MediaCategory, PhotoCategoryCardViewModel> _categoryCardsByCategory = [];
    private readonly Dictionary<Guid, ThumbnailCardViewModel> _cardsByFileId = [];
    private readonly Dictionary<Guid, (MediaCategory Category, float Confidence)> _classifiedPhotosByFileId = [];

    private IOrganisationDialogHost? _dialogHost;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _classificationCts;
    private RootFolder? _activeRootFolder;
    private Guid? _activeScanSessionId;
    private ThumbnailCardViewModel? _selectedCard;
    private int _scanGeneration;
    private int _activeClassificationJobs;
    private int _nonPhotoReviewRequiredCount;
    private bool _hasCompletedDuplicateDetection;
    private bool _isOrganising;
    private bool _disposed;

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial string FileSummaryText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OrganiseCommand))]
    public partial bool IsOrganiseEnabled { get; set; } // Enabled only after scan + classification + duplicates complete (Rules.md UI-01, Task 4.5C)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan))]
    [NotifyPropertyChangedFor(nameof(CanScanOrCancel))]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
    [NotifyPropertyChangedFor(nameof(IsReplayEnabled))]
    [NotifyCanExecuteChangedFor(nameof(ScanOrCancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplayCommand))]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial string SelectedFolderDisplay { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan))]
    [NotifyPropertyChangedFor(nameof(CanScanOrCancel))]
    [NotifyPropertyChangedFor(nameof(IsReplayEnabled))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewList))]
    [NotifyPropertyChangedFor(nameof(HasNoItems))]
    [NotifyCanExecuteChangedFor(nameof(ScanOrCancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplayCommand))]
    public partial bool IsDemoMode { get; set; }

    [ObservableProperty]
    public partial string ScanProgressLabel { get; set; }

    [ObservableProperty]
    public partial double ScanProgressFraction { get; set; }

    [ObservableProperty]
    public partial bool IsScanIndeterminate { get; set; }

    [ObservableProperty]
    public partial string DemoReplayStatus { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowPreviewList))]
    [NotifyPropertyChangedFor(nameof(HasNoItems))]
    public partial bool HasScannedFiles { get; set; }

    [ObservableProperty]
    public partial long TotalPhotosCount { get; set; }

    [ObservableProperty]
    public partial long TotalVideosCount { get; set; }

    [ObservableProperty]
    public partial long TotalOtherCount { get; set; }

    [ObservableProperty]
    public partial int ScanErrorCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DuplicateSummaryTitle))]
    [NotifyPropertyChangedFor(nameof(DuplicateSummaryDetail))]
    public partial DuplicateSummary? DuplicateSummary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClassificationUnavailable))]
    public partial bool IsClassificationAvailable { get; set; } = true;

    public bool IsClassificationUnavailable => !IsClassificationAvailable;

    [ObservableProperty]
    public partial bool IsClassificationRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoQuickClipsCountText))]
    public partial int VideoQuickClipsCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoBRollCountText))]
    public partial int VideoBRollCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoLongTakesCountText))]
    public partial int VideoLongTakesCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DocumentsCountText))]
    public partial long TotalDocumentsCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OtherFilesCountText))]
    public partial long TotalPureOtherCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReviewRequiredSummaryText))]
    public partial int ReviewRequiredCount { get; set; }

    public string VideoQuickClipsCountText => CategoryDisplayInfo.FormatCountBadgeText(VideoQuickClipsCount);

    public string VideoBRollCountText => CategoryDisplayInfo.FormatCountBadgeText(VideoBRollCount);

    public string VideoLongTakesCountText => CategoryDisplayInfo.FormatCountBadgeText(VideoLongTakesCount);

    public string DocumentsCountText => Math.Max(0L, TotalDocumentsCount).ToString(CultureInfo.InvariantCulture);

    public string OtherFilesCountText => Math.Max(0L, TotalPureOtherCount).ToString(CultureInfo.InvariantCulture);

    public string DuplicateSummaryTitle => DuplicateSummary is { TotalDuplicateGroups: > 0 } summary
        ? string.Create(CultureInfo.InvariantCulture, $"{summary.TotalDuplicateGroups:N0} duplicate groups")
        : "None found";

    public string DuplicateSummaryDetail => DuplicateSummary is { TotalDuplicateGroups: > 0 } summary
        ? string.Create(CultureInfo.InvariantCulture, $"{CategoryDisplayInfo.FormatBytes(summary.TotalWastedBytes)} redundant across copies")
        : "No identical files detected yet";

    public string ReviewRequiredSummaryText => ReviewRequiredCount == 1
        ? "1 item needs attention"
        : string.Create(CultureInfo.InvariantCulture, $"{ReviewRequiredCount:N0} items need attention");

    public ObservableCollection<ThumbnailCardViewModel> ThumbnailItems { get; } = [];

    public ObservableCollection<ThumbnailCardViewModel> FilteredThumbnailItems { get; } = [];

    public FilterState Filter { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterStatusSummaryText))]
    public partial string ActiveFilterLabel { get; set; } = "All Photos & Videos";

    [ObservableProperty]
    public partial bool HasActiveFilter { get; set; }

    public string FilterStatusSummaryText => MediaGridFilterLogic.FormatFilterStatusSummary(
        FilteredThumbnailItems.Count,
        ThumbnailItems.Count,
        ActiveFilterLabel);

    public ObservableCollection<PhotoCategoryCardViewModel> PhotoCategoryCardViewModels { get; } = [];

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroupViewModels { get; } = [];

    public ObservableCollection<BatchHistoryItemViewModel> BatchHistoryItems { get; } = [];

    [ObservableProperty]
    public partial bool HasHistoryBatches { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoDuplicateGroups))]
    public partial bool HasDuplicateGroups { get; set; }

    public bool HasNoDuplicateGroups => !HasDuplicateGroups;

    [ObservableProperty]
    public partial string TotalWastedBytesDisplay { get; set; } = "0 B recoverable";

    public string DuplicateGroupsCountText => CategoryDisplayInfo.FormatCountBadgeText(DuplicateGroupViewModels.Count);

    public Dictionary<MediaCategory, int> PhotoCategoryCounts { get; } = [];

    public Dictionary<MediaCategory, int> VideoCategoryCounts { get; } = [];

    public bool CanScan => !IsScanning && _activeRootFolder is not null && !IsDemoMode;

    public bool CanScanOrCancel => !IsDemoMode && (IsScanning || _activeRootFolder is not null);

    public string ScanButtonText => IsScanning ? "Cancel Scan" : "Scan";

    public bool IsReplayEnabled => IsDemoMode && !IsScanning;

    public bool ShowEmptyState => !HasScannedFiles && !IsDemoMode;

    public bool ShowPreviewList => HasScannedFiles || IsDemoMode;

    public bool HasNoItems => ShowEmptyState;

    public MainViewModel(
        IRootFolderRepository rootFolderRepository,
        IScannedFileRepository scannedFileRepository,
        IScanOrchestrator scanOrchestrator,
        IMediaClassificationOrchestrator classificationOrchestrator,
        IClassificationResultRepository classificationResultRepository,
        IDuplicateGroupRepository duplicateGroupRepository,
        IOrganisationBatchRepository batchRepository,
        IOrganisationBatchPlanner batchPlanner,
        IOrganisationBatchExecutor batchExecutor,
        IUndoService undoService,
        IWorkerChannel workerChannel,
        IRedactedLogger logger,
        Func<Task<string?>> pickFolderAsync,
        SemaphoreSlim? sharedIpcGate = null)
    {
        ArgumentNullException.ThrowIfNull(rootFolderRepository);
        ArgumentNullException.ThrowIfNull(scannedFileRepository);
        ArgumentNullException.ThrowIfNull(scanOrchestrator);
        ArgumentNullException.ThrowIfNull(classificationOrchestrator);
        ArgumentNullException.ThrowIfNull(classificationResultRepository);
        ArgumentNullException.ThrowIfNull(duplicateGroupRepository);
        ArgumentNullException.ThrowIfNull(batchRepository);
        ArgumentNullException.ThrowIfNull(batchPlanner);
        ArgumentNullException.ThrowIfNull(batchExecutor);
        ArgumentNullException.ThrowIfNull(undoService);
        ArgumentNullException.ThrowIfNull(workerChannel);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(pickFolderAsync);

        _rootFolderRepository = rootFolderRepository;
        _scannedFileRepository = scannedFileRepository;
        _scanOrchestrator = scanOrchestrator;
        _classificationOrchestrator = classificationOrchestrator;
        _classificationResultRepository = classificationResultRepository;
        _duplicateGroupRepository = duplicateGroupRepository;
        _batchRepository = batchRepository;
        _batchPlanner = batchPlanner;
        _batchExecutor = batchExecutor;
        _undoService = undoService;
        _workerChannel = workerChannel;
        _logger = logger;
        _pickFolderAsync = pickFolderAsync;
        _ownsThumbnailThrottle = sharedIpcGate is null;
        _thumbnailThrottle = sharedIpcGate ?? new SemaphoreSlim(ThumbnailDecodeConcurrency, ThumbnailDecodeConcurrency);

        foreach (CategoryDisplayInfo.CategoryDescriptor descriptor in CategoryDisplayInfo.OrderedPhotoCategories)
        {
            var cardVm = new PhotoCategoryCardViewModel(
                descriptor.Category,
                selectedCat => SetCategoryFilter(selectedCat),
                ClearFilter);
            PhotoCategoryCardViewModels.Add(cardVm);
            _categoryCardsByCategory[descriptor.Category] = cardVm;
            PhotoCategoryCounts[descriptor.Category] = 0;
        }

        VideoCategoryCounts[MediaCategory.QuickClips] = 0;
        VideoCategoryCounts[MediaCategory.BRoll] = 0;
        VideoCategoryCounts[MediaCategory.LongTakes] = 0;
        VideoCategoryCounts[MediaCategory.ReviewRequired] = 0;

        StatusText = "Ready";
        FileSummaryText = "0 files · 0 photos · 0 videos";
        SelectedFolderDisplay = "No folder selected";
        ScanProgressLabel = string.Empty;
        DemoReplayStatus = string.Empty;
        IsOrganiseEnabled = false;
    }

    public void SetDialogHost(IOrganisationDialogHost dialogHost)
    {
        ArgumentNullException.ThrowIfNull(dialogHost);
        _dialogHost = dialogHost;
    }

    public void SetClassificationAvailable(bool isAvailable)
    {
        IsClassificationAvailable = isAvailable;
        if (!IsScanning && !IsDemoMode)
        {
            StatusText = isAvailable
                ? "Ready — AI photo classification enabled"
                : "Photo classification unavailable — model files missing or corrupted.";
        }
    }

    public async Task InitializeAsync(bool isClassificationAvailable = true, CancellationToken cancellationToken = default)
    {
        try
        {
            IsClassificationAvailable = isClassificationAvailable;
            StatusText = "Opening local index...";
            IReadOnlyList<RootFolder> roots = await _rootFolderRepository.GetAllAsync(cancellationToken).ConfigureAwait(true);
            List<string> enabledRootPaths = [];
            foreach (RootFolder root in roots)
            {
                if (root.IsEnabled)
                {
                    _activeRootFolder = root;
                    enabledRootPaths.Add(root.CanonicalPath);
                }
            }

            if (_workerChannel is IAuthorisedRootRegistry rootRegistry)
            {
                rootRegistry.SetAuthorisedRoots(enabledRootPaths);
            }

            if (_activeRootFolder is not null)
            {
                SelectedFolderDisplay = _activeRootFolder.DisplayName;
            }

            await RefreshFromDatabaseAsync(cancellationToken).ConfigureAwait(true);
            StatusText = isClassificationAvailable
                ? "Ready"
                : "Photo classification unavailable — model files missing or corrupted.";
            NotifyScanCommandsChanged();
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogSafeError(ex, "Failed to initialize workspace index.");
            StatusText = "Error loading local index";
        }
    }

    [RelayCommand]
    private async Task ChooseFoldersAsync()
    {
        if (IsScanning)
        {
            return;
        }

        string? rawFolderPath = await _pickFolderAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(rawFolderPath))
        {
            return;
        }

        PathGuard inspector = new([]);
        if (!inspector.TryInspectRootCandidate(rawFolderPath, allowReparsePoints: false, out PathGuardResult result) ||
            result.CanonicalPath is null)
        {
            StatusText = result.Error == PathGuardError.ReparsePointBlocked
                ? "Selected folder rejected: symbolic links/junctions are blocked by default"
                : $"Unable to authorise folder ({result.Error})";
            return;
        }

        string displayName = Path.GetFileName(result.CanonicalPath);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = result.CanonicalPath;
        }

        RootFolder saved = await _rootFolderRepository
            .AddOrEnableAsync(result.CanonicalPath, displayName, CancellationToken.None)
            .ConfigureAwait(true);

        _activeRootFolder = saved;
        SelectedFolderDisplay = saved.DisplayName;
        StatusText = $"Authorised folder: {saved.DisplayName}";

        if (_workerChannel is IAuthorisedRootRegistry rootRegistry)
        {
            IReadOnlyList<RootFolder> allRoots = await _rootFolderRepository.GetAllAsync(CancellationToken.None).ConfigureAwait(true);
            rootRegistry.SetAuthorisedRoots(allRoots.Where(r => r.IsEnabled).Select(r => r.CanonicalPath));
        }

        if (IsDemoMode)
        {
            IsDemoMode = false;
            DemoReplayStatus = string.Empty;
            await RefreshFromDatabaseAsync(CancellationToken.None).ConfigureAwait(true);
        }

        NotifyScanCommandsChanged();
    }

    [RelayCommand(CanExecute = nameof(CanScanOrCancel))]
    private Task ScanOrCancelAsync()
    {
        if (IsScanning)
        {
            CancelScan();
            return Task.CompletedTask;
        }

        return ScanAsync();
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        if (_activeRootFolder is null || IsScanning || IsDemoMode)
        {
            return;
        }

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        CancellationToken token = _scanCts.Token;
        _classificationCts?.Cancel();
        _classificationCts?.Dispose();
        _classificationCts = new CancellationTokenSource();
        CancellationToken classificationToken = _classificationCts.Token;
        int currentGeneration = Interlocked.Increment(ref _scanGeneration);

        ThumbnailItems.Clear();
        FilteredThumbnailItems.Clear();
        _selectedCard = null;
        _activeScanSessionId = null;
        _hasCompletedDuplicateDetection = false;
        ResetClassificationAndSummaryState();
        HasScannedFiles = false;
        TotalPhotosCount = 0;
        TotalVideosCount = 0;
        TotalOtherCount = 0;
        ScanErrorCount = 0;

        IsScanning = true;
        UpdateOrganiseEnablement();
        IsScanIndeterminate = true;
        ScanProgressFraction = 0.0;
        ScanProgressLabel = "Discovering files...";
        StatusText = "Scanning authorised folder...";
        FileSummaryText = "0 files · 0 photos · 0 videos";

        IProgress<ScanOrchestrationProgress> progress = new Progress<ScanOrchestrationProgress>(OnOrchestrationProgress);

        try
        {
            RootFolder targetRoot = _activeRootFolder;
            ScanOrchestrationSummary summary = await Task.Run(
                () => _scanOrchestrator.ExecuteScanAsync(targetRoot, new ScanOptions(), progress, token),
                CancellationToken.None).ConfigureAwait(true);

            FileLibrarySummary dbSummary = await _scannedFileRepository.GetSummaryAsync(CancellationToken.None).ConfigureAwait(true);
            long otherCount = Math.Max(0L, dbSummary.TotalFiles - dbSummary.PhotoCount - dbSummary.VideoCount);

            TotalPhotosCount = dbSummary.PhotoCount;
            TotalVideosCount = dbSummary.VideoCount;
            TotalOtherCount = otherCount;
            ScanErrorCount = summary.ErrorCount;
            DuplicateSummary = summary.DuplicateSummary;
            _activeScanSessionId = summary.Session.Id;
            _hasCompletedDuplicateDetection = summary.DuplicateSummary is not null;
            await LoadDuplicateGroupsAsync(CancellationToken.None).ConfigureAwait(true);
            FileSummaryText = FormatFileSummary(dbSummary.TotalFiles, dbSummary.PhotoCount, dbSummary.VideoCount, otherCount);
            HasScannedFiles = ThumbnailItems.Count > 0;

            StatusText = summary.Session.Status switch
            {
                ScanSessionStatus.Completed => summary.ErrorCount > 0
                    ? $"Scan complete: {dbSummary.TotalFiles:N0} files · {summary.ErrorCount:N0} unreadable"
                    : $"Scan complete: {dbSummary.TotalFiles:N0} files indexed ({summary.Session.SkippedAccessCount + summary.Session.SkippedSymlinkCount} skipped)",
                ScanSessionStatus.Cancelled => $"Scan cancelled after {summary.InspectedCount:N0} files",
                _ => "Scan ended"
            };

            if (summary.Session.Status == ScanSessionStatus.Completed && !token.IsCancellationRequested)
            {
                _ = ClassifyRemainingPhotosAsync(currentGeneration, classificationToken);
            }
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogSafeError(ex, "Scan failed unexpectedly for root {0}.", _activeRootFolder.Id);
            StatusText = "Scan failed — inspect local logs for error details";
        }
        finally
        {
            IsScanning = false;
            IsScanIndeterminate = false;
            ScanProgressLabel = string.Empty;
            _scanCts?.Dispose();
            _scanCts = null;
            NotifyScanCommandsChanged();
            UpdateOrganiseEnablement();
        }
    }

    private void OnOrchestrationProgress(ScanOrchestrationProgress progress)
    {
        if (_disposed || IsDemoMode)
        {
            return;
        }

        TotalPhotosCount = progress.PhotoCount;
        TotalVideosCount = progress.VideoCount;
        TotalOtherCount = progress.OtherCount;
        ScanErrorCount = progress.ErrorCount;
        IsScanIndeterminate = progress.DiscoveredCount <= 0;

        ScanProgressFraction = progress.DiscoveredCount > 0
            ? Math.Clamp((double)progress.InspectedCount / progress.DiscoveredCount * 100.0, 0.0, 100.0)
            : 0.0;

        ScanProgressLabel = progress.DiscoveredCount > 0
            ? $"{progress.InspectedCount:N0} / {progress.DiscoveredCount:N0} inspected · {progress.SkippedCount:N0} skipped"
            : $"{progress.InspectedCount:N0} inspected";

        if (progress.DuplicateProgress is DuplicateDetectionProgress dup)
        {
            StatusText = $"Detecting duplicates… {dup.FilesHashed}/{dup.TotalToHash}";
            ScanProgressLabel = dup.TotalToHash > 0
                ? $"Detecting duplicates… {dup.FilesHashed}/{dup.TotalToHash}"
                : "Checking duplicates...";
            if (dup.TotalToHash > 0)
            {
                ScanProgressFraction = Math.Clamp((double)dup.FilesHashed / dup.TotalToHash * 100.0, 0.0, 100.0);
                IsScanIndeterminate = false;
            }
        }
        else if (progress.Status == ScanSessionStatus.Running)
        {
            StatusText = $"Scanning… {progress.DiscoveredCount:N0} found ({progress.InspectedCount:N0} inspected)";
        }

        FileSummaryText = FormatFileSummary(
            progress.InspectedCount,
            progress.PhotoCount,
            progress.VideoCount,
            progress.OtherCount);

        foreach (InspectedMediaItem item in progress.BatchItems)
        {
            switch (item.Inspection.DetectedMediaKind)
            {
                case MediaKind.Photo:
                {
                    var card = new ThumbnailCardViewModel(
                        item.File.Id,
                        item.File.FileName,
                        item.File.CanonicalPath,
                        item.Inspection.MagicByteResult.DetectedType,
                        MediaKind.Photo,
                        item.File.ByteSize,
                        SelectThumbnailCard);

                    _cardsByFileId[item.File.Id] = card;
                    ThumbnailItems.Add(card);

                    if (item.Inspection.PhotoClassification is not null)
                    {
                        UpdateClassification(item.File.Id, item.Inspection.PhotoClassification);
                    }
                    else if (!Filter.ActiveCategoryFilter.HasValue)
                    {
                        FilteredThumbnailItems.Add(card);
                        OnPropertyChanged(nameof(FilterStatusSummaryText));
                    }

                    break;
                }
                case MediaKind.Video:
                    IncrementVideoCategoryTally(item.Inspection.VideoCategory);
                    break;
                case MediaKind.Document:
                    TotalDocumentsCount++;
                    break;
                case MediaKind.Miscellaneous:
                    TotalPureOtherCount++;
                    break;
                default:
                    _nonPhotoReviewRequiredCount++;
                    ReviewRequiredCount = PhotoCategoryCounts[MediaCategory.ReviewRequired] + _nonPhotoReviewRequiredCount;
                    break;
            }
        }

        if (ThumbnailItems.Count > 0 && !HasScannedFiles)
        {
            HasScannedFiles = true;
        }
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void CancelScan()
    {
        if (_scanCts is { IsCancellationRequested: false })
        {
            StatusText = "Cancelling scan...";
            _scanCts.Cancel();
        }

        if (_classificationCts is { IsCancellationRequested: false })
        {
            _classificationCts.Cancel();
        }
    }

    [RelayCommand]
    private async Task DemoAsync()
    {
        if (IsScanning)
        {
            return;
        }

        Interlocked.Increment(ref _scanGeneration);
        _classificationCts?.Cancel();
        IsDemoMode = !IsDemoMode;
        if (IsDemoMode)
        {
            ThumbnailItems.Clear();
            FilteredThumbnailItems.Clear();
            _selectedCard = null;
            ResetClassificationAndSummaryState();

            AddDemoCard("SAMPLE_sunset_beach.jpg", 4_200_000);
            AddDemoCard("SAMPLE_night_street.jpg", 3_800_000);
            AddDemoCard("SAMPLE_screen_capture.png", 840_000);
            AddDemoCard("SAMPLE_portrait_studio.jpg", 5_100_000);
            AddDemoCard("SAMPLE_broll_landscape.jpg", 6_400_000);
            RefreshFilteredItems();

            FileSummaryText = "DEMO: 5 sample items (not real user files)";
            StatusText = "DEMO MODE ACTIVE — viewing sample items only";
            DemoReplayStatus = "Ready to replay demo sequence";
        }
        else
        {
            DemoReplayStatus = string.Empty;
            await RefreshFromDatabaseAsync(CancellationToken.None).ConfigureAwait(true);
            StatusText = "Ready";
        }

        NotifyScanCommandsChanged();
    }

    [RelayCommand(CanExecute = nameof(IsReplayEnabled))]
    private void Replay()
    {
        if (!IsDemoMode || IsScanning)
        {
            return;
        }

        string timestamp = DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        DemoReplayStatus = $"Demo presentation replayed at {timestamp} (animations deferred to Sprint 3)";
        StatusText = "DEMO MODE ACTIVE — sample presentation replayed";
    }

    public bool TryTriggerScanShortcut()
    {
        if (CanScan)
        {
            ScanCommand.Execute(null);
            return true;
        }

        return false;
    }

    public void EnsureThumbnailRequested(ThumbnailCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (_disposed || card.ThumbnailRequested || IsDemoMode || string.IsNullOrEmpty(card.CanonicalPath))
        {
            return;
        }

        card.ThumbnailRequested = true;
        card.IsLoading = true;
        card.HasLoadError = false;
        int expectedGeneration = Volatile.Read(ref _scanGeneration);
        _ = LoadThumbnailForCardAsync(card, expectedGeneration);
    }

    private async Task LoadThumbnailForCardAsync(ThumbnailCardViewModel card, int expectedGeneration)
    {
        bool throttleEntered = false;
        CancellationToken token = _lifetimeCts.Token;

        try
        {
            await _thumbnailThrottle.WaitAsync(token).ConfigureAwait(true);
            throttleEntered = true;

            if (_disposed || expectedGeneration != Volatile.Read(ref _scanGeneration))
            {
                return;
            }

            ThumbnailResponse response = await _workerChannel.RequestThumbnailAsync(
                new ThumbnailRequest(Guid.NewGuid(), card.CanonicalPath, ThumbnailPixelSize, card.DetectedType),
                token).ConfigureAwait(true);

            if (_disposed || expectedGeneration != Volatile.Read(ref _scanGeneration))
            {
                return;
            }

            if (!response.Success || response.JpegBytes is not { Length: > 0 } jpegBytes)
            {
                card.IsLoading = false;
                card.HasLoadError = true;
                return;
            }

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(jpegBytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = ThumbnailPixelSize,
            };
            await bitmap.SetSourceAsync(stream);

            if (_disposed || expectedGeneration != Volatile.Read(ref _scanGeneration))
            {
                return;
            }

            card.ThumbnailImage = bitmap;
            card.IsLoading = false;
            card.HasLoadError = false;

            if (card.PhotoCategory.HasValue &&
                _categoryCardsByCategory.TryGetValue(card.PhotoCategory.Value, out PhotoCategoryCardViewModel? existingCategoryCard))
            {
                existingCategoryCard.TryAttachThumbnail(bitmap);
            }

            AttachThumbnailToDuplicateMembers(card.ScannedFileId, bitmap);

            if (!card.ClassificationRequested && !string.IsNullOrEmpty(card.CanonicalPath))
            {
                CancellationToken classificationToken = _classificationCts is { IsCancellationRequested: false }
                    ? _classificationCts.Token
                    : _lifetimeCts.Token;
                _ = ClassifyCardAsync(card, expectedGeneration, classificationToken);
            }
        }
        catch (OperationCanceledException)
        {
            card.IsLoading = false;
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogSafeWarning("Failed to render thumbnail image for card {0}: {1}.", card.ScannedFileId, ex.GetType().Name);
            card.IsLoading = false;
            card.HasLoadError = true;
        }
        finally
        {
            if (throttleEntered)
            {
                try
                {
                    _thumbnailThrottle.Release();
                }
                catch (ObjectDisposedException)
                {
                    // ViewModel shutting down cleanly.
                }
            }
        }
    }

    private void SelectThumbnailCard(ThumbnailCardViewModel card)
    {
        if (_selectedCard is not null && !ReferenceEquals(_selectedCard, card))
        {
            _selectedCard.IsSelected = false;
        }

        card.IsSelected = !card.IsSelected;
        _selectedCard = card.IsSelected ? card : null;
    }

    private void AddDemoCard(string fileName, long byteSize)
    {
        Guid syntheticId = Guid.NewGuid();
        var card = new ThumbnailCardViewModel(
            syntheticId,
            fileName,
            canonicalPath: string.Empty,
            DetectedType.Jpeg,
            MediaKind.Photo,
            byteSize,
            SelectThumbnailCard)
        {
            ThumbnailRequested = true,
            IsLoading = false,
            HasLoadError = false,
        };
        ThumbnailItems.Add(card);
    }

    public void UpdateClassification(Guid scannedFileId, PhotoClassificationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        MediaCategory category = NormalizePhotoCategory(result.Category);
        _classifiedPhotosByFileId[scannedFileId] = (category, result.Confidence);

        if (_cardsByFileId.TryGetValue(scannedFileId, out ThumbnailCardViewModel? card))
        {
            card.ClassificationRequested = true;
            card.PhotoCategory = category;
            card.ClassificationConfidence = result.Confidence;
            card.IsReviewRequired = category == MediaCategory.ReviewRequired;
        }

        RecomputePhotoCategoryCardsFromInMemoryMap();

        if (card?.ThumbnailImage is not null &&
            _categoryCardsByCategory.TryGetValue(category, out PhotoCategoryCardViewModel? categoryCard))
        {
            categoryCard.TryAttachThumbnail(card.ThumbnailImage);
        }

        if (Filter.ActiveCategoryFilter.HasValue)
        {
            RefreshFilteredItems();
        }
        else if (card is not null && !FilteredThumbnailItems.Contains(card))
        {
            FilteredThumbnailItems.Add(card);
            OnPropertyChanged(nameof(FilterStatusSummaryText));
        }
    }

    [RelayCommand]
    private void SetCategoryFilter(MediaCategory? category)
    {
        Filter.ActiveCategoryFilter = category;
        RefreshFilteredItems();
    }

    [RelayCommand]
    private void ClearFilter()
    {
        Filter.ActiveCategoryFilter = null;
        RefreshFilteredItems();
    }

    private void RefreshFilteredItems()
    {
        MediaCategory? activeCategory = Filter.ActiveCategoryFilter;
        HasActiveFilter = activeCategory.HasValue;
        ActiveFilterLabel = MediaGridFilterLogic.FormatActiveFilterLabel(activeCategory);

        foreach (PhotoCategoryCardViewModel cardVm in PhotoCategoryCardViewModels)
        {
            cardVm.IsSelected = activeCategory.HasValue && cardVm.Category == activeCategory.Value;
        }

        FilteredThumbnailItems.Clear();
        foreach (ThumbnailCardViewModel item in ThumbnailGridFilterService.Apply(ThumbnailItems, Filter))
        {
            FilteredThumbnailItems.Add(item);
        }

        OnPropertyChanged(nameof(FilterStatusSummaryText));
    }

    private async Task LoadDuplicateGroupsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DuplicateGroupWithMembers> groups =
            await _duplicateGroupRepository.GetGroupsWithMembersAsync(cancellationToken).ConfigureAwait(true);

        if (_disposed || IsDemoMode)
        {
            return;
        }

        DuplicateGroupViewModels.Clear();
        long totalWasted = 0L;

        foreach (DuplicateGroupWithMembers entry in groups)
        {
            List<DuplicateMemberLogic> memberLogics = [];
            foreach (ScannedFile member in entry.Members)
            {
                memberLogics.Add(new DuplicateMemberLogic(member.Id, member.CanonicalPath, member.ByteSize));
            }

            Guid? initialKeeper = entry.UserSelectedKeeper ? entry.Group.PrimaryFileId : null;
            var groupVm = new DuplicateGroupViewModel(
                entry.Group.Id,
                entry.Group.Sha256Hex,
                entry.Group.ByteSize,
                memberLogics,
                OrganisationMode.Move,
                initialKeeper,
                OnDuplicateKeeperSelected,
                fileId => _cardsByFileId.TryGetValue(fileId, out ThumbnailCardViewModel? card) ? card.ThumbnailImage : null);

            totalWasted += groupVm.WastedBytes;
            DuplicateGroupViewModels.Add(groupVm);
        }

        HasDuplicateGroups = DuplicateGroupViewModels.Count > 0;
        TotalWastedBytesDisplay = totalWasted > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{CategoryDisplayInfo.FormatBytes(totalWasted)} recoverable")
            : "0 B recoverable";
        OnPropertyChanged(nameof(DuplicateGroupsCountText));
    }

    private void OnDuplicateKeeperSelected(Guid groupId, Guid keeperFileId)
    {
        if (_disposed || IsDemoMode)
        {
            return;
        }

        _ = PersistDuplicateKeeperSelectionAsync(groupId, keeperFileId);
    }

    private async Task PersistDuplicateKeeperSelectionAsync(Guid groupId, Guid keeperFileId)
    {
        try
        {
            await Task.Run(
                () => _duplicateGroupRepository.UpdatePrimaryFileAsync(groupId, keeperFileId, _lifetimeCts.Token),
                _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // ViewModel shutting down cleanly.
        }
        catch (Exception ex) when (ex is DbException or IOException or ObjectDisposedException)
        {
            _logger.LogSafeWarning("Failed to save duplicate keeper choice for group {0}: {1}.", groupId, ex.GetType().Name);
        }
    }

    private void AttachThumbnailToDuplicateMembers(Guid scannedFileId, BitmapImage bitmap)
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroupViewModels)
        {
            foreach (DuplicateMemberViewModel member in group.Members)
            {
                if (member.ScannedFileId == scannedFileId && member.ThumbnailSource is null)
                {
                    member.ThumbnailSource = bitmap;
                }
            }
        }
    }

    private async Task ClassifyRemainingPhotosAsync(int expectedGeneration, CancellationToken cancellationToken)
    {
        List<ThumbnailCardViewModel> pendingCards = [];
        foreach (ThumbnailCardViewModel card in ThumbnailItems)
        {
            if (!card.ClassificationRequested && !string.IsNullOrEmpty(card.CanonicalPath))
            {
                pendingCards.Add(card);
            }
        }

        if (pendingCards.Count == 0)
        {
            return;
        }

        const int batchSize = ThumbnailDecodeConcurrency;
        for (int index = 0; index < pendingCards.Count; index += batchSize)
        {
            if (_disposed || expectedGeneration != Volatile.Read(ref _scanGeneration) || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            int take = Math.Min(batchSize, pendingCards.Count - index);
            Task[] batch = new Task[take];
            for (int offset = 0; offset < take; offset++)
            {
                batch[offset] = ClassifyCardAsync(pendingCards[index + offset], expectedGeneration, cancellationToken);
            }

            await Task.WhenAll(batch).ConfigureAwait(true);
        }
    }

    private async Task ClassifyCardAsync(
        ThumbnailCardViewModel card,
        int expectedGeneration,
        CancellationToken cancellationToken)
    {
        if (_disposed ||
            IsDemoMode ||
            card.ClassificationRequested ||
            string.IsNullOrEmpty(card.CanonicalPath) ||
            expectedGeneration != Volatile.Read(ref _scanGeneration) ||
            cancellationToken.IsCancellationRequested)
        {
            return;
        }

        card.ClassificationRequested = true;
        _activeClassificationJobs++;
        IsClassificationRunning = _activeClassificationJobs > 0;

        try
        {
            PhotoClassificationResult result = await Task.Run(
                () => _classificationOrchestrator.ClassifyAndPersistPhotoAsync(
                    card.ScannedFileId,
                    card.CanonicalPath,
                    card.DetectedType,
                    isScreenshot: false,
                    cancellationToken),
                cancellationToken).ConfigureAwait(true);

            if (_disposed || expectedGeneration != Volatile.Read(ref _scanGeneration) || IsDemoMode)
            {
                return;
            }

            UpdateClassification(card.ScannedFileId, result);
        }
        catch (OperationCanceledException)
        {
            card.ClassificationRequested = false;
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            _logger.LogSafeWarning("Deferred classification failed for file {0}: {1}.", card.ScannedFileId, ex.GetType().Name);
            if (!_disposed && expectedGeneration == Volatile.Read(ref _scanGeneration) && !IsDemoMode)
            {
                UpdateClassification(
                    card.ScannedFileId,
                    new PhotoClassificationResult(
                        MediaCategory.ReviewRequired,
                        Confidence: 0.0f,
                        AllSimilarities: new float[6],
                        ModelVersion: "error-fallback",
                        InferenceDurationMs: 0,
                        ExplanationSummary: "Deferred photo classification failed; routed to Review Required."));
            }
        }
        finally
        {
            _activeClassificationJobs = Math.Max(0, _activeClassificationJobs - 1);
            IsClassificationRunning = _activeClassificationJobs > 0;
            UpdateOrganiseEnablement();
        }
    }

    private async Task RefreshFromDatabaseAsync(CancellationToken cancellationToken)
    {
        if (IsDemoMode)
        {
            return;
        }

        Interlocked.Increment(ref _scanGeneration);
        FileLibrarySummary summary = await _scannedFileRepository.GetSummaryAsync(cancellationToken).ConfigureAwait(true);
        IReadOnlyList<ScannedFile> recent = await _scannedFileRepository.GetRecentAsync(500, cancellationToken).ConfigureAwait(true);
        IReadOnlyDictionary<Guid, ClassificationResult> allClassifications =
            await _classificationResultRepository.GetAllByFileIdAsync(cancellationToken).ConfigureAwait(true);
        IReadOnlyList<CategoryAggregateSummary> categoryAggregates =
            await _classificationResultRepository.GetCategoryAggregatesAsync(cancellationToken).ConfigureAwait(true);
        DuplicateLibraryTotals dupTotals =
            await _duplicateGroupRepository.GetTotalsAsync(cancellationToken).ConfigureAwait(true);

        ThumbnailItems.Clear();
        FilteredThumbnailItems.Clear();
        _selectedCard = null;
        ResetClassificationAndSummaryState();

        foreach (ScannedFile item in recent)
        {
            if (item.DetectedMediaKind != MediaKind.Photo)
            {
                continue;
            }

            DetectedType detected = Enum.TryParse<DetectedType>(item.SignatureFormat, ignoreCase: true, out DetectedType parsed)
                ? parsed
                : DetectedType.Unknown;

            var card = new ThumbnailCardViewModel(
                item.Id,
                item.FileName,
                item.CanonicalPath,
                detected,
                item.DetectedMediaKind,
                item.ByteSize,
                SelectThumbnailCard);

            if (allClassifications.TryGetValue(item.Id, out ClassificationResult? savedClassification))
            {
                MediaCategory effectiveCat = NormalizePhotoCategory(
                    savedClassification.UserOverrideCategory ?? savedClassification.PredictedCategory);
                card.ClassificationRequested = true;
                card.PhotoCategory = effectiveCat;
                card.ClassificationConfidence = (float)savedClassification.ConfidenceScore;
                card.IsReviewRequired = effectiveCat == MediaCategory.ReviewRequired;
                _classifiedPhotosByFileId[item.Id] = (effectiveCat, (float)savedClassification.ConfidenceScore);
            }

            _cardsByFileId[item.Id] = card;
            ThumbnailItems.Add(card);
        }

        Dictionary<MediaCategory, (int Count, double Avg)> photoAggs = [];
        foreach (CategoryAggregateSummary agg in categoryAggregates)
        {
            switch (agg.DetectedMediaKind)
            {
                case MediaKind.Photo:
                    MediaCategory photoCat = NormalizePhotoCategory(agg.Category);
                    if (photoAggs.TryGetValue(photoCat, out (int Count, double Avg) existing))
                    {
                        int combined = existing.Count + agg.ItemCount;
                        double weightedAvg = combined > 0
                            ? ((existing.Avg * existing.Count) + (agg.AverageConfidence * agg.ItemCount)) / combined
                            : 0.0;
                        photoAggs[photoCat] = (combined, weightedAvg);
                    }
                    else
                    {
                        photoAggs[photoCat] = (agg.ItemCount, agg.AverageConfidence);
                    }

                    break;

                case MediaKind.Video:
                    if (agg.Category == MediaCategory.QuickClips)
                    {
                        VideoQuickClipsCount += agg.ItemCount;
                        VideoCategoryCounts[MediaCategory.QuickClips] = VideoQuickClipsCount;
                    }
                    else if (agg.Category == MediaCategory.BRoll)
                    {
                        VideoBRollCount += agg.ItemCount;
                        VideoCategoryCounts[MediaCategory.BRoll] = VideoBRollCount;
                    }
                    else if (agg.Category == MediaCategory.LongTakes)
                    {
                        VideoLongTakesCount += agg.ItemCount;
                        VideoCategoryCounts[MediaCategory.LongTakes] = VideoLongTakesCount;
                    }
                    else
                    {
                        _nonPhotoReviewRequiredCount += agg.ItemCount;
                        VideoCategoryCounts[MediaCategory.ReviewRequired] =
                            VideoCategoryCounts.GetValueOrDefault(MediaCategory.ReviewRequired) + agg.ItemCount;
                    }

                    break;

                case MediaKind.Document:
                    TotalDocumentsCount += agg.ItemCount;
                    break;

                case MediaKind.Miscellaneous:
                    TotalPureOtherCount += agg.ItemCount;
                    break;

                default:
                    _nonPhotoReviewRequiredCount += agg.ItemCount;
                    break;
            }
        }

        foreach (PhotoCategoryCardViewModel cardVm in PhotoCategoryCardViewModels)
        {
            if (photoAggs.TryGetValue(cardVm.Category, out (int Count, double Avg) stat))
            {
                PhotoCategoryCounts[cardVm.Category] = stat.Count;
                cardVm.UpdateStats(stat.Count, cardVm.IsReviewRequired ? 0.0f : (float)stat.Avg);
            }
            else
            {
                PhotoCategoryCounts[cardVm.Category] = 0;
                cardVm.UpdateStats(0, 0.0f);
            }
        }

        ReviewRequiredCount = PhotoCategoryCounts.GetValueOrDefault(MediaCategory.ReviewRequired) + _nonPhotoReviewRequiredCount;
        DuplicateSummary = dupTotals.TotalDuplicateGroups > 0
            ? new DuplicateSummary(Guid.Empty, 0, 0, dupTotals.TotalDuplicateGroups, dupTotals.TotalWastedBytes, [])
            : null;
        await LoadDuplicateGroupsAsync(cancellationToken).ConfigureAwait(true);
        await LoadHistoryBatchesAsync(cancellationToken).ConfigureAwait(true);

        _activeScanSessionId = recent.Count > 0 ? recent[0].ScanSessionId : null;
        _hasCompletedDuplicateDetection = recent.Count > 0;

        long otherCount = Math.Max(0L, summary.TotalFiles - summary.PhotoCount - summary.VideoCount);
        TotalPhotosCount = summary.PhotoCount;
        TotalVideosCount = summary.VideoCount;
        TotalOtherCount = otherCount;
        HasScannedFiles = ThumbnailItems.Count > 0;
        FileSummaryText = FormatFileSummary(summary.TotalFiles, summary.PhotoCount, summary.VideoCount, otherCount);
        RefreshFilteredItems();
        UpdateOrganiseEnablement();
    }

    private void ResetClassificationAndSummaryState()
    {
        Filter.ActiveCategoryFilter = null;
        HasActiveFilter = false;
        ActiveFilterLabel = MediaGridFilterLogic.FormatActiveFilterLabel(null);
        _cardsByFileId.Clear();
        _classifiedPhotosByFileId.Clear();
        _nonPhotoReviewRequiredCount = 0;
        _activeClassificationJobs = 0;
        IsClassificationRunning = false;

        VideoQuickClipsCount = 0;
        VideoBRollCount = 0;
        VideoLongTakesCount = 0;
        TotalDocumentsCount = 0;
        TotalPureOtherCount = 0;
        ReviewRequiredCount = 0;
        DuplicateSummary = null;
        DuplicateGroupViewModels.Clear();
        HasDuplicateGroups = false;
        TotalWastedBytesDisplay = "0 B recoverable";
        OnPropertyChanged(nameof(DuplicateGroupsCountText));

        VideoCategoryCounts[MediaCategory.QuickClips] = 0;
        VideoCategoryCounts[MediaCategory.BRoll] = 0;
        VideoCategoryCounts[MediaCategory.LongTakes] = 0;
        VideoCategoryCounts[MediaCategory.ReviewRequired] = 0;

        foreach (PhotoCategoryCardViewModel cardVm in PhotoCategoryCardViewModels)
        {
            PhotoCategoryCounts[cardVm.Category] = 0;
            cardVm.IsSelected = false;
            cardVm.ClearThumbnails();
            cardVm.UpdateStats(0, 0.0f);
        }

        OnPropertyChanged(nameof(FilterStatusSummaryText));
    }

    private void RecomputePhotoCategoryCardsFromInMemoryMap()
    {
        Dictionary<MediaCategory, (int Count, double ConfidenceSum)> tallies = [];
        foreach (CategoryDisplayInfo.CategoryDescriptor descriptor in CategoryDisplayInfo.OrderedPhotoCategories)
        {
            tallies[descriptor.Category] = (0, 0.0);
        }

        foreach ((MediaCategory category, float confidence) in _classifiedPhotosByFileId.Values)
        {
            (int count, double sum) = tallies[category];
            tallies[category] = (count + 1, sum + confidence);
        }

        foreach (PhotoCategoryCardViewModel cardVm in PhotoCategoryCardViewModels)
        {
            (int count, double sum) = tallies[cardVm.Category];
            float avg = count > 0 && !cardVm.IsReviewRequired ? (float)(sum / count) : 0.0f;
            PhotoCategoryCounts[cardVm.Category] = count;
            cardVm.UpdateStats(count, avg);
        }

        ReviewRequiredCount = PhotoCategoryCounts.GetValueOrDefault(MediaCategory.ReviewRequired) + _nonPhotoReviewRequiredCount;
    }

    private void IncrementVideoCategoryTally(VideoCategory? videoCategory)
    {
        switch (videoCategory)
        {
            case VideoCategory.QuickClip:
                VideoQuickClipsCount++;
                VideoCategoryCounts[MediaCategory.QuickClips] = VideoQuickClipsCount;
                break;
            case VideoCategory.BRoll:
                VideoBRollCount++;
                VideoCategoryCounts[MediaCategory.BRoll] = VideoBRollCount;
                break;
            case VideoCategory.LongTake:
                VideoLongTakesCount++;
                VideoCategoryCounts[MediaCategory.LongTakes] = VideoLongTakesCount;
                break;
            default:
                _nonPhotoReviewRequiredCount++;
                VideoCategoryCounts[MediaCategory.ReviewRequired] =
                    VideoCategoryCounts.GetValueOrDefault(MediaCategory.ReviewRequired) + 1;
                ReviewRequiredCount = PhotoCategoryCounts.GetValueOrDefault(MediaCategory.ReviewRequired) + _nonPhotoReviewRequiredCount;
                break;
        }
    }

    private static MediaCategory NormalizePhotoCategory(MediaCategory category) =>
        category is MediaCategory.Screenshots or MediaCategory.NightAndMood or MediaCategory.GoldenHour
            or MediaCategory.SkyAndSea or MediaCategory.PortraitShots or MediaCategory.EverydayPhotos
            or MediaCategory.ReviewRequired
            ? category
            : MediaCategory.ReviewRequired;

    private void NotifyScanCommandsChanged()
    {
        OnPropertyChanged(nameof(CanScan));
        OnPropertyChanged(nameof(CanScanOrCancel));
        OnPropertyChanged(nameof(ScanButtonText));
        ScanOrCancelCommand.NotifyCanExecuteChanged();
        ScanCommand.NotifyCanExecuteChanged();
        CancelScanCommand.NotifyCanExecuteChanged();
        UpdateOrganiseEnablement();
    }

    private void UpdateOrganiseEnablement()
    {
        IsOrganiseEnabled =
            !IsScanning &&
            !IsClassificationRunning &&
            !_isOrganising &&
            _hasCompletedDuplicateDetection &&
            ThumbnailItems.Count > 0 &&
            _activeScanSessionId.HasValue &&
            !IsDemoMode;
    }

    [RelayCommand(CanExecute = nameof(IsOrganiseEnabled))]
    private async Task OrganiseAsync()
    {
        if (!IsOrganiseEnabled || _dialogHost is null || !_activeScanSessionId.HasValue)
        {
            return;
        }

        string? destinationRoot = await _dialogHost.PickDestinationFolderAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            return;
        }

        OrganisationMode? selectedMode = await _dialogHost.ChooseOrganisationModeAsync().ConfigureAwait(true);
        if (!selectedMode.HasValue)
        {
            return;
        }

        foreach (DuplicateGroupViewModel dupGroup in DuplicateGroupViewModels)
        {
            dupGroup.UpdatePreviewMode(selectedMode.Value);
        }

        _isOrganising = true;
        UpdateOrganiseEnablement();

        Guid? plannedBatchId = null;
        try
        {
            StatusText = "Running pre-flight safety checks and preparing journal...";
            Guid sessionId = _activeScanSessionId.Value;
            var options = new OrganisationOptions(
                OperationType: selectedMode.Value,
                DestinationRoot: destinationRoot,
                IncludePhotos: true,
                IncludeVideos: true,
                IncludeDuplicates: true,
                IncludeDocuments: false,
                IncludeOther: false);

            OrganisationPlanResult plan = await Task.Run(
                () => _batchPlanner.PlanAsync(sessionId, options, _lifetimeCts.Token),
                _lifetimeCts.Token).ConfigureAwait(true);

            plannedBatchId = plan.Batch.Id;

            var reviewVm = new PreFlightReviewViewModel(plan);
            bool approved = await _dialogHost.ShowPreFlightReviewAsync(reviewVm).ConfigureAwait(true);

            if (!approved)
            {
                await Task.Run(
                    () => _batchRepository.DeleteBatchAsync(plan.Batch.Id, CancellationToken.None),
                    CancellationToken.None).ConfigureAwait(true);
                StatusText = "Organisation cancelled — no files were modified.";
                return;
            }

            StatusText = $"Organising {plan.Batch.PlannedFileCount:N0} files ({selectedMode.Value})...";
            var execProgress = new Progress<ExecutionProgress>(p =>
            {
                if (!_disposed && p.TotalFiles > 0)
                {
                    StatusText = $"Organising {p.FilesCompleted:N0} / {p.TotalFiles:N0} files...";
                }
            });

            ExecutionResult execResult = await Task.Run(
                () => _batchExecutor.ExecuteAsync(plan.Batch.Id, execProgress, _lifetimeCts.Token),
                CancellationToken.None).ConfigureAwait(true);

            await LoadHistoryBatchesAsync(CancellationToken.None).ConfigureAwait(true);

            // Task 4.7: Dispatch Bezier curved flight animations ONLY for confirmed completed items.
            var completedFlights = new List<FlightCompletionItem>();
            foreach (Guid fileId in execResult.CompletedScannedFileIds)
            {
                if (_cardsByFileId.TryGetValue(fileId, out ThumbnailCardViewModel? card) &&
                    card.PhotoCategory.HasValue)
                {
                    completedFlights.Add(new FlightCompletionItem(fileId, card.PhotoCategory.Value, card.ThumbnailImage));
                }
            }

            bool isMoveMode = execResult.Batch.Mode == OrganisationMode.Move;
            _dialogHost.DispatchFlightAnimations(
                completedFlights,
                (completedFileId, category) => OnFlightAnimationCompleted(completedFileId, category, isMoveMode));

            StatusText = execResult.Batch.Status == BatchStatus.Completed
                ? $"{execResult.Batch.Mode} complete: {execResult.SucceededCount:N0} files verified, 0 failed."
                : $"Batch finished ({execResult.Batch.Status}): {execResult.SucceededCount:N0} verified, {execResult.FailedCount:N0} failed.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Organisation cancelled.";
            if (plannedBatchId.HasValue)
            {
                await LoadHistoryBatchesAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogSafeError(ex, "Organisation batch flow failed.");
            StatusText = "Organisation failed — inspect local logs for details.";
        }
        finally
        {
            _isOrganising = false;
            UpdateOrganiseEnablement();
        }
    }

    private void OnFlightAnimationCompleted(Guid scannedFileId, MediaCategory category, bool removeMovedCard)
    {
        if (_disposed)
        {
            return;
        }

        if (removeMovedCard && _cardsByFileId.TryGetValue(scannedFileId, out ThumbnailCardViewModel? card))
        {
            ThumbnailItems.Remove(card);
            FilteredThumbnailItems.Remove(card);
            _cardsByFileId.Remove(scannedFileId);
            HasScannedFiles = ThumbnailItems.Count > 0;
            OnPropertyChanged(nameof(FilterStatusSummaryText));
            UpdateOrganiseEnablement();
        }

        if (_categoryCardsByCategory.TryGetValue(category, out PhotoCategoryCardViewModel? categoryCard))
        {
            categoryCard.UpdateStats(categoryCard.PhotoCount, categoryCard.AverageConfidence);
        }
    }

    private async Task LoadHistoryBatchesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<OrganisationBatch> batches =
            await _batchRepository.GetHistoryBatchesAsync(cancellationToken).ConfigureAwait(true);

        if (_disposed)
        {
            return;
        }

        BatchHistoryItems.Clear();
        foreach (OrganisationBatch batch in batches)
        {
            BatchHistoryItems.Add(new BatchHistoryItemViewModel(batch, b => _ = UndoBatchAsync(b)));
        }

        HasHistoryBatches = BatchHistoryItems.Count > 0;
    }

    private async Task UndoBatchAsync(OrganisationBatch batch)
    {
        if (_disposed || _isOrganising || _dialogHost is null)
        {
            return;
        }

        bool confirmed = await _dialogHost.ConfirmUndoAsync(batch).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        _isOrganising = true;
        UpdateOrganiseEnablement();
        try
        {
            StatusText = $"Undoing {batch.Mode} batch ({batch.CompletedFileCount:N0} files)...";
            UndoResult undoResult = await Task.Run(
                () => _undoService.UndoAsync(batch.Id, progress: null, _lifetimeCts.Token),
                CancellationToken.None).ConfigureAwait(true);

            await RefreshFromDatabaseAsync(CancellationToken.None).ConfigureAwait(true);
            StatusText = $"Undo {undoResult.FinalStatus}: {undoResult.FilesRestored:N0} restored, {undoResult.FilesSkipped:N0} skipped, {undoResult.FilesFailed:N0} failed.";
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogSafeError(ex, "Undo batch {0} failed.", batch.Id);
            StatusText = "Undo failed — inspect local logs for details.";
        }
        finally
        {
            _isOrganising = false;
            UpdateOrganiseEnablement();
        }
    }

    [RelayCommand]
    private async Task ShowAboutAsync()
    {
        if (_dialogHost is not null)
        {
            await _dialogHost.ShowAboutAsync().ConfigureAwait(true);
        }
    }

    private static string FormatFileSummary(long totalFiles, long photoCount, long videoCount, long otherCount)
    {
        string baseSummary = string.Create(
            CultureInfo.InvariantCulture,
            $"{totalFiles:N0} files · {photoCount:N0} photos · {videoCount:N0} videos");

        return otherCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{baseSummary} · {otherCount:N0} other")
            : baseSummary;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        _classificationCts?.Cancel();
        _classificationCts?.Dispose();
        _scanCts?.Dispose();
        if (_ownsThumbnailThrottle)
        {
            _thumbnailThrottle.Dispose();
        }
    }
}
