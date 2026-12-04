using Folio.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Folio.App.Controls;

public sealed partial class CategoryCardControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(PhotoCategoryCardViewModel),
            typeof(CategoryCardControl),
            new PropertyMetadata(null, OnViewModelChanged));

    public PhotoCategoryCardViewModel ViewModel
    {
        get => (PhotoCategoryCardViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public CategoryCardControl()
    {
        InitializeComponent();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CategoryCardControl control && e.NewValue is not null)
        {
            control.Bindings.Update();
        }
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        Focus(FocusState.Pointer);
        ViewModel?.SelectCategoryCommand.Execute(null);
    }

    private void OnClearChipPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space)
        {
            ViewModel?.SelectCategoryCommand.Execute(null);
            e.Handled = true;
        }
    }
}
