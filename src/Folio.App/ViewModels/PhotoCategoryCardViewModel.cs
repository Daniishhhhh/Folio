using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Folio.App.ViewModels;

/// <summary>
/// Observable presentation ViewModel for a left-panel photo category card (Design.md §5.2, Task 3.5 / 4.1).
/// Delegates display metadata and confidence geometry to <see cref="CategoryCardLogic"/>.
/// </summary>
public sealed partial class PhotoCategoryCardViewModel : ObservableObject
{
    private static readonly Brush NormalCardBackground = new SolidColorBrush(Colors.White);
    private static readonly Brush SelectedCardBackground = new SolidColorBrush(Color.FromArgb(0xFF, 0xEF, 0xF6, 0xFF));
    private static readonly Brush NormalCardBorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xE2, 0xDD, 0xD5));
    private static readonly Brush SelectedCardBorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x1D, 0x4E, 0xD8));
    private static readonly Thickness NormalBorderThickness = new(1);
    private static readonly Thickness SelectedBorderThickness = new(2);

    private readonly List<ImageSource> _attachedThumbnails = [];
    private CategoryCardLogic _logic;

    public PhotoCategoryCardViewModel(
        MediaCategory category,
        Action<MediaCategory>? selectFilterCallback = null,
        Action? clearFilterCallback = null)
    {
        _logic = new CategoryCardLogic(category);
        SelectCategoryCommand = new RelayCommand(() => selectFilterCallback?.Invoke(Category));
        ClearFilterCommand = new RelayCommand(() => clearFilterCallback?.Invoke());
    }

    public MediaCategory Category => _logic.Category;

    public string CategoryName => _logic.CategoryName;

    public string CategoryIcon => _logic.CategoryIcon;

    public bool IsReviewRequired => _logic.IsReviewRequired;

    public bool IsNormalCategory => !_logic.IsReviewRequired;

    public int PhotoCount => _logic.PhotoCount;

    public float AverageConfidence => _logic.AverageConfidence;

    public string CountBadgeText => _logic.CountBadgeText;

    public bool ShowConfidenceBar => _logic.ShowConfidenceBar;

    public double ConfidenceBarWidth => _logic.ConfidenceBarWidth;

    public string ConfidenceLabel => _logic.ConfidenceLabel;

    public string AccessibilityName => _logic.AccessibilityName;

    public bool HasAnyThumbnails => _logic.PhotoCount > 0;

    public IRelayCommand SelectCategoryCommand { get; }

    public IRelayCommand ClearFilterCommand { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardBackground))]
    [NotifyPropertyChangedFor(nameof(CardBorderBrush))]
    [NotifyPropertyChangedFor(nameof(CardBorderThickness))]
    public partial bool IsSelected { get; set; }

    public Brush CardBackground => IsSelected ? SelectedCardBackground : NormalCardBackground;

    public Brush CardBorderBrush => IsSelected ? SelectedCardBorderBrush : NormalCardBorderBrush;

    public Thickness CardBorderThickness => IsSelected ? SelectedBorderThickness : NormalBorderThickness;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumb0))]
    public partial ImageSource? Thumbnail0 { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumb1))]
    public partial ImageSource? Thumbnail1 { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumb2))]
    public partial ImageSource? Thumbnail2 { get; set; }

    public bool HasThumb0 => Thumbnail0 is not null;

    public bool HasThumb1 => Thumbnail1 is not null;

    public bool HasThumb2 => Thumbnail2 is not null;

    public void UpdateStats(int photoCount, float averageConfidence)
    {
        bool wasSelected = _logic.IsSelected;
        _logic = new CategoryCardLogic(Category, photoCount, averageConfidence)
        {
            IsSelected = wasSelected
        };

        OnPropertyChanged(nameof(PhotoCount));
        OnPropertyChanged(nameof(AverageConfidence));
        OnPropertyChanged(nameof(CountBadgeText));
        OnPropertyChanged(nameof(ShowConfidenceBar));
        OnPropertyChanged(nameof(ConfidenceBarWidth));
        OnPropertyChanged(nameof(ConfidenceLabel));
        OnPropertyChanged(nameof(AccessibilityName));
        OnPropertyChanged(nameof(HasAnyThumbnails));

        if (_logic.PhotoCount == 0 && _attachedThumbnails.Count > 0)
        {
            ClearThumbnails();
        }
    }

    public void TryAttachThumbnail(ImageSource? image)
    {
        if (image is null || _attachedThumbnails.Count >= 3)
        {
            return;
        }

        foreach (ImageSource existing in _attachedThumbnails)
        {
            if (ReferenceEquals(existing, image))
            {
                return;
            }
        }

        _attachedThumbnails.Add(image);
        SyncThumbnailSlots();
    }

    public void ClearThumbnails()
    {
        _attachedThumbnails.Clear();
        SyncThumbnailSlots();
    }

    private void SyncThumbnailSlots()
    {
        Thumbnail0 = _attachedThumbnails.Count > 0 ? _attachedThumbnails[0] : null;
        Thumbnail1 = _attachedThumbnails.Count > 1 ? _attachedThumbnails[1] : null;
        Thumbnail2 = _attachedThumbnails.Count > 2 ? _attachedThumbnails[2] : null;
    }
}
