using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Microsoft.UI.Xaml.Media;

namespace Folio.App.ViewModels;

/// <summary>
/// ViewModel representing a single polaroid media card in the centre workspace grid (Design.md §5.1).
/// </summary>
public sealed partial class ThumbnailCardViewModel : ObservableObject, IFilterableMediaItem
{
    public ThumbnailCardViewModel(
        Guid scannedFileId,
        string fileName,
        string canonicalPath,
        DetectedType detectedType,
        MediaKind mediaKind,
        long byteSize,
        Action<ThumbnailCardViewModel>? selectCallback = null)
    {
        ScannedFileId = scannedFileId;
        FileName = fileName;
        CanonicalPath = canonicalPath;
        DetectedType = detectedType;
        MediaKind = mediaKind;
        FormattedFileSize = CategoryDisplayInfo.FormatBytes(byteSize);
        TiltDegrees = PolaroidLayoutMath.ComputeDeterministicTilt(scannedFileId);
        SelectCommand = new RelayCommand(() => selectCallback?.Invoke(this));
    }

    public Guid ScannedFileId { get; }

    public string FileName { get; }

    public string CanonicalPath { get; }

    public DetectedType DetectedType { get; }

    public MediaKind MediaKind { get; }

    public string FormattedFileSize { get; }

    /// <summary>
    /// Deterministic resting rotation angle in [-2.5, +2.5] degrees derived from <see cref="ScannedFileId"/>.
    /// </summary>
    public double TiltDegrees { get; }

    public string AccessibilityLabel => $"{FileName}, {FormattedFileSize}";

    public IRelayCommand SelectCommand { get; }

    public bool ThumbnailRequested { get; set; }

    public bool ClassificationRequested { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClassification))]
    [NotifyPropertyChangedFor(nameof(CategoryBadgeText))]
    [NotifyPropertyChangedFor(nameof(ConfidenceChipText))]
    public partial MediaCategory? PhotoCategory { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfidenceChipText))]
    public partial float ClassificationConfidence { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CategoryBadgeText))]
    [NotifyPropertyChangedFor(nameof(ConfidenceChipText))]
    public partial bool IsReviewRequired { get; set; }

    public bool HasClassification => PhotoCategory.HasValue;

    public string CategoryBadgeText => !PhotoCategory.HasValue
        ? string.Empty
        : CategoryDisplayInfo.GetDescriptor(PhotoCategory.Value).DisplayName;

    public string ConfidenceChipText
    {
        get
        {
            if (!PhotoCategory.HasValue)
            {
                return string.Empty;
            }

            if (IsReviewRequired || ClassificationConfidence <= 0.0f)
            {
                return "Review";
            }

            return string.Create(CultureInfo.InvariantCulture, $"{CategoryBadgeText} · {ClassificationConfidence:P0}");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowImage))]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    public partial ImageSource? ThumbnailImage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFailed))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowImage))]
    [NotifyPropertyChangedFor(nameof(ShowLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFailed))]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public bool ShowImage => ThumbnailImage is not null && !HasLoadError;

    public bool ShowLoading => IsLoading && ThumbnailImage is null && !HasLoadError;

    public bool ShowFailed => HasLoadError && ThumbnailImage is null;
}
