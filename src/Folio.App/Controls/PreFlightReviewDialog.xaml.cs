using System;
using Folio.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

public sealed partial class PreFlightReviewDialog : ContentDialog
{
    public PreFlightReviewViewModel ViewModel { get; }

    public PreFlightReviewDialog(PreFlightReviewViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        ViewModel.RequestClose += OnRequestClose;
    }

    private void OnRequestClose(object? sender, bool approved)
    {
        ViewModel.RequestClose -= OnRequestClose;
        Hide();
    }
}
