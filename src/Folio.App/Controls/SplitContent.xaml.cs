using System;
using Folio.App.ViewModels;
using Folio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

public sealed partial class SplitContent : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MainViewModel),
            typeof(SplitContent),
            new PropertyMetadata(null));

    public MainViewModel ViewModel
    {
        get => (MainViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public SplitContent()
    {
        InitializeComponent();
    }

    public UIElement? TryGetThumbnailElement(Guid scannedFileId) =>
        CenterThumbnailGrid.TryGetThumbnailElement(scannedFileId);

    public UIElement? TryGetCategoryElement(MediaCategory category) =>
        LeftCategoryPanel.TryGetCategoryElement(category);
}
