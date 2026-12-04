using System;
using Folio.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

public sealed partial class ThumbnailGridControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MainViewModel),
            typeof(ThumbnailGridControl),
            new PropertyMetadata(null));

    public MainViewModel ViewModel
    {
        get => (MainViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public ThumbnailGridControl()
    {
        InitializeComponent();
    }

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (args.Element is ThumbnailCardControl cardControl && cardControl.ViewModel is ThumbnailCardViewModel cardVm)
        {
            ViewModel.EnsureThumbnailRequested(cardVm);
        }
        else if (args.Element is FrameworkElement { DataContext: ThumbnailCardViewModel dataContextVm })
        {
            ViewModel.EnsureThumbnailRequested(dataContextVm);
        }
    }

    public UIElement? TryGetThumbnailElement(Guid scannedFileId)
    {
        if (ViewModel is null)
        {
            return null;
        }

        for (int i = 0; i < ViewModel.FilteredThumbnailItems.Count; i++)
        {
            if (ViewModel.FilteredThumbnailItems[i].ScannedFileId == scannedFileId)
            {
                return ThumbnailRepeater.TryGetElement(i);
            }
        }

        return null;
    }
}
