using System;
using Folio.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Folio.App.Controls;

public sealed partial class ModelAcquisitionDialog : ContentDialog
{
    public ModelAcquisitionViewModel ViewModel { get; }

    public ModelAcquisitionDialog(ModelAcquisitionViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();

        ViewModel.RequestClose += OnRequestClose;
        Closing += OnDialogClosing;
    }

    private void OnRequestClose(object? sender, EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        Hide();
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (ViewModel.IsDownloadInProgress)
        {
            args.Cancel = true;
            ViewModel.CancelDownloadIfRunning();
        }
    }
}
