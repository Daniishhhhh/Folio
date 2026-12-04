using Folio.App.ViewModels;
using Folio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

public sealed partial class CategoryCardsPanelControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MainViewModel),
            typeof(CategoryCardsPanelControl),
            new PropertyMetadata(null));

    public MainViewModel ViewModel
    {
        get => (MainViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public CategoryCardsPanelControl()
    {
        InitializeComponent();
    }

    public UIElement? TryGetCategoryElement(MediaCategory category)
    {
        if (ViewModel is null)
        {
            return null;
        }

        for (int i = 0; i < ViewModel.PhotoCategoryCardViewModels.Count; i++)
        {
            if (ViewModel.PhotoCategoryCardViewModels[i].Category == category)
            {
                return CategoryRepeater.TryGetElement(i);
            }
        }

        return null;
    }
}
