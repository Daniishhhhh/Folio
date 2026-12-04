using Folio.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Folio.App.Controls;

public sealed partial class ThumbnailCardControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(ThumbnailCardViewModel),
            typeof(ThumbnailCardControl),
            new PropertyMetadata(null, OnViewModelChanged));

    public ThumbnailCardViewModel ViewModel
    {
        get => (ThumbnailCardViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public ThumbnailCardControl()
    {
        InitializeComponent();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThumbnailCardControl control && e.NewValue is not null)
        {
            control.Bindings.Update();
        }
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        ViewModel?.SelectCommand.Execute(null);
    }

    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space)
        {
            ViewModel?.SelectCommand.Execute(null);
            e.Handled = true;
        }
    }
}
